using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Events;

namespace DeltaZulu.Pipeline.Core;

public sealed class CompletionTrackingWriter : IOutputWriter
{
    private readonly ManualResetEventSlim _completed;
    private readonly bool _completeInner;
    private readonly IOutputWriter _inner;
    private readonly Lock _lock = new();
    private bool _closed;

    public CompletionTrackingWriter(IOutputWriter inner, ManualResetEventSlim completed, bool completeInner = true)
    {
        (_inner, _completed, _completeInner) = (inner, completed, completeInner);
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

    // A shared output failure is not an optional acquisition-profile failure.
    public Exception? TerminalSinkError {
        get {
            lock (_lock)
            {
                return field;
            }
        }
        private set;
    }

    public string Name => _inner.Name;

    public void Dispose()
    {
        // Subscription disposal alone does not join an already-entered
        // observer callback. Retain the sink and completion signal until it exits.
        lock (_lock)
        {
            _closed = true;
        }
    }

    public void OnCompleted() => Complete(null);

    public void OnError(Exception error) => Complete(error);

    private void Complete(Exception? error)
    {
        lock (_lock)
        {
            if (_closed)
                return;

            _closed = true;
            Error ??= error;
            try
            {
                if (_completeInner)
                {
                    if (error is null)
                        _inner.OnCompleted();
                    else
                        _inner.OnError(error);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                TerminalSinkError ??= ex;
                throw;
            }
            finally
            {
                _completed.Set();
            }
        }
    }

    public void OnNext(ResourceOutputRecord value) => Write(value, null);

    public void Write(ResourceOutputRecord value, Action<ResourceOutputRecord, OutputWriteOutcome>? report)
    {
        lock (_lock)
        {
            if (_closed)
            {
                report?.Invoke(value, OutputWriteOutcome.Rejected);
                return;
            }

            try
            {
                _inner.Write(value, report);
            }
            catch (Exception ex) when (_completeInner && ex is not OutOfMemoryException and not StackOverflowException)
            {
                // A failed direct output write is terminal even when the
                // source never sends a subsequent completion/error callback.
                TerminalSinkError ??= ex;
                _closed = true;
                _completed.Set();
                throw;
            }
        }
    }
}
