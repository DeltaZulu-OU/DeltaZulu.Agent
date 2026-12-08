using DeltaZulu.Pipeline.Core.Events;

namespace DeltaZulu.Pipeline.Core.Abstractions;

public interface IOutputWriter : IObserver<ResourceOutputRecord>, IDisposable
{
    string Name { get; }

    /// <summary>
    /// Submits one record and reports its eventual local output outcome, not remote
    /// delivery or disk persistence. Asynchronous wrappers must pass the report to
    /// the actual sink. Report must not throw.
    /// </summary>
    void Write(ResourceOutputRecord value, Action<ResourceOutputRecord, OutputWriteOutcome>? report)
    {
        try
        {
            OnNext(value);
        }
        catch (OperationCanceledException)
        {
            report?.Invoke(value, OutputWriteOutcome.Unresolved);
            throw;
        }
        catch
        {
            report?.Invoke(value, OutputWriteOutcome.Failed);
            throw;
        }

        report?.Invoke(value, OutputWriteOutcome.Accepted);
    }
}

public enum OutputWriteOutcome
{
    Accepted,
    Rejected,
    Failed,
    Unresolved
}
