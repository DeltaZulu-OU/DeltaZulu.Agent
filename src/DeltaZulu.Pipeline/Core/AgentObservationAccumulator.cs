using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Observability;

namespace DeltaZulu.Pipeline.Core;

public sealed class AgentObservationAccumulator
{
    private const int MaxDistinctKeys = 10_000;
    private readonly record struct CountKey(string? ProfileId, LogTelemetryKey LogKey, DateTimeOffset? WindowStart);
    private static readonly CountKey OverflowKey = new(null, new("__overflow__", "__overflow__", null, null), null);

    private readonly Dictionary<CountKey, MutableCounts> _counts = [];
    private readonly Lock _gate = new();
    private readonly TimeSpan? _windowDuration;
    private readonly TimeProvider _clock = TimeProvider.System;
    private long _readCount;
    private DateTimeOffset? _lastEventUtc;

    public AgentObservationAccumulator() { }

    // Windowed accounting is opt-in for qualification until the reporting
    // and retirement contract is established. Production remains cumulative.
    internal AgentObservationAccumulator(TimeSpan windowDuration, TimeProvider clock)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(windowDuration, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(clock);
        _windowDuration = windowDuration;
        _clock = clock;
    }

    private DateTimeOffset? CurrentWindowStart()
    {
        if (_windowDuration is not { } duration)
            return null;

        var ticks = _clock.GetUtcNow().UtcTicks;
        var remainder = (ticks - DateTimeOffset.UnixEpoch.UtcTicks) % duration.Ticks;
        if (remainder < 0)
            remainder += duration.Ticks;
        var start = ticks - remainder;
        // Do not invent a representable interval at the extremes of the clock.
        return start >= 0 && start <= DateTimeOffset.MaxValue.UtcTicks - duration.Ticks
            ? new DateTimeOffset(start, TimeSpan.Zero) : null;
    }

    internal ResourceOutputRecord ObserveOutputAttempt(ResourceOutputRecord record)
    {
        var window = CurrentWindowStart();
        var attempt = record.ObservationWindowStart == window
            ? record : record with { ObservationWindowStart = window };
        RecordOutputAttempt(attempt);
        return attempt;
    }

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

    private CountKey OutputKey(ResourceOutputRecord record) =>
        new(record.ObservationProfileId, record.ObservationKey ?? LogTelemetryKey.FromOutputRecord(record),
            _windowDuration is null ? null : record.ObservationWindowStart);

    public void RecordFiltered(SourceEvent source) => RecordFiltered(source, null);

    internal void RecordFiltered(SourceEvent source, string? profileId) =>
        Increment(new CountKey(profileId, LogTelemetryKey.FromSourceEvent(source),
            _windowDuration is null ? null : source.ObservationWindowStart), counts => counts.DiscardedCount++);

    public void RecordKeptAfterFilter(ResourceOutputRecord record) => Increment(OutputKey(record), counts => {
        if (record.SchemaConflicts is { Count: > 0 })
            counts.SchemaConflictCount++;
        else if (record.QueryFailure is not null)
            counts.QueryFailureCount++;
        else
            counts.KeptAfterFilterCount++;
    });

    public void RecordRead(SourceEvent source) => ObserveRead(source, null);

    internal SourceEvent ObserveRead(SourceEvent source, string? profileId = null)
    {
        var window = CurrentWindowStart();
        Increment(new CountKey(profileId, LogTelemetryKey.FromSourceEvent(source), window), counts => {
            counts.ReadCount++;
            _readCount++;
            _lastEventUtc = source.Metadata.OriginalTimestamp?.ToUniversalTime();
        });
        return source.ObservationWindowStart == window
            ? source : source with { ObservationWindowStart = window };
    }

    /// <summary>
    /// Cumulative read occurrences across this accumulator, including overflow keys.
    /// The timestamp belongs to the most recently recorded read, not the snapshot
    /// time or the maximum event timestamp. Neither value implies unique acquisitions.
    /// </summary>
    public (long ReadCount, DateTimeOffset? LastEventUtc) SnapshotSourceReads()
    {
        lock (_gate)
        {
            return (_readCount, _lastEventUtc);
        }
    }

    public IReadOnlyList<PipelineCountsObservation> SnapshotPipelineCounts(CollectorObservationMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        lock (_gate)
        {
            return _counts
                .OrderBy(pair => pair.Key.WindowStart)
                .ThenBy(pair => pair.Key.ProfileId, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.LogKey.SourceType, StringComparer.OrdinalIgnoreCase)
                .ThenBy(pair => pair.Key.LogKey.Channel, StringComparer.OrdinalIgnoreCase)
                .ThenBy(pair => pair.Key.LogKey.Provider, StringComparer.OrdinalIgnoreCase)
                .ThenBy(pair => pair.Key.LogKey.EventId)
                .Select(pair => pair.Value.ToObservation(pair.Key.LogKey, metadata with {
                    ProfileId = pair.Key.ProfileId,
                    FilterId = null,
                    WindowStart = pair.Key.WindowStart,
                    WindowEnd = pair.Key.WindowStart?.Add(_windowDuration!.Value)
                }))
                .ToArray();
        }
    }

    private void Increment(CountKey key, Action<MutableCounts> increment)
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
