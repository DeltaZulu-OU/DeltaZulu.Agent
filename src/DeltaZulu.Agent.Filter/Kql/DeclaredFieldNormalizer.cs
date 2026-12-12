using DeltaZulu.Agent.SchemaMetadata;
using DeltaZulu.Kql;
using DeltaZulu.Forward;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Profiles;
using Kusto.Language.Symbols;

namespace DeltaZulu.Agent.Filter.Kql;

/// <summary>Compiles declared scalar types and normalizes decoded source values.
/// Lexical decoding and raw evidence preservation remain source responsibilities.
/// </summary>
public sealed class DeclaredFieldNormalizer
{
    private readonly Dictionary<string, ScalarSymbol> _types = new(StringComparer.Ordinal);
    private readonly string _sourceKind;

    // Reuse the existing native schema catalogue; producers name their contract
    // instead of maintaining a second set of scalar declarations.
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> NativeDeclarations =
        new[] { "eventlog", "etw", "syslog", "auditd" }.ToDictionary(
            YamlResourceProfileLoader.DefaultInputSchema,
            family => (IReadOnlyDictionary<string, string>)SchemaTextParser
                .Parse("Source", YamlResourceProfileLoader.DefaultInputSchema(family), family)
                .Fields.Where(field => field.Origin != "RuntimeEnvelope")
                .ToDictionary(field => field.Name, field => field.KqlType, StringComparer.Ordinal),
            StringComparer.Ordinal);

    public DeclaredFieldNormalizer(SchemaDescriptor schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        _sourceKind = schema.SourceKind;
        foreach (var field in schema.Fields)
        {
            var type = KqlTypes.FromName(field.KqlType)
                ?? throw new ArgumentException($"Unsupported declared type: {field.KqlType}", nameof(schema));
            if (!_types.TryAdd(field.Name, type))
                throw new ArgumentException($"Duplicate declared field: {field.Name}", nameof(schema));
        }
    }

    /// <summary>Combine the applicable native declaration with receiving fields.
    /// A profile can extend, but cannot reinterpret, the native field contract.</summary>
    internal static DeclaredFieldNormalizer ForProfile(string table, ResourceProfile profile)
    {
        var receiving = new DeclaredFieldNormalizer(
            SchemaTextParser.Parse(table, profile.Input.Schema, profile.Resource.Family));
        var nativeSchema = YamlResourceProfileLoader.DefaultInputSchema(profile.Resource.Family);
        if (string.IsNullOrEmpty(nativeSchema))
            return receiving;

        var native = new DeclaredFieldNormalizer(
            SchemaTextParser.Parse(table, nativeSchema, profile.Resource.Family));
        foreach (var field in native._types)
        {
            if (receiving._types.TryGetValue(field.Key, out var requested))
            {
                if (!StringComparer.Ordinal.Equals(requested.Name, field.Value.Name))
                    throw new ArgumentException(
                        $"Field '{field.Key}' has native type '{field.Value.Name}', but the receiving schema declares '{requested.Name}'.",
                        nameof(profile));
            }
            else
            {
                receiving._types.Add(field.Key, field.Value);
            }
        }

        return receiving;
    }

    internal static SourceEvent PrepareIncoming(SourceEvent source)
    {
        if (source.NativeSchema is null && source.DeclaredFieldTypes is null)
            return source;

        var declarations = new Dictionary<string, string>(StringComparer.Ordinal);
        if (source.NativeSchema is not null)
        {
            if (!NativeDeclarations.TryGetValue(source.NativeSchema, out var native))
                throw new ArgumentException($"Unknown native acquisition contract '{source.NativeSchema}'.", nameof(source));
            foreach (var field in source.Fields)
                if (native.TryGetValue(field.Key, out var type))
                    declarations.Add(field.Key, type);
        }

        if (source.DeclaredFieldTypes is not null)
        {
            foreach (var field in source.DeclaredFieldTypes)
            {
                var type = KqlTypes.FromName(field.Value)?.Name
                    ?? throw new ArgumentException($"Unknown incoming declaration '{field.Value}' for '{field.Key}'.", nameof(source));
                if (declarations.TryGetValue(field.Key, out var existing) && existing != type)
                    throw new ArgumentException($"Incoming declaration for '{field.Key}' contradicts the native acquisition contract.", nameof(source));
                if (!source.Fields.Keys.Contains(field.Key, StringComparer.Ordinal))
                    throw new ArgumentException($"Incoming declaration identifies absent field '{field.Key}'.", nameof(source));
                declarations[field.Key] = type;
            }
        }

        var fields = new Dictionary<string, object?>(source.Fields, StringComparer.Ordinal);
        Dictionary<string, ForwardConversionLoss>? newLosses = null;
        foreach (var declaration in declarations)
        {
            if (source.ConversionLosses?.TryGetValue(declaration.Key, out var prior) == true)
            {
                if (prior.DeclaredType != declaration.Value)
                    throw new ArgumentException($"Incoming declaration for '{declaration.Key}' contradicts previous conversion loss.", nameof(source));
                continue;
            }

            // Convert decoded carriers according to the incoming declaration,
            // not the receiving profile. Existing historical loss is immutable.
            var type = KqlTypes.FromName(declaration.Value)!;
            KqlTypes.TryNormalize(fields[declaration.Key], type, out var normalized, out var reason);
            fields[declaration.Key] = normalized.Value;
            if (reason != KqlLossReason.None)
            {
                newLosses ??= source.ConversionLosses is null
                    ? new Dictionary<string, ForwardConversionLoss>(StringComparer.Ordinal)
                    : new Dictionary<string, ForwardConversionLoss>(source.ConversionLosses, StringComparer.Ordinal);
                newLosses.Add(declaration.Key, new ForwardConversionLoss { DeclaredType = type.Name, Reason = reason.ToString() });
            }
        }

        return source with { Fields = fields, DeclaredFieldTypes = declarations,
            ConversionLosses = newLosses ?? source.ConversionLosses };
    }

