using System.Threading.Channels;
using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Events;

namespace DeltaZulu.Pipeline.Core;

/// <summary>
/// Serializes concurrent writers into one output sink. Completion and errors are terminal: records
/// accepted before the terminal signal are drained before the underlying sink is notified.
/// </summary>
public sealed class ChannelOutputMultiplexer : IOutputWriter
{
    internal TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(30);

    private readonly record struct PendingOutput(ResourceOutputRecord Record, Action<ResourceOutputRecord, OutputWriteOutcome>? Report);

    private readonly Channel<PendingOutput> _channel = Channel.CreateBounded<PendingOutput>(new BoundedChannelOptions(65_536) {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait
    });

    private readonly IOutputWriter _inner;
    private readonly Lock _lock = new();
    private readonly Task _reader;
    private readonly TaskCompletionSource<Exception> _failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _terminal;

    public ChannelOutputMultiplexer(IOutputWriter inner)
    {
        _inner = inner;
        _reader = Task.Run(ReadMessages);
    }

    public Exception? Error {
        get {
            lock (_lock)
            {
                return field;
            }
        }
        private set;
    }

    public string Name => _inner.Name;

    internal Task<Exception> Failure => _failure.Task;

    public void Complete() => TryComplete();

    internal bool TryComplete()
    {
        CompleteChannel();
        if (_reader.Wait(DrainTimeout))
            return true;

        CaptureError(new TimeoutException($"Channel drain did not complete within {DrainTimeout.TotalSeconds}s."));
        return false;
    }

    internal void WaitForTermination() => _reader.GetAwaiter().GetResult();

    public void Dispose() => Complete();

    public void OnCompleted()
    {
        CompleteChannel();
    }

    public void OnError(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);

        lock (_lock)
        {
            if (_terminal)
            {
                return;
            }

            _terminal = true;
            Error = error;
            _failure.TrySetResult(error);
            // Publish terminal state and close admission together before the reader
            // can abandon pending records after a sink failure.
            _channel.Writer.TryComplete(error);
        }
    }

    public void OnNext(ResourceOutputRecord value) => Write(value, null);

    public void Write(ResourceOutputRecord value, Action<ResourceOutputRecord, OutputWriteOutcome>? report)
    {
        var pending = new PendingOutput(value, report);
        try
        {
            if (!_channel.Writer.TryWrite(pending))
                _channel.Writer.WriteAsync(pending).AsTask().GetAwaiter().GetResult();
        }
        catch (ChannelClosedException)
        {
            report?.Invoke(value, OutputWriteOutcome.Rejected);
            throw new InvalidOperationException("Cannot write to a completed output multiplexer.");
        }
    }

    private void CaptureError(Exception exception)
    {
        lock (_lock)
        {
            Error ??= exception;
            _failure.TrySetResult(Error);
        }
    }

    private async Task ReadMessages()
    {
        try
        {
            await foreach (var pending in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                _inner.Write(pending.Record, pending.Report);
            }
        }
        catch (Exception ex)
        {
            CaptureError(ex);
            CompleteChannel();
            // The failing sink is terminal. Account for records that were admitted
            // to the channel but never submitted to that sink.
            while (_channel.Reader.TryRead(out var pending))
                pending.Report?.Invoke(pending.Record, OutputWriteOutcome.Failed);
        }

        NotifyInnerOfTerminalState();
    }

    private void NotifyInnerOfTerminalState()
    {
        try
        {
            if (Error is { } error)
            {
                _inner.OnError(error);
            }
            else
            {
                _inner.OnCompleted();
            }
        }
        catch (Exception ex)
        {
            CaptureError(ex);
        }
    }

    private void CompleteChannel()
    {
        lock (_lock)
        {
            if (_terminal)
            {
                return;
            }

            _terminal = true;
            _channel.Writer.TryComplete();
        }
    }
}
