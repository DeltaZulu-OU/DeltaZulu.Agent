using System.Reactive.Linq;
using System.Reactive.Subjects;
using DeltaZulu.Agent.Runtime;
using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Profiles;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class AgentRuntimeTests
{
    [TestMethod]
    public void SingleBinding_ExecutesThroughPipeline()
    {
        var input = new TestInput([CreateEvent("a"), CreateEvent("b")]);
        var sink = new RecordingSink();
        var executor = new PassthroughExecutor();
        var binding = new ProfileBinding(input, CreateProfile(), executor);

        var runtime = new AgentRuntime([binding], sink);
        var result = runtime.Run(TestContext.CancellationToken);

        Assert.IsTrue(result.Success);
        Assert.IsNull(result.Error);
        Assert.IsFalse(result.Degraded);
        Assert.HasCount(2, sink.Records);
    }

    [TestMethod]
    public void MultipleBindings_AllProfilesExecute()
    {
        var input1 = new TestInput([CreateEvent("a")]);
        var input2 = new TestInput([CreateEvent("b"), CreateEvent("c")]);
        var sink = new RecordingSink();
        var executor = new PassthroughExecutor();
        var bindings = new[]
        {
            new ProfileBinding(input1, CreateProfile("p1"), executor),
            new ProfileBinding(input2, CreateProfile("p2"), executor)
        };

        var runtime = new AgentRuntime(bindings, sink);
        var result = runtime.Run(TestContext.CancellationToken);

        Assert.IsTrue(result.Success);
        Assert.HasCount(3, sink.Records);
    }

    [TestMethod]
    public void NonMandatoryProfile_ErrorDoesNotFailRuntime()
    {
        var goodInput = new TestInput([CreateEvent("ok")]);
        var badInput = new FailingInput();
        var sink = new RecordingSink();
        var executor = new PassthroughExecutor();
        var bindings = new[]
        {
            new ProfileBinding(goodInput, CreateProfile("good"), executor),
            new ProfileBinding(badInput, CreateProfile("bad", mandatory: false), executor)
        };

        var runtime = new AgentRuntime(bindings, sink);
        var result = runtime.Run(TestContext.CancellationToken);

        Assert.IsTrue(result.Success);
        Assert.IsTrue(result.Degraded);
        Assert.IsNotNull(result.Warnings);
        Assert.HasCount(1, result.Warnings);
        Assert.Contains("bad", result.Warnings[0]);
        Assert.HasCount(1, sink.Records);
    }

    [TestMethod]
    public void MandatoryProfile_ErrorFailsRuntime()
    {
        var badInput = new FailingInput();
        var goodInput = new TestInput([CreateEvent("ok")]);
        var sink = new RecordingSink();
        var executor = new PassthroughExecutor();
        var bindings = new[]
        {
            new ProfileBinding(goodInput, CreateProfile("good"), executor),
            new ProfileBinding(badInput, CreateProfile("bad", mandatory: true), executor)
        };

        var runtime = new AgentRuntime(bindings, sink);
        var result = runtime.Run(TestContext.CancellationToken);

        Assert.IsFalse(result.Success);
        Assert.IsNotNull(result.Error);
    }

    [TestMethod]
    public void NonMandatoryProfile_WarnCallbackInvoked()
    {
        var badInput = new FailingInput();
        var goodInput = new TestInput([CreateEvent("ok")]);
        var sink = new RecordingSink();
        var executor = new PassthroughExecutor();
        var warnings = new List<string>();
        var bindings = new[]
        {
            new ProfileBinding(goodInput, CreateProfile("good"), executor),
            new ProfileBinding(badInput, CreateProfile("bad", mandatory: false), executor)
        };

        var runtime = new AgentRuntime(bindings, sink, warn: warnings.Add);
        var result = runtime.Run(TestContext.CancellationToken);

        Assert.IsTrue(result.Success);
        Assert.HasCount(1, warnings);
        Assert.Contains("bad", warnings[0]);
    }

    [TestMethod]
    public void SingleBinding_NonMandatory_ErrorDoesNotFailRuntime()
    {
        var badInput = new FailingInput();
        var sink = new RecordingSink();
        var executor = new PassthroughExecutor();
        var binding = new ProfileBinding(badInput, CreateProfile("solo", mandatory: false), executor);

        var runtime = new AgentRuntime([binding], sink);
        var result = runtime.Run(TestContext.CancellationToken);

        Assert.IsTrue(result.Success);
        Assert.IsNull(result.Error);
        Assert.IsTrue(result.Degraded);
        Assert.IsNotNull(result.Warnings);
        Assert.Contains("solo", result.Warnings[0]);
    }

    [TestMethod]
    public void SingleBinding_NonMandatory_WarnCallbackInvoked()
    {
        var badInput = new FailingInput();
        var sink = new RecordingSink();
        var executor = new PassthroughExecutor();
        var warnings = new List<string>();
        var binding = new ProfileBinding(badInput, CreateProfile("solo", mandatory: false), executor);

        var runtime = new AgentRuntime([binding], sink, warn: warnings.Add);
        var result = runtime.Run(TestContext.CancellationToken);

        Assert.IsTrue(result.Success);
        Assert.HasCount(1, warnings);
        Assert.Contains("solo", warnings[0]);
    }

    [TestMethod]
    public void SingleBinding_NonMandatory_StartupExceptionDoesNotFailRuntime()
    {
        var badInput = new ThrowingOpenInput();
        var sink = new RecordingSink();
        var executor = new PassthroughExecutor();
        var warnings = new List<string>();
        var binding = new ProfileBinding(badInput, CreateProfile("solo", mandatory: false), executor);

        var runtime = new AgentRuntime([binding], sink, warn: warnings.Add);
        var result = runtime.Run(TestContext.CancellationToken);

        Assert.IsTrue(result.Success);
        Assert.IsNull(result.Error);
        Assert.IsTrue(result.Degraded);
        Assert.HasCount(1, warnings);
        Assert.HasCount(1, result.Warnings!);
        Assert.Contains("solo", warnings[0]);
    }

    [TestMethod]
    public void SingleBinding_Mandatory_StartupExceptionFailsRuntime()
    {
        var badInput = new ThrowingOpenInput();
        var sink = new RecordingSink();
        var executor = new PassthroughExecutor();
        var binding = new ProfileBinding(badInput, CreateProfile("solo", mandatory: true), executor);

        var runtime = new AgentRuntime([binding], sink);
        var result = runtime.Run(TestContext.CancellationToken);

        Assert.IsFalse(result.Success);
        Assert.IsNotNull(result.Error);
    }

    [TestMethod]
    public void Cancellation_PropagatesAllProfiles()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var input = new TestInput([CreateEvent("a")]);
        var sink = new RecordingSink();
        var executor = new PassthroughExecutor();
        var binding = new ProfileBinding(input, CreateProfile(), executor);

        var runtime = new AgentRuntime([binding], sink);
        Assert.ThrowsExactly<OperationCanceledException>(() => runtime.Run(cts.Token));
    }

    [TestMethod]
    public void ReloadableProfile_UsesNotifiedProfileForSubsequentEvents()
    {
        using var source = new Subject<SourceEvent>();
        var input = new ObservableInput(source);
        var sink = new RecordingSink();
        var executor = new PassthroughExecutor();
        var initialProfile = CreateProfile("initial");
        var reloads = new ProfileReloadSource(initialProfile);
        var binding = new ProfileBinding(input, initialProfile, executor, reloads);
        var runtime = new AgentRuntime([binding], sink);

        var runTask = Task.Run(() => runtime.Run(TestContext.CancellationToken));
        Assert.IsTrue(input.Opened.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
        source.OnNext(CreateEvent("before"));
        source.OnNext(CreateEvent("also-before"));
        Assert.IsTrue(SpinWait.SpinUntil(() => sink.Records.Count == 2, TimeSpan.FromSeconds(5)));

        reloads.NotifyProfileChanged(CreateProfile("replacement"));
        source.OnNext(CreateEvent("after"));
        source.OnCompleted();

        Assert.IsTrue(runTask.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
        Assert.IsTrue(runTask.Result.Success);
        Assert.HasCount(3, sink.Records);
        Assert.AreEqual("initial", sink.Records[0].Metadata["profileId"]);
        Assert.AreEqual("initial", sink.Records[1].Metadata["profileId"]);
        Assert.AreEqual("replacement", sink.Records[2].Metadata["profileId"]);
        Assert.AreEqual(2, executor.ExecuteCount);
    }

    [TestMethod]
    public void ReloadableProfile_NotificationWaitsForInFlightEventBeforeSwap()
    {
        using var source = new Subject<SourceEvent>();
        var input = new ObservableInput(source);
        var sink = new RecordingSink();
        var executor = new BlockingFirstEventExecutor();
        var initialProfile = CreateProfile("initial");
        var reloads = new ProfileReloadSource(initialProfile);
        var binding = new ProfileBinding(input, initialProfile, executor, reloads);
        var runtime = new AgentRuntime([binding], sink);

        var runTask = Task.Run(() => runtime.Run(TestContext.CancellationToken));
        Assert.IsTrue(input.Opened.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));

        var firstWrite = Task.Run(() => source.OnNext(CreateEvent("before")), TestContext.CancellationToken);
        Assert.IsTrue(executor.FirstEventStarted.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));

        var reloadTask = Task.Run(() => reloads.NotifyProfileChanged(CreateProfile("replacement")), TestContext.CancellationToken);
        Assert.IsFalse(reloadTask.Wait(TimeSpan.FromMilliseconds(100), TestContext.CancellationToken));

        executor.ReleaseFirstEvent.Set();
        Assert.IsTrue(firstWrite.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
        Assert.IsTrue(reloadTask.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));

        source.OnNext(CreateEvent("after"));
        source.OnCompleted();

        Assert.IsTrue(runTask.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
        Assert.IsTrue(runTask.Result.Success);
        Assert.HasCount(2, sink.Records);
        Assert.AreEqual("initial", sink.Records[0].Metadata["profileId"]);
        Assert.AreEqual("replacement", sink.Records[1].Metadata["profileId"]);
    }

    [TestMethod]
    public void ReloadableProfile_RejectsUnsupportedQueryWithoutReplacingActiveProfile()
    {
        using var source = new Subject<SourceEvent>();
        var input = new ObservableInput(source);
        var sink = new RecordingSink();
        using var executor = new DeltaZulu.Agent.Filter.Kql.ResourceKqlProfileExecutor();
        var initial = CreateProfile("initial");
        var reloads = new ProfileReloadSource(initial);
        var runtime = new AgentRuntime([new ProfileBinding(input, initial, executor, reloads)], sink);
        var run = Task.Run(() => runtime.Run(TestContext.CancellationToken));
        Assert.IsTrue(input.Opened.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
        try
        {
            source.OnNext(CreateEvent("before"));
            var invalid = CreateProfile("invalid");
            invalid.Filter = new ResourceFilter { Query = "Source | limit 1" };
            Assert.ThrowsExactly<DeltaZulu.Agent.Filter.Kql.KqlQueryExecutionException>(() => reloads.NotifyProfileChanged(invalid));
            Assert.AreSame(initial, reloads.Current);
            source.OnNext(CreateEvent("after"));
        }
        finally
        {
            source.OnCompleted();
        }
        Assert.IsTrue(run.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
        Assert.IsTrue(run.Result.Success);
        Assert.HasCount(2, sink.Records);
        Assert.IsTrue(sink.Records.All(record => Equals(record.Metadata["profileId"], "initial")));
    }

    [TestMethod]
    public void SingleBinding_AsynchronousSinkCompletionFailureFailsRuntime()
    {
        using var source = new Subject<SourceEvent>();
        var input = new ObservableInput(source);
        var failure = new IOException("sink completion failed");
        var sink = new RecordingSink { CompletionFailure = failure };
        var runtime = new AgentRuntime([new ProfileBinding(input, CreateProfile(), new PassthroughExecutor())], sink);
        var run = Task.Run(() => runtime.Run(TestContext.CancellationToken));
        Assert.IsTrue(input.Opened.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
        source.OnNext(CreateEvent("before-completion"));
        try
        {
            source.OnCompleted();
        }
        catch (IOException ex) when (ReferenceEquals(ex, failure))
        {
            // The producer may observe the terminal sink error. The runtime
            // must also report it rather than treating completion as successful.
        }

        Assert.IsTrue(run.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
        Assert.HasCount(1, sink.Records);
        Assert.IsFalse(run.Result.Success);
        Assert.AreSame(failure, run.Result.Error);
    }

    [TestMethod]
    public void SingleBinding_OptionalProfileCannotSuppressSinkCompletionFailure()
    {
        var failure = new IOException("sink completion failed");
        var sink = new RecordingSink { CompletionFailure = failure };
        var input = new TestInput([CreateEvent("before-completion")]);
        var binding = new ProfileBinding(input, CreateProfile(mandatory: false), new PassthroughExecutor());

        var result = new AgentRuntime([binding], sink).Run(TestContext.CancellationToken);

        Assert.HasCount(1, sink.Records);
        Assert.IsFalse(result.Success);
        Assert.AreSame(failure, result.Error);
    }

    private static ResourceProfile CreateProfile(string id = "test", bool mandatory = true) => new() {
        SchemaVersion = 1,
        Id = id,
        Name = id,
        Version = "1.0.0",
        Mandatory = mandatory,
        Resource = new ResourceDescriptor { Platform = "test", Family = "test" },
        Input = new ResourceInputContract { Table = "Source" },
        Output = new ResourceOutputContract { Format = "ndjson" }
    };

    private static SourceEvent CreateEvent(string label) => new(
        new ResourceMetadata {
            SourceType = "test",
            SourceName = "test",
            Platform = "test",
            CollectorId = "test",
            Hostname = "test"
        },
        new Dictionary<string, object?> { ["label"] = label });

    private sealed class ObservableInput : ISourceInput
    {
        private readonly IObservable<SourceEvent> _source;

        public ObservableInput(IObservable<SourceEvent> source)
        {
            _source = source;
        }

        public string Name => "observable";
        public ManualResetEventSlim Opened { get; } = new(false);

        public IObservable<SourceEvent> Open(CancellationToken cancellationToken = default) =>
            Observable.Create<SourceEvent>(observer => {
                var subscription = _source.Subscribe(observer);
                Opened.Set();
                return subscription;
            });
    }

    private sealed class TestInput : ISourceInput
    {
        private readonly IReadOnlyList<SourceEvent> _events;

        public TestInput(IReadOnlyList<SourceEvent> events)
        {
            _events = events;
        }

        public string Name => "test";

        public IObservable<SourceEvent> Open(CancellationToken cancellationToken = default) => _events.ToObservable();
    }

    private sealed class FailingInput : ISourceInput
    {
        public string Name => "failing";

        public IObservable<SourceEvent> Open(CancellationToken cancellationToken = default) =>
            Observable.Throw<SourceEvent>(new InvalidOperationException("input failed"));
    }

    private sealed class ThrowingOpenInput : ISourceInput
    {
        public string Name => "throwing";

        public IObservable<SourceEvent> Open(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("input open failed");
    }

    private sealed class PassthroughExecutor : IProfileExecutor
    {
        private int _executeCount;

        public int ExecuteCount => Volatile.Read(ref _executeCount);

        public IObservable<ResourceOutputRecord> Execute(
            IObservable<SourceEvent> source,
            ResourceProfile profile,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _executeCount);
            return source.Select(o => ResourceOutputRecord.FromSource(o, profile.Id, profile.Version));
        }

        public void Dispose()
        { }
    }

    private sealed class BlockingFirstEventExecutor : IProfileExecutor
    {
        public ManualResetEventSlim FirstEventStarted { get; } = new(false);
        public ManualResetEventSlim ReleaseFirstEvent { get; } = new(false);
        private int _eventCount;

        public IObservable<ResourceOutputRecord> Execute(
            IObservable<SourceEvent> source,
            ResourceProfile profile,
            CancellationToken cancellationToken = default) =>
            source.SelectMany(sourceEvent => Observable.Create<ResourceOutputRecord>(observer => {
                if (Interlocked.Increment(ref _eventCount) == 1)
                {
                    FirstEventStarted.Set();
                    ReleaseFirstEvent.Wait(cancellationToken);
                }

                observer.OnNext(ResourceOutputRecord.FromSource(sourceEvent, profile.Id, profile.Version));
                observer.OnCompleted();
                return () => { };
            }));

        public void Dispose()
        { }
    }

    private sealed class RecordingSink : IOutputWriter
    {
        private readonly Lock _lock = new();
        private readonly List<ResourceOutputRecord> _records = [];

        public string Name => "recording";
        public Exception? CompletionFailure { get; init; }

        public IReadOnlyList<ResourceOutputRecord> Records {
            get {
                lock (_lock)
                {
                    return [.. _records];
                }
            }
        }

        public void OnNext(ResourceOutputRecord value)
        {
            lock (_lock)
            {
                _records.Add(value);
            }
        }

        public void OnError(Exception error)
        { }

        public void OnCompleted()
        {
            if (CompletionFailure is not null)
                throw CompletionFailure;
        }

        public void Dispose()
        { }
    }

    public TestContext TestContext { get; set; }
}