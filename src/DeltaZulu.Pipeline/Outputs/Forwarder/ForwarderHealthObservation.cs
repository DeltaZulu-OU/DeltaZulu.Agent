using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Observability;

namespace DeltaZulu.Pipeline.Outputs.Forwarder;

public sealed record ForwarderHealthObservation
{
    public const string RecordKind = "collector.forwarder.health";

    public required CollectorObservationMetadata Metadata { get; init; }
    public required ForwarderHealthSnapshot Health { get; init; }
    public long? RecordsReadTotal { get; init; }
    public DateTimeOffset? LastEventUtc { get; init; }

    public ResourceOutputRecord ToOutputRecord()
    {
        var metadata = Metadata.ToDictionary();
        metadata.EnsureCapacity(metadata.Count + 1);
        metadata["recordKind"] = RecordKind;

        var eventFields = new Dictionary<string, object?>(32, StringComparer.OrdinalIgnoreCase) {
            ["bufferState"] = Health.Buffer.State.ToString(),
            ["diskBytesUsed"] = Health.Buffer.DiskBytesUsed,
            ["diskBytesLimit"] = Health.Buffer.DiskBytesLimit,
            ["memoryBytesUsed"] = Health.Buffer.MemoryBytesUsed,
            ["openChunkBytes"] = Health.Buffer.OpenChunkBytes,
            ["sealedChunkCount"] = Health.Buffer.SealedChunkCount,
            ["availableChunks"] = Health.Buffer.AvailableChunks,
            ["inFlightChunks"] = Health.Buffer.InFlightChunks,
            ["maxInFlightChunks"] = Health.Buffer.MaxInFlightChunks,
            ["dispatchQueueDepth"] = Health.Buffer.DispatchQueueDepth,
            ["dispatchQueueCapacity"] = Health.Buffer.DispatchQueueCapacity,
            ["dispatcherWaitReason"] = FormatDispatcherWaitReason(Health.Buffer.DispatcherWaitReason),
            ["oldestChunkAgeMs"] = Health.Buffer.OldestChunkAge?.TotalMilliseconds,
            ["oldestAvailableChunkAgeMs"] = Health.Buffer.OldestAvailableChunkAge?.TotalMilliseconds,
            ["oldestDispatchedChunkAgeMs"] = Health.Buffer.OldestDispatchedChunkAge?.TotalMilliseconds,
            ["recordsAcceptedTotal"] = Health.Buffer.RecordsAcceptedTotal,
            ["recordsRejectedTotal"] = Health.Buffer.RecordsRejectedTotal,
            ["recordsDroppedTotal"] = Health.Buffer.RecordsDroppedTotal,
            ["chunksCompletedTotal"] = Health.Buffer.ChunksCompletedTotal,
            ["chunksReleasedTotal"] = Health.Buffer.ChunksReleasedTotal,
            ["chunksDeadLetteredTotal"] = Health.Buffer.ChunksDeadLetteredTotal,
            ["lastForwarderActivityUtc"] = Health.LastForwarderActivityUtc
        };

        if (RecordsReadTotal is not null)
        {
            eventFields["recordsReadTotal"] = RecordsReadTotal;
            eventFields["lastEventUtc"] = LastEventUtc;
        }

        if (Health.Transport is { } transport)
        {
            eventFields["transportSendAttemptsTotal"] = transport.SendAttemptsTotal;
            eventFields["transportSendSuccessesTotal"] = transport.SendSuccessesTotal;
            eventFields["transportRecordAttemptsTotal"] = transport.RecordAttemptsTotal;
            eventFields["transportRecordsAcknowledgedTotal"] = transport.RecordsAcknowledgedTotal;
            eventFields["transportTransientFailuresTotal"] = transport.TransientFailuresTotal;
            eventFields["transportPermanentFailuresTotal"] = transport.PermanentFailuresTotal;
            eventFields["transportChunksDeadLetteredTotal"] = transport.ChunksDeadLetteredTotal;
            eventFields["transportChunksDiscardedTotal"] = transport.ChunksDiscardedTotal;
            eventFields["transportIsRunning"] = transport.IsRunning;
        }

        return new ResourceOutputRecord {
            Metadata = metadata,
            Event = eventFields
        };
    }

    private static string FormatDispatcherWaitReason(object? reason) =>
        reason?.ToString() switch {
            nameof(DeltaZulu.DurableBuffer.Abstractions.DispatchWaitReason.NoAvailableChunks) => "idle",
            { } value => value,
            null => "unknown"
        };
}
