using System.Reactive.Disposables;
using System.Reactive.Linq;
using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Events;

namespace DeltaZulu.Pipeline.Core;

public sealed class ResourcePipeline
{
    private readonly Func<ResourceOutputRecord, ResourceOutputRecord> _enrichAfterFilter;
    private readonly Func<IObservable<SourceEvent>, IObservable<ResourceOutputRecord>> _executeProfiles;
    private readonly ISourceInput _input;
    private readonly AgentObservationAccumulator? _observations;
    private readonly IOutputWriter _sink;

    // The runtime records reads inside the active profile execution, including reloads.
    internal bool ObserveSourceReads { get; init; } = true;

    public ResourcePipeline(
        ISourceInput input,
        Func<IObservable<SourceEvent>, IObservable<ResourceOutputRecord>> executeProfiles,
        IOutputWriter sink,
        AgentObservationAccumulator? observations = null,
        Func<ResourceOutputRecord, ResourceOutputRecord>? enrichAfterFilter = null)
    {
        _input = input;
        _executeProfiles = executeProfiles;
        _sink = sink;
        _observations = observations;
        _enrichAfterFilter = enrichAfterFilter ?? (record => record);
    }

    public IDisposable Start(CancellationToken cancellationToken = default)
    {
        var source = _input.Open(cancellationToken);
        if (ObserveSourceReads && _observations is not null)
        {
            source = source.Select(item => _observations.ObserveRead(item));
        }

        // Logstash-style stage order:
        // input -> filter/profile projection -> deterministic enrichment -> output writer.
        // Keep enrichment here rather than in ResourceOutputRecord factories so filters evaluate
        // source-native fields and output plugins receive the final enriched record.
        var filtered = _executeProfiles(source);
        if (_observations is not null)
        {
            filtered = filtered.Do(_observations.RecordKeptAfterFilter);
        }

        // A rejected schema must not expose the original evidence to further
        // transformations that assume successful profile evaluation.
        var enriched = filtered.Select(record => record.SchemaConflicts is { Count: > 0 } || record.QueryFailure is not null
            ? record : _enrichAfterFilter(record));

        IObserver<ResourceOutputRecord> observer = _observations is null
            ? _sink
            : new ForwardingObservationSink(_sink, _observations);
        var subscription = enriched.Subscribe(observer);
        return Disposable.Create(() => {
            subscription.Dispose();
            _sink.Dispose();
        });
    }

    private sealed class ForwardingObservationSink : IObserver<ResourceOutputRecord>
    {
        private readonly IOutputWriter _inner;
        private readonly AgentObservationAccumulator _observations;
        private readonly Action<ResourceOutputRecord, OutputWriteOutcome> _report;

        public ForwardingObservationSink(IOutputWriter inner, AgentObservationAccumulator observations)
        {
            _inner = inner;
            _observations = observations;
            _report = observations.RecordOutputOutcome;
        }

        public void OnCompleted() => _inner.OnCompleted();

        public void OnError(Exception error) => _inner.OnError(error);

        public void OnNext(ResourceOutputRecord value)
        {
            _inner.Write(_observations.ObserveOutputAttempt(value), _report);
        }
    }
}
