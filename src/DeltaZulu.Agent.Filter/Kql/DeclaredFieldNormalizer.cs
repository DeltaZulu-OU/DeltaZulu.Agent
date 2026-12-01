using DeltaZulu.Agent.SchemaMetadata;
using DeltaZulu.Kql;
using Kusto.Language.Symbols;

namespace DeltaZulu.Agent.Filter.Kql;

/// <summary>Compiles declared scalar types and normalizes decoded source values.
/// Lexical decoding and raw evidence preservation remain source responsibilities.
/// </summary>
public sealed class DeclaredFieldNormalizer
{
    private readonly Dictionary<string, ScalarSymbol> _types = new(StringComparer.Ordinal);

    public DeclaredFieldNormalizer(SchemaDescriptor schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        foreach (var field in schema.Fields)
        {
            var type = KqlTypes.FromName(field.KqlType)
                ?? throw new ArgumentException($"Unsupported declared type: {field.KqlType}", nameof(schema));
            if (!_types.TryAdd(field.Name, type))
                throw new ArgumentException($"Duplicate declared field: {field.Name}", nameof(schema));
        }
    }

    public string GetDeclaredType(string field) => _types[field].Name;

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
