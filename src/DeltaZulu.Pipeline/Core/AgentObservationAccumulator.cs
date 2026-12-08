using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Observability;

namespace DeltaZulu.Pipeline.Core;

public sealed class AgentObservationAccumulator
{
    private const int MaxDistinctKeys = 10_000;
    private static readonly (string? ProfileId, LogTelemetryKey LogKey) OverflowKey =
        (null, new("__overflow__", "__overflow__", null, null));

    private readonly Dictionary<(string? ProfileId, LogTelemetryKey LogKey), MutableCounts> _counts = [];
    private readonly Lock _gate = new();
    private DateTimeOffset? _lastEventUtc;

    public void RecordOutputAttempt(ResourceOutputRecord record) =>
        Increment(OutputKey(record), counts => counts.ForwardAttemptedCount++);

    public void RecordOutputOutcome(ResourceOutputRecord record, OutputWriteOutcome outcome) =>
        Increment(OutputKey(record), outcome switch {
            OutputWriteOutcome.Accepted => static counts => counts.ForwardedCount++,
            OutputWriteOutcome.Rejected => static counts => {
                counts.ForwardRejectedCount++;
                counts.ForwardFailedCount++;
            },
            OutputWriteOutcome.Failed => static counts => counts.ForwardFailedCount++,
            OutputWriteOutcome.Unresolved => static counts => counts.ForwardUnresolvedCount++,
            _ => throw new ArgumentOutOfRangeException(nameof(outcome))
        });

    private static (string? ProfileId, LogTelemetryKey LogKey) OutputKey(ResourceOutputRecord record) =>
        (record.ObservationProfileId, record.ObservationKey ?? LogTelemetryKey.FromOutputRecord(record));

    public void RecordFiltered(SourceEvent source) => RecordFiltered(source, null);

    internal void RecordFiltered(SourceEvent source, string? profileId) =>
        Increment((profileId, LogTelemetryKey.FromSourceEvent(source)), counts => counts.DiscardedCount++);

    public void RecordKeptAfterFilter(ResourceOutputRecord record) => Increment(OutputKey(record), counts => {
        if (record.SchemaConflicts is { Count: > 0 })
            counts.SchemaConflictCount++;
        else if (record.QueryFailure is not null)
            counts.QueryFailureCount++;
        else
            counts.KeptAfterFilterCount++;
    });

    public void RecordRead(SourceEvent source) => RecordRead(source, null);

    internal void RecordRead(SourceEvent source, string? profileId) => Increment((profileId, LogTelemetryKey.FromSourceEvent(source)), counts => {
        counts.ReadCount++;
        _lastEventUtc = source.Metadata.OriginalTimestamp?.ToUniversalTime();
    });

    /// <summary>
    /// Cumulative read occurrences across this accumulator, including overflow keys.
    /// The timestamp belongs to the most recently recorded read, not the snapshot
    /// time or the maximum event timestamp. Neither value implies unique acquisitions.
    /// </summary>
    public (long ReadCount, DateTimeOffset? LastEventUtc) SnapshotSourceReads()
    {
        lock (_gate)
        {
            return (_counts.Values.Sum(counts => counts.ReadCount), _lastEventUtc);
        }
    }

    public IReadOnlyList<PipelineCountsObservation> SnapshotPipelineCounts(CollectorObservationMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        lock (_gate)
        {
            return _counts
                .OrderBy(pair => pair.Key.ProfileId, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.LogKey.SourceType, StringComparer.OrdinalIgnoreCase)
                .ThenBy(pair => pair.Key.LogKey.Channel, StringComparer.OrdinalIgnoreCase)
                .ThenBy(pair => pair.Key.LogKey.Provider, StringComparer.OrdinalIgnoreCase)
                .ThenBy(pair => pair.Key.LogKey.EventId)
                .Select(pair => pair.Value.ToObservation(pair.Key.LogKey, metadata with {
                    ProfileId = pair.Key.ProfileId,
                    FilterId = null,
                    WindowStart = null,
                    WindowEnd = null
                }))
                .ToArray();
        }
    }

    private void Increment((string? ProfileId, LogTelemetryKey LogKey) key, Action<MutableCounts> increment)
    {
        lock (_gate)
        {
            if (!_counts.TryGetValue(key, out var counts))
            {
                if (_counts.Count >= MaxDistinctKeys - 1 && key != OverflowKey)
                {
                    key = OverflowKey;
                    if (!_counts.TryGetValue(key, out counts))
                    {
                        counts = new MutableCounts();
                        _counts[key] = counts;
                    }
                }
                else
                {
                    counts = new MutableCounts();
                    _counts[key] = counts;
                }
            }

            increment(counts);
        }
    }

    private sealed class MutableCounts
    {
        public long ForwardAttemptedCount { get; set; }
        public long ForwardedCount { get; set; }
        public long ForwardFailedCount { get; set; }
        public long ForwardRejectedCount { get; set; }
        public long ForwardUnresolvedCount { get; set; }
        public long KeptAfterFilterCount { get; set; }
        public long ReadCount { get; set; }
        public long SchemaConflictCount { get; set; }
        public long DiscardedCount { get; set; }
        public long QueryFailureCount { get; set; }

        public PipelineCountsObservation ToObservation(LogTelemetryKey key, CollectorObservationMetadata metadata) => new() {
            LogKey = key,
            Metadata = metadata,
            ReadCount = ReadCount,
            KeptAfterFilterCount = KeptAfterFilterCount,
            SchemaConflictCount = SchemaConflictCount,
            DiscardedCount = DiscardedCount,
            QueryFailureCount = QueryFailureCount,
            UnclassifiedCount = Math.Max(0, ReadCount - KeptAfterFilterCount - SchemaConflictCount - DiscardedCount - QueryFailureCount),
            ForwardAttemptedCount = ForwardAttemptedCount,
            ForwardedCount = ForwardedCount,
            ForwardFailedCount = ForwardFailedCount,
            ForwardRejectedCount = ForwardRejectedCount,
            ForwardUnresolvedCount = ForwardUnresolvedCount,
            PendingForwardCount = ForwardAttemptedCount - ForwardedCount - ForwardFailedCount - ForwardUnresolvedCount
        };
    }
}
