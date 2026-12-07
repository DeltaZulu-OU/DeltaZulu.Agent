using DeltaZulu.Pipeline.Core.Events;

namespace DeltaZulu.Pipeline.Core.Observability;

public sealed record PipelineCountsObservation
{
    public const string RecordKind = "collector.pipeline.counts";

    public required LogTelemetryKey LogKey { get; init; }
    public required CollectorObservationMetadata Metadata { get; init; }
    public long ReadCount { get; init; }
    public long KeptAfterFilterCount { get; init; }
    public long DiscardedCount { get; init; }
    public long SchemaConflictCount { get; init; }
    public long QueryFailureCount { get; init; }
    public long UnclassifiedCount { get; init; }
    public long ForwardedCount { get; init; }
    public long ForwardFailedCount { get; init; }

    public ResourceOutputRecord ToOutputRecord() => new() {
        Metadata = ObservationRecord.MetadataWithKind(Metadata, RecordKind),
        Event = new Dictionary<string, object?>(12, StringComparer.OrdinalIgnoreCase) {
            ["sourceType"] = LogKey.SourceType,
            ["channel"] = LogKey.Channel,
            ["provider"] = LogKey.Provider,
            ["eventId"] = LogKey.EventId,
            ["readCount"] = ReadCount,
            ["keptAfterFilterCount"] = KeptAfterFilterCount,
            ["discardedCount"] = DiscardedCount,
            ["schemaConflictCount"] = SchemaConflictCount,
            ["queryFailureCount"] = QueryFailureCount,
            ["unclassifiedCount"] = UnclassifiedCount,
            ["forwardedCount"] = ForwardedCount,
            ["forwardFailedCount"] = ForwardFailedCount
        }
    };
}