    internal IReadOnlyList<ForwardSchemaConflict> FindReceivingConflicts(SourceEvent source)
    {
        // A relay must not discard an earlier receiving-schema diagnostic.
        var conflicts = source.SchemaConflicts is null
            ? new List<ForwardSchemaConflict>()
            : new List<ForwardSchemaConflict>(source.SchemaConflicts);

        void Check(string field, string incomingType)
        {
            if (_types.TryGetValue(field, out var receiving)
                && !StringComparer.Ordinal.Equals(KqlTypes.FromName(incomingType)?.Name, receiving.Name))
            {
                var conflict = new ForwardSchemaConflict(field, incomingType, receiving.Name);
                if (!conflicts.Contains(conflict))
                    conflicts.Add(conflict);
            }
        }

        if (source.DeclaredFieldTypes is not null)
            foreach (var declaration in source.DeclaredFieldTypes)
                Check(declaration.Key, declaration.Value);
        if (source.ConversionLosses is not null)
            foreach (var loss in source.ConversionLosses)
                Check(loss.Key, loss.Value.DeclaredType);

        return conflicts;
    }

    public string GetDeclaredType(string field) => _types[field].Name;

    /// <summary>Materialize declared scalar defaults for evaluation only.
    /// The original source row and its loss/absence maps remain unchanged.</summary>
    internal IDictionary<string, object> CreateQueryRow(IDictionary<string, object?> sourceRow, IReadOnlyDictionary<string, string>? incoming = null)
    {
        var row = DictionaryCoercion.ToKqlDictionary(sourceRow);
        foreach (var field in _types)
        {
            if (!row.TryGetValue(field.Key, out var value) || value is null)
                row[field.Key] = field.Value.Name == "string" ? string.Empty : null!;
        }
        if (incoming is not null)
            foreach (var field in incoming)
                if (row.TryGetValue(field.Key, out var value) && value is null && field.Value == "string")
                    row[field.Key] = string.Empty;
        return row;
    }

    internal bool IsDeclared(string field) => _types.ContainsKey(field);

    internal TableSymbol CreateBindingTable(string table) =>
        new TableSymbol(table, _types.Select(pair => new ColumnSymbol(pair.Key, pair.Value)).ToArray()).WithIsOpen(true);

    // Known acquisition/runtime fields cannot establish observed source time.
    // Other declared fields remain candidates, not evidence of clock quality.
    internal bool IsEventTimeSourceCandidate(string field) =>
        IsDeclared(field) &&
        !field.Equals("source", StringComparison.OrdinalIgnoreCase) &&
        !field.Equals("_metadata", StringComparison.OrdinalIgnoreCase) &&
        !field.Equals("enrichment", StringComparison.OrdinalIgnoreCase) &&
        !(_sourceKind.Equals("syslog", StringComparison.OrdinalIgnoreCase) &&
            field.Equals("ReceivedAt", StringComparison.OrdinalIgnoreCase));

    public (IReadOnlyDictionary<string, object?> Fields, IReadOnlyDictionary<string, KqlLossReason> Losses)
        Normalize(IReadOnlyDictionary<string, object?> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var values = new Dictionary<string, object?>(fields.Count, StringComparer.Ordinal);
        var losses = new Dictionary<string, KqlLossReason>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (!_types.TryGetValue(field.Key, out var type))
            {
                values.Add(field.Key, field.Value);
                continue;
            }

            KqlTypes.TryNormalize(field.Value, type, out var normalized, out var reason);
            values.Add(field.Key, normalized.Value);
            if (reason != KqlLossReason.None)
                losses.Add(field.Key, reason);
        }

        return (values, losses);
    }
}
