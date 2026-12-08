using DeltaZulu.Pipeline.Core;
using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Observability;

namespace DeltaZulu.Pipeline.Outputs.Forwarder;

public sealed class ForwarderHealthReporter : IDisposable
{
    private readonly IOutputWriter _diagnosticSink;
    private readonly BufferedForwarderSink _forwarder;
    private readonly CollectorObservationMetadata _metadata;
    private readonly AgentObservationAccumulator? _observations;
    private readonly Timer _timer;
    private int _disposed;

    public ForwarderHealthReporter(
        BufferedForwarderSink forwarder,
        IOutputWriter diagnosticSink,
        CollectorObservationMetadata metadata,
        TimeSpan interval,
        AgentObservationAccumulator? observations = null)
    {
        _forwarder = forwarder;
        _diagnosticSink = diagnosticSink;
        _metadata = metadata;
        _observations = observations;
        _timer = new Timer(_ => EmitHealthSnapshot(), null, interval, interval);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _timer.Dispose();
        _diagnosticSink.OnCompleted();
        _diagnosticSink.Dispose();
    }

    public void EmitHealthSnapshot()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            var reads = _observations?.SnapshotSourceReads();
            var record = new ForwarderHealthObservation {
                Metadata = _metadata with { ObservedAt = DateTimeOffset.UtcNow },
                Health = _forwarder.GetHealthSnapshot(),
                RecordsReadTotal = reads?.ReadCount,
                LastEventUtc = reads?.LastEventUtc
            }.ToOutputRecord();
            _diagnosticSink.OnNext(record);
        }
        catch
        {
            // Health reporting must never crash the pipeline.
        }
    }
}
