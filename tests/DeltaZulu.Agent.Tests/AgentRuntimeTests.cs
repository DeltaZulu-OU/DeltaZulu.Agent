using System.Reactive.Linq;
using System.Reactive.Subjects;
using DeltaZulu.Agent.Runtime;
using DeltaZulu.Pipeline.Core;
using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Observability;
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
    public void MultipleBindings_ObservationCountsRetainActualProfileScope()
    {
        var observations = new AgentObservationAccumulator();
        var executor = new PassthroughExecutor();
        var runtime = new AgentRuntime([
            new ProfileBinding(new TestInput([CreateEvent("a")]), CreateProfile("p1"), executor),
            new ProfileBinding(new TestInput([CreateEvent("b"), CreateEvent("c")]), CreateProfile("p2"), executor)
        ], new RecordingSink(), observations);

        Assert.IsTrue(runtime.Run(TestContext.CancellationToken).Success);
        var counts = observations.SnapshotPipelineCounts(new CollectorObservationMetadata {
            AgentId = "test-agent", HostId = "test-host", ProfileId = "not-a-binding",
            FilterId = "not-a-filter", WindowStart = DateTimeOffset.UnixEpoch,
            WindowEnd = DateTimeOffset.UnixEpoch.AddMinutes(1)
        });
        Assert.HasCount(2, counts);
        foreach (var (profile, expected) in new[] { ("p1", 1L), ("p2", 2L) })
        {
            var count = counts.Single(c => c.Metadata.ProfileId == profile);
            Assert.AreEqual(expected, count.ReadCount);
            Assert.AreEqual(expected, count.KeptAfterFilterCount);
            Assert.AreEqual(expected, count.ForwardAttemptedCount);
            Assert.AreEqual(expected, count.ForwardedCount);
            Assert.AreEqual(0L, count.PendingForwardCount);
            Assert.IsNull(count.Metadata.FilterId);
            Assert.IsNull(count.Metadata.WindowStart);
            Assert.IsNull(count.Metadata.WindowEnd);
        }
        Assert.AreEqual(3L, observations.SnapshotSourceReads().ReadCount);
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
        var observations = new AgentObservationAccumulator();
        var runtime = new AgentRuntime([binding], sink, observations);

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
        var counts = observations.SnapshotPipelineCounts(new CollectorObservationMetadata());
        Assert.HasCount(2, counts);
        Assert.AreEqual(2L, counts.Single(c => c.Metadata.ProfileId == "initial").ReadCount);
        Assert.AreEqual(2L, counts.Single(c => c.Metadata.ProfileId == "initial").ForwardedCount);
        Assert.AreEqual(1L, counts.Single(c => c.Metadata.ProfileId == "replacement").ReadCount);
        Assert.AreEqual(1L, counts.Single(c => c.Metadata.ProfileId == "replacement").ForwardedCount);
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

    [TestMethod]
    public async Task MultipleBindings_MandatoryFailureStopsIdleSiblingAndPreservesOriginalError()
    {
        using var failedSource = new Subject<SourceEvent>();
        using var idleSource = new Subject<SourceEvent>();
        using var failed = new TrackedInput(failedSource);
        using var idle = new TrackedInput(idleSource);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var failure = new IOException("mandatory source failed");
        var sink = new RecordingSink();
        var executor = new PassthroughExecutor();
        var runtime = new AgentRuntime([
            new ProfileBinding(failed, CreateProfile("mandatory"), executor),
            new ProfileBinding(idle, CreateProfile("idle"), executor)
        ], sink);
        var run = Task.Run(() => runtime.Run(cancellation.Token));
        try
        {
            Assert.IsTrue(failed.Opened.Wait(TimeSpan.FromSeconds(5), cancellation.Token));
            Assert.IsTrue(idle.Opened.Wait(TimeSpan.FromSeconds(5), cancellation.Token));
            failedSource.OnError(failure);
            var result = await run.WaitAsync(TimeSpan.FromSeconds(3), cancellation.Token);
            Assert.IsFalse(result.Success);
            Assert.AreSame(failure, result.Error);
            Assert.IsTrue(idle.Closed.IsSet, "Runtime returned before the sibling subscription was disposed.");
        }
        finally
        {
            idleSource.OnCompleted();
            try { await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken); }
            catch (OperationCanceledException) { }
        }
    }

    [TestMethod]
    public async Task MultipleBindings_SharedWriteFailureStopsOptionalIdleProfiles()
    {
        using var firstSource = new Subject<SourceEvent>();
        using var secondSource = new Subject<SourceEvent>();
        using var first = new TrackedInput(firstSource);
        using var second = new TrackedInput(secondSource);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var failure = new IOException("shared output failed");
        var sink = new RecordingSink { WriteFailure = failure };
        var executor = new PassthroughExecutor();
        var runtime = new AgentRuntime([
            new ProfileBinding(first, CreateProfile("first", mandatory: false), executor),
            new ProfileBinding(second, CreateProfile("second", mandatory: false), executor)
        ], sink);
        var run = Task.Run(() => runtime.Run(cancellation.Token));
        try
        {
            Assert.IsTrue(first.Opened.Wait(TimeSpan.FromSeconds(5), cancellation.Token));
            Assert.IsTrue(second.Opened.Wait(TimeSpan.FromSeconds(5), cancellation.Token));
            firstSource.OnNext(CreateEvent("fail"));
            var result = await run.WaitAsync(TimeSpan.FromSeconds(3), cancellation.Token);
            Assert.IsFalse(result.Success);
            Assert.AreSame(failure, result.Error);
            Assert.IsTrue(first.Closed.IsSet);
            Assert.IsTrue(second.Closed.IsSet);
        }
        finally
        {
            firstSource.OnCompleted();
            secondSource.OnCompleted();
            try { await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken); }
            catch (OperationCanceledException) { }
        }
    }

    [TestMethod]
    public async Task MultipleBindings_CancellationWaitsForSubscriptionDisposal()
    {
        using var source = new Subject<SourceEvent>();
        using var gateEntered = new ManualResetEventSlim(false);
        using var gateRelease = new ManualResetEventSlim(false);
        using var input = new TrackedInput(source, () => {
            gateEntered.Set();
            gateRelease.Wait(TimeSpan.FromSeconds(10));
        });
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var executor = new PassthroughExecutor();
        var runtime = new AgentRuntime([
            new ProfileBinding(input, CreateProfile("gated"), executor),
            new ProfileBinding(new TestInput([]), CreateProfile("finite"), executor)
        ], new RecordingSink());
        var run = Task.Run(() => runtime.Run(cancellation.Token));
        try
        {
            Assert.IsTrue(input.Opened.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
            cancellation.Cancel();
            Assert.IsTrue(gateEntered.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
            Assert.AreNotSame(run, await Task.WhenAny(run, Task.Delay(250, TestContext.CancellationToken)),
                "Runtime returned before the source subscription released its resources.");
        }
        finally
        {
            gateRelease.Set();
            Assert.IsTrue(input.Closed.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
        }
        try
        {
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
            Assert.Fail("Caller cancellation must propagate.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Assert.IsTrue(input.Closed.IsSet);
        }
    }

    [TestMethod]
    public async Task MultipleBindings_DrainTimeoutRetainsSinkOwnershipUntilReaderTerminates()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var writeCompleted = new ManualResetEventSlim(false);
        using var terminal = new ManualResetEventSlim(false);
        using var timedOut = new ManualResetEventSlim(false);
        var observations = new AgentObservationAccumulator();
        var sink = new RecordingSink {
            BeforeWrite = () => {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("Test output gate was not released.");
                writeCompleted.Set();
            },
            OnTerminal = terminal.Set
        };
        var runtime = new AgentRuntime([
            new ProfileBinding(new TestInput([CreateEvent("first")]), CreateProfile("first"), new PassthroughExecutor()),
            new ProfileBinding(new TestInput([CreateEvent("second")]), CreateProfile("second"), new PassthroughExecutor())
        ], sink, observations, warn: message => {
            if (message.StartsWith("Channel drain did not complete", StringComparison.Ordinal))
                timedOut.Set();
        }) { OutputDrainTimeout = TimeSpan.FromMilliseconds(250) };
        var run = Task.Run(() => runtime.Run(TestContext.CancellationToken));
        var metadata = new CollectorObservationMetadata { AgentId = "test-agent", HostId = "test-host" };
        try
        {
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
            Assert.IsTrue(SpinWait.SpinUntil(() =>
                observations.SnapshotPipelineCounts(metadata).Sum(c => c.ForwardAttemptedCount) == 2,
                TimeSpan.FromSeconds(5)));
            Assert.IsTrue(timedOut.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken),
                "Drain timeout must be reported before the reader terminates.");
            Assert.IsFalse(run.IsCompleted,
                "Runtime returned to the sink owner while the output reader was still active.");
            var pending = observations.SnapshotPipelineCounts(metadata);
            Assert.AreEqual(2L, pending.Sum(c => c.PendingForwardCount));
            Assert.AreEqual(0L, pending.Sum(c => c.ForwardedCount));
            Assert.AreEqual(0L, pending.Sum(c => c.ForwardFailedCount));
            Assert.AreEqual(0L, pending.Sum(c => c.ForwardUnresolvedCount));
            Assert.IsFalse(terminal.IsSet);
        }
        finally
        {
            release.Set();
            Assert.IsTrue(writeCompleted.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
            Assert.IsTrue(terminal.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
        }

        var result = await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        Assert.IsFalse(result.Success);
        Assert.IsInstanceOfType<TimeoutException>(result.Error);
        Assert.HasCount(2, sink.Records);
        var completed = observations.SnapshotPipelineCounts(metadata);
        Assert.AreEqual(2L, completed.Sum(c => c.ForwardedCount));
        Assert.AreEqual(0L, completed.Sum(c => c.PendingForwardCount));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SingleBinding_AsynchronousWriteFailureCannotBeSuppressed(bool observe)
    {
        using var source = new Subject<SourceEvent>();
        using var input = new TrackedInput(source);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        var failure = new IOException("single-profile output failed");
        var sink = new RecordingSink { WriteFailure = failure };
        var observations = observe ? new AgentObservationAccumulator() : null;
        var runtime = new AgentRuntime([
            new ProfileBinding(input, CreateProfile("optional", mandatory: false), new PassthroughExecutor())
        ], sink, observations);
        var run = Task.Run(() => runtime.Run(cancellation.Token));
        try
        {
            Assert.IsTrue(input.Opened.Wait(TimeSpan.FromSeconds(5), cancellation.Token));
            try { source.OnNext(CreateEvent("fail")); }
            catch (IOException ex) when (ReferenceEquals(ex, failure)) { }

            var result = await run.WaitAsync(TimeSpan.FromSeconds(3), cancellation.Token);
            Assert.IsFalse(result.Success);
            Assert.AreSame(failure, result.Error);
            Assert.IsFalse(result.Degraded);
            if (observations is not null)
            {
                var counts = observations.SnapshotPipelineCounts(
                    new CollectorObservationMetadata { AgentId = "test-agent", HostId = "test-host" }).Single();
                Assert.AreEqual(1L, counts.ForwardAttemptedCount);
                Assert.AreEqual(1L, counts.ForwardFailedCount);
                Assert.AreEqual(0L, counts.PendingForwardCount);
            }
        }
        finally
        {
            cancellation.Cancel();
            try { await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SingleBinding_CancellationJoinsActiveOutputCallback(bool terminal)
    {
        using var source = new Subject<SourceEvent>();
        using var input = new TrackedInput(source);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        void Gate()
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Test output gate was not released.");
        }

        var sink = new RecordingSink {
            BeforeWrite = terminal ? null : Gate,
            OnTerminal = terminal ? Gate : null
        };
        var runtime = new AgentRuntime([
            new ProfileBinding(input, CreateProfile(), new PassthroughExecutor())
        ], sink);
        var run = Task.Run(() => runtime.Run(cancellation.Token));
        Task? producer = null;
        OperationCanceledException? observedCancellation = null;
        try
        {
            Assert.IsTrue(input.Opened.Wait(TimeSpan.FromSeconds(5), cancellation.Token));
            producer = Task.Run(() => {
                if (terminal) source.OnCompleted();
                else source.OnNext(CreateEvent("in-flight"));
            });
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5), cancellation.Token));
            cancellation.Cancel();
            Assert.AreNotSame(run, await Task.WhenAny(run, Task.Delay(250, TestContext.CancellationToken)),
                "Runtime returned while the output callback still owned the sink.");
        }
        finally
        {
            release.Set();
            if (producer is not null)
                await producer.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
            cancellation.Cancel();
            try { await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken); }
            catch (OperationCanceledException ex) when (cancellation.IsCancellationRequested)
            {
                observedCancellation = ex;
            }
        }
        Assert.IsTrue(input.Closed.IsSet);
        Assert.IsNotNull(observedCancellation, "Caller cancellation must propagate.");
        Assert.AreEqual(cancellation.Token, observedCancellation.CancellationToken);
    }

    [TestMethod]
    public async Task ReloadableProfile_RealFilterAndDelayedOutputRetainOriginatingProfile()
    {
        using var source = new Subject<SourceEvent>();
        using var input = new TrackedInput(source);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var executor = new DeltaZulu.Agent.Filter.Kql.ResourceKqlProfileExecutor();
        var observations = new AgentObservationAccumulator();
        var initial = CreateProfile("initial");
        initial.Input.Schema = "value:long";
        initial.Filter.Query = "Source | where value > 0";
        var replacement = CreateProfile("replacement");
        replacement.Input.Schema = "value:long";
        replacement.Filter.Query = "Source | where value < 0";
        var reloads = new ProfileReloadSource(initial);
        var sink = new RecordingSink {
            BeforeWrite = () => {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("Test output gate was not released.");
            }
        };
        var runtime = new AgentRuntime([
            new ProfileBinding(input, initial, executor, reloads),
            new ProfileBinding(new TestInput([]), CreateProfile("empty"), new PassthroughExecutor())
        ], sink, observations);
        var run = Task.Run(() => runtime.Run(TestContext.CancellationToken));
        var metadata = new CollectorObservationMetadata();
        SourceEvent Event(long value) => CreateEvent("test") with {
            Fields = new Dictionary<string, object?> { ["value"] = value }
        };
        try
        {
            Assert.IsTrue(input.Opened.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
            source.OnNext(Event(-1));
            source.OnNext(Event(1));
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
            reloads.NotifyProfileChanged(replacement);
            source.OnNext(Event(1));
            source.OnNext(Event(-1));
            var pending = observations.SnapshotPipelineCounts(metadata);
            Assert.HasCount(2, pending);
            foreach (var count in pending)
            {
                Assert.AreEqual(2L, count.ReadCount);
                Assert.AreEqual(1L, count.DiscardedCount);
                Assert.AreEqual(1L, count.KeptAfterFilterCount);
                Assert.AreEqual(1L, count.ForwardAttemptedCount);
                Assert.AreEqual(1L, count.PendingForwardCount);
                Assert.AreEqual(0L, count.ForwardedCount);
                Assert.AreEqual(0L, count.UnclassifiedCount);
            }
            Assert.IsTrue(pending.Any(c => c.Metadata.ProfileId == "initial"));
            Assert.IsTrue(pending.Any(c => c.Metadata.ProfileId == "replacement"));
        }
        finally
        {
            release.Set();
            source.OnCompleted();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        }
        Assert.IsTrue(run.Result.Success);
        var completed = observations.SnapshotPipelineCounts(metadata);
        Assert.HasCount(2, completed);
        foreach (var count in completed)
        {
            Assert.AreEqual(1L, count.ForwardedCount);
            Assert.AreEqual(0L, count.PendingForwardCount);
        }
        Assert.HasCount(2, sink.Records);
        Assert.AreEqual("initial", sink.Records[0].Metadata["profileId"]);
        Assert.AreEqual("replacement", sink.Records[1].Metadata["profileId"]);
        Assert.AreEqual(4L, observations.SnapshotSourceReads().ReadCount);
    }

    [TestMethod]
    public async Task ReloadableProfile_TemporalEvidenceSurvivesActualRuntimeReloadAndDelayedOutput()
    {
        using var source = new Subject<SourceEvent>();
        using var input = new TrackedInput(source);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var executor = new DeltaZulu.Agent.Filter.Kql.ResourceKqlProfileExecutor(interactive: false, requireEventTime: true);
        var observations = new AgentObservationAccumulator();
        var initial = CreateProfile("initial");
        initial.Input.Schema = "value:long,Before:datetime,After:datetime";
        initial.Filter.Query = "Source | extend EventTime = Before | where value > 0 | project value";
        var replacement = CreateProfile("replacement");
        replacement.Input.Schema = "value:long,Before:datetime,After:datetime";
        replacement.Filter.Query = "Source | extend EventTime = After | where value < 0 | project value";
        var reloads = new ProfileReloadSource(initial);
        var sink = new RecordingSink {
            BeforeWrite = () => {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("Test output gate was not released.");
            }
        };
        var runtime = new AgentRuntime([
            new ProfileBinding(input, initial, executor, reloads),
            new ProfileBinding(new TestInput([]), CreateProfile("empty"), new PassthroughExecutor())
        ], sink, observations);
        var run = Task.Run(() => runtime.Run(TestContext.CancellationToken));
        var metadata = new CollectorObservationMetadata();
        var before = new DateTime(2024, 3, 9, 10, 11, 12, DateTimeKind.Utc);
        var after = before.AddDays(1);
        SourceEvent Event(long value) => CreateEvent("test") with {
            Fields = new Dictionary<string, object?> { ["value"] = value, ["Before"] = before, ["After"] = after }
        };
        try
        {
            Assert.IsTrue(input.Opened.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
            source.OnNext(Event(-1));
            source.OnNext(Event(1));
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
            var invalid = CreateProfile("invalid");
            invalid.Input.Schema = initial.Input.Schema;
            invalid.Filter.Query = "Source | where value > 0";
            Assert.ThrowsExactly<DeltaZulu.Agent.Filter.Kql.KqlQueryExecutionException>(() => reloads.NotifyProfileChanged(invalid));
            Assert.AreSame(initial, reloads.Current);
            reloads.NotifyProfileChanged(replacement);
            source.OnNext(Event(1));
            source.OnNext(Event(-1));
            var pending = observations.SnapshotPipelineCounts(metadata);
            Assert.HasCount(2, pending);
            foreach (var count in pending)
            {
                Assert.AreEqual(2L, count.ReadCount);
                Assert.AreEqual(1L, count.DiscardedCount);
                Assert.AreEqual(1L, count.KeptAfterFilterCount);
                Assert.AreEqual(1L, count.ForwardAttemptedCount);
                Assert.AreEqual(1L, count.PendingForwardCount);
                Assert.AreEqual(0L, count.ForwardedCount);
                Assert.AreEqual(0L, count.UnclassifiedCount);
            }
            Assert.IsTrue(pending.Any(c => c.Metadata.ProfileId == "initial"));
            Assert.IsTrue(pending.Any(c => c.Metadata.ProfileId == "replacement"));
        }
        finally
        {
            release.Set();
            source.OnCompleted();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        }
        Assert.IsTrue(run.Result.Success);
        var completed = observations.SnapshotPipelineCounts(metadata);
        Assert.HasCount(2, completed);
        foreach (var count in completed)
        {
            Assert.AreEqual(1L, count.ForwardedCount);
            Assert.AreEqual(0L, count.PendingForwardCount);
        }
        Assert.HasCount(2, sink.Records);
        Assert.AreEqual("initial", sink.Records[0].Metadata["profileId"]);
        Assert.AreEqual("replacement", sink.Records[1].Metadata["profileId"]);
        Assert.AreEqual(4L, observations.SnapshotSourceReads().ReadCount);
        Assert.IsNotNull(sink.Records[0].TemporalEvidence);
        Assert.IsNotNull(sink.Records[1].TemporalEvidence);
        Assert.AreEqual("Before", sink.Records[0].TemporalEvidence!.SourceField);
        Assert.AreEqual("After", sink.Records[1].TemporalEvidence!.SourceField);
        Assert.AreEqual(before, sink.Records[0].TemporalEvidence!.CandidateObservedTime);
        Assert.AreEqual(after, sink.Records[1].TemporalEvidence!.CandidateObservedTime);
        Assert.IsTrue(sink.Records.All(record => !record.Event.ContainsKey("EventTime")));
        foreach (var record in sink.Records)
            Assert.AreEqual(record.AcquisitionId, record.TemporalEvidence!.Original.Metadata.EventUid);
    }

    private sealed class TrackedInput(IObservable<SourceEvent> source, Action? beforeClose = null) : ISourceInput, IDisposable
    {
        public string Name => "tracked";
        public ManualResetEventSlim Opened { get; } = new(false);
        public ManualResetEventSlim Closed { get; } = new(false);

        public IObservable<SourceEvent> Open(CancellationToken cancellationToken = default) =>
            Observable.Create<SourceEvent>(observer => {
                var subscription = source.Subscribe(observer);
                Opened.Set();
                return () => {
                    subscription.Dispose();
                    beforeClose?.Invoke();
                    Closed.Set();
                };
            });

        public void Dispose()
        {
            Opened.Dispose();
            Closed.Dispose();
        }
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
        public Exception? WriteFailure { get; init; }
        public Action? BeforeWrite { get; init; }
        public Action? OnTerminal { get; init; }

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
            BeforeWrite?.Invoke();
            if (WriteFailure is not null)
                throw WriteFailure;
            lock (_lock)
            {
                _records.Add(value);
            }
        }

        public void OnError(Exception error) => OnTerminal?.Invoke();

        public void OnCompleted()
        {
            OnTerminal?.Invoke();
            if (CompletionFailure is not null)
                throw CompletionFailure;
        }

        public void Dispose()
        { }
    }

    public TestContext TestContext { get; set; }
}