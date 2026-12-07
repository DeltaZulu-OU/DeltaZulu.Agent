using DeltaZulu.Forward;

namespace DeltaZulu.Pipeline.Core.Events;

public sealed record SourceEvent(
    ResourceMetadata Metadata,
    IReadOnlyDictionary<string, object?> Fields)
{
    /// <summary>Authoritative declarations supplied by the acquisition or extraction boundary, not inferred from CLR values.</summary>
    public IReadOnlyDictionary<string, string>? DeclaredFieldTypes { get; init; }

    public IReadOnlyList<ForwardSchemaConflict>? SchemaConflicts { get; init; }

    public IReadOnlyDictionary<string, ForwardConversionLoss>? ConversionLosses { get; init; }

    public IReadOnlyDictionary<string, ForwardNullReason>? NullReasons { get; init; }

    public IDictionary<string, object?> ToKqlRow()
    {
        var row = new Dictionary<string, object?>(Fields.Count + 2, StringComparer.Ordinal);
        foreach (var field in Fields)
        {
            row[field.Key] = field.Value;
        }

        if (!row.ContainsKey("source") && !string.IsNullOrWhiteSpace(Metadata.SourceName))
        {
            row["source"] = Metadata.SourceName;
        }

        row["_metadata"] = Metadata.ToDictionary();
        return row;
    }
}
