using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Observability;

namespace DeltaZulu.Pipeline.Core;

public sealed class AgentObservationAccumulator
{
    private const int MaxDistinctKeys = 10_000;
    private static readonly LogTelemetryKey OverflowKey = new("__overflow__", "__overflow__", null, null);

    private readonly Dictionary<LogTelemetryKey, MutableCounts> _counts = [];
    private readonly Lock _gate = new();

    public void RecordForwarded(ResourceOutputRecord record) => Increment(OutputKey(record), counts => counts.ForwardedCount++);

    public void RecordForwardFailed(ResourceOutputRecord record) => Increment(OutputKey(record), counts => counts.ForwardFailedCount++);

    private static LogTelemetryKey OutputKey(ResourceOutputRecord record) =>
        record.ObservationKey ?? LogTelemetryKey.FromOutputRecord(record);

    public void RecordFiltered(SourceEvent source) => Increment(LogTelemetryKey.FromSourceEvent(source), counts => counts.DiscardedCount++);

    public void RecordKeptAfterFilter(ResourceOutputRecord record) => Increment(OutputKey(record), counts => {
        if (record.SchemaConflicts is { Count: > 0 })
            counts.SchemaConflictCount++;
        else if (record.QueryFailure is not null)
            counts.QueryFailureCount++;
        else
            counts.KeptAfterFilterCount++;
    });

    public void RecordRead(SourceEvent source) => Increment(LogTelemetryKey.FromSourceEvent(source), counts => counts.ReadCount++);

    public IReadOnlyList<PipelineCountsObservation> SnapshotPipelineCounts(CollectorObservationMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        lock (_gate)
        {
            return _counts
                .OrderBy(pair => pair.Key.SourceType, StringComparer.OrdinalIgnoreCase)
                .ThenBy(pair => pair.Key.Channel, StringComparer.OrdinalIgnoreCase)
                .ThenBy(pair => pair.Key.Provider, StringComparer.OrdinalIgnoreCase)
                .ThenBy(pair => pair.Key.EventId)
                .Select(pair => pair.Value.ToObservation(pair.Key, metadata))
                .ToArray();
        }
    }

    private void Increment(LogTelemetryKey key, Action<MutableCounts> increment)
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
        public long ForwardedCount { get; set; }
        public long ForwardFailedCount { get; set; }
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
            ForwardedCount = ForwardedCount,
            ForwardFailedCount = ForwardFailedCount
        };
    }
}
