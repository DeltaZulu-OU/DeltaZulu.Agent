using DeltaZulu.Forward;

namespace DeltaZulu.Pipeline.Core.Events;

public sealed record SourceEvent(
    ResourceMetadata Metadata,
    IReadOnlyDictionary<string, object?> Fields)
{
    /// <summary>Named native acquisition contract, supplied by the decoder.
    /// The query boundary expands this contract into declarations for present fields.</summary>
    public string? NativeSchema { get; init; }

    // Local read interval, never part of source evidence or a KQL row.
    [System.Text.Json.Serialization.JsonIgnore]
    internal DateTimeOffset? ObservationWindowStart { get; init; }

    /// <summary>Authoritative declarations supplied by the acquisition or extraction boundary, not inferred from CLR values.</summary>
    public IReadOnlyDictionary<string, string>? DeclaredFieldTypes { get; init; }

    public string? QueryFailure { get; init; }
    public ForwardSourceContext? ForwardContext { get; init; }
    public IReadOnlyDictionary<string, object?>? Enrichment { get; init; }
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
