using DeltaZulu.DurableBuffer;
using DeltaZulu.DurableBuffer.Abstractions;
using DeltaZulu.DurableBuffer.Configuration;
using DeltaZulu.Forward;
using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Delivery;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Observability;

namespace DeltaZulu.Pipeline.Outputs.Forwarder;

public sealed class BufferedForwarderSink : IOutputWriter
{
    private static readonly TimeSpan WorkerDrainTimeout = TimeSpan.FromSeconds(30);

    private readonly CancellationToken _cancellationToken;
    private readonly string? _senderAgentId;
    private readonly DurableBufferHost<ForwardLogRecord> _host;
    private readonly IDeliveryTransport _transport;
    private readonly ForwarderOutputWorker _worker;
    private readonly CancellationTokenSource _workerCts;
    private readonly Task _workerTask;
    private readonly Lock _lifetimeGate = new();
    private readonly Lock _admissionGate = new();
    private int _activeWrites;
    private TaskCompletionSource? _writesDrained;
    private bool _stopping;
    private bool _stopped;
    private bool _disposed;
    private long _lastForwarderActivityTicks;

    public BufferedForwarderSink(
        DurableBufferOptions options,
        IDeliveryTransport transport,
        ForwarderRetryConfiguration? retryConfiguration = null,
        CancellationToken cancellationToken = default,
        string? senderAgentId = null)
    {
        _cancellationToken = cancellationToken;
        _senderAgentId = senderAgentId;
        _transport = transport;
        _host = new DurableBufferHost<ForwardLogRecord>(
            options,
            new ForwarderDeliveryRecordSerializer());
        _worker = new ForwarderOutputWorker(
            _host.Reader,
            transport,
            retryConfiguration ?? new ForwarderRetryConfiguration(),
            RecordActivity);
        // The worker must be consuming before StartAsync runs recovery: recovered
        // chunks are pushed into the bounded channel and would deadlock startup
        // if nothing is draining it.
        _workerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _workerTask = Task.Run(() => _worker.RunAsync(_workerCts.Token), CancellationToken.None);
        try
        {
            _host.StartAsync(cancellationToken).AsTask().GetAwaiter().GetResult();
        }
        catch
        {
            _workerCts.Cancel();
            _workerCts.Dispose();
            throw;
        }
    }

    public string Name => "buffered-forwarder";

    public void Dispose()
    {
        lock (_lifetimeGate)
        {
            if (_disposed)
                return;

            try
            {
                StopCore();
            }
            finally
            {
                // A failed/timed-out stop must not destroy resources still
                // owned by admitted writers or the transport worker.
                if (_stopped)
                {
                    _disposed = true;
                    try
                    {
                        _host.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    }
                    finally
                    {
                        _workerCts.Dispose();
                        DisposeTransport();
                    }
                }
            }
        }
    }

    public ResourceOutputRecord GetHealthOutputRecord(CollectorObservationMetadata metadata) =>
        new ForwarderHealthObservation {
            Metadata = metadata,
            Health = GetHealthSnapshot()
        }.ToOutputRecord();

    public ForwarderHealthSnapshot GetHealthSnapshot() => new() {
        Buffer = _host.Writer.GetSnapshot(),
        Transport = _worker.GetSnapshot(),
        LastForwarderActivityUtc = ReadLastActivity()
    };

    public void OnCompleted()
    {
        lock (_lifetimeGate)
        {
            StopCore();
        }
    }

    public void OnError(Exception error)
    {
        Console.Error.WriteLine($"forwarder sink error: {error}");
        Console.Error.Flush();
    }

    public void OnNext(ResourceOutputRecord value) => Write(value, null);

    public void Write(ResourceOutputRecord value, Action<ResourceOutputRecord, OutputWriteOutcome>? report)
    {
        if (!TryEnterWrite())
        {
            report?.Invoke(value, OutputWriteOutcome.Rejected);
            return;
        }

        try
        {
            WriteRecord(value, report);
        }
        finally
        {
            lock (_admissionGate)
            {
                if (--_activeWrites == 0)
                    _writesDrained?.TrySetResult();
            }
        }
    }

    private bool TryEnterWrite()
    {
        lock (_admissionGate)
        {
            if (_stopping)
                return false;
            _activeWrites++;
            return true;
        }
    }

    private Task CloseWriteAdmission()
    {
        lock (_admissionGate)
        {
            _stopping = true;
            return _activeWrites == 0
                ? Task.CompletedTask
                : (_writesDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private void WriteRecord(ResourceOutputRecord value, Action<ResourceOutputRecord, OutputWriteOutcome>? report)
    {
        ForwardLogRecord record;
        try
        {
            record = ResourceOutputRecordForwardMapper.ToForwardLogRecord(value, _senderAgentId);
        }
        catch
        {
            report?.Invoke(value, OutputWriteOutcome.Failed);
            throw;
        }

        BufferWriteResult result;
        try
        {
            result = _host.Writer.WriteAsync(record, _cancellationToken).AsTask().GetAwaiter().GetResult();
        }
        catch
        {
            // A write can throw during chunk rotation after appending the record.
            // No definitive acceptance or rejection is established in that case.
            report?.Invoke(value, OutputWriteOutcome.Unresolved);
            throw;
        }

        report?.Invoke(value, result.IsAccepted ? OutputWriteOutcome.Accepted : OutputWriteOutcome.Rejected);
        if (!result.IsAccepted)
        {
            Console.Error.WriteLine($"forwarder buffer rejected record: {result.Status}");
            Console.Error.Flush();
        }
    }

    private void DisposeTransport()
    {
        switch (_transport)
        {
            case IAsyncDisposable asyncDisposable:
                asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
                break;

            case IDisposable disposable:
                disposable.Dispose();
                break;
        }
    }

    private DateTimeOffset? ReadLastActivity()
    {
        var ticks = Interlocked.Read(ref _lastForwarderActivityTicks);
        return ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
    }

    private void RecordActivity(DateTimeOffset timestamp) =>
        Interlocked.Exchange(ref _lastForwarderActivityTicks, timestamp.UtcTicks);

    // Called with the lifetime gate held. Admission closes before the buffer
    // stops, but the gate is not held by writers blocked on buffer capacity.
    private void StopCore()
    {
        if (_stopped)
            return;

        var writesDrained = CloseWriteAdmission();
        // Source cancellation must not cancel the final persistence of records
        // already accepted into the open chunk. Corrected DurableBuffer stop
        // also releases blocked writers and rejects late append attempts.
        _host.StopAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        writesDrained.WaitAsync(WorkerDrainTimeout).GetAwaiter().GetResult();

        try
        {
            _workerTask.WaitAsync(WorkerDrainTimeout).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine("forwarder worker did not drain within timeout");
            Console.Error.Flush();
            _workerCts.Cancel();
            // Cancel remote work, then establish termination before allowing
            // disposal. Unacknowledged sealed chunks remain for recovery.
            _workerTask.WaitAsync(WorkerDrainTimeout).GetAwaiter().GetResult();
        }
        finally
        {
            _workerCts.Cancel();
            _stopped = _workerTask.IsCompleted;
        }
    }
}
