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
    public long ForwardAttemptedCount { get; init; }
    /// <summary>Local sink acceptance, not disk durability or receiver acknowledgement.</summary>
    public long ForwardedCount { get; init; }
    /// <summary>Definite unsuccessful local output attempts, including explicit rejections.</summary>
    public long ForwardFailedCount { get; init; }
    /// <summary>Explicit rejections; a subset of ForwardFailedCount.</summary>
    public long ForwardRejectedCount { get; init; }
    public long ForwardUnresolvedCount { get; init; }
    /// <summary>Attempts without an observed outcome, including queued and executing writes.</summary>
    public long PendingForwardCount { get; init; }

    public ResourceOutputRecord ToOutputRecord() => new() {
        Metadata = ObservationRecord.MetadataWithKind(Metadata, RecordKind),
        Event = new Dictionary<string, object?>(16, StringComparer.OrdinalIgnoreCase) {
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
            ["forwardAttemptedCount"] = ForwardAttemptedCount,
            ["forwardedCount"] = ForwardedCount,
            ["forwardFailedCount"] = ForwardFailedCount,
            ["forwardRejectedCount"] = ForwardRejectedCount,
            ["forwardUnresolvedCount"] = ForwardUnresolvedCount,
            ["pendingForwardCount"] = PendingForwardCount
        }
    };
}
