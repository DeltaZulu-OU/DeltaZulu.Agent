using System.Reactive.Linq;
using System.Text.Json;
using DeltaZulu.Agent.Runtime;
using DeltaZulu.Forward;
using DeltaZulu.Pipeline.Core;
using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Delivery;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Ndjson;
using DeltaZulu.Pipeline.Core.Observability;
using DeltaZulu.Pipeline.Core.Profiles;
using DeltaZulu.Pipeline.Enrichment.Events;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class PipelineIntegrationTests
{
    [TestMethod]
    public void EndToEnd_InputThroughExecutorToSink()
    {
        var events = Enumerable.Range(1, 5)
            .Select(i => CreateEvent($"evt-{i}"))
            .ToList();
        var input = new TestInput(events);
        var sink = new RecordingSink();
        var executor = new PassthroughExecutor();
        var binding = new ProfileBinding(input, CreateProfile(), executor);

        var runtime = new AgentRuntime([binding], sink);
        var result = runtime.Run(TestContext.CancellationToken);

        Assert.IsTrue(result.Success);
        Assert.HasCount(5, sink.Records);
        for (var i = 0; i < 5; i++)
        {
            Assert.AreEqual($"evt-{i + 1}", sink.Records[i].Event["label"]);
        }
    }

    [TestMethod]
    public void EndToEnd_WithObservationAccumulator()
    {
        var events = new[]
        {
            CreateEvent("a", eventId: 100),
            CreateEvent("b", eventId: 100),
            CreateEvent("c", eventId: 200)
        };
        var input = new TestInput(events);
        var sink = new RecordingSink();
        var observations = new AgentObservationAccumulator();
        var executor = new PassthroughExecutor();
        var binding = new ProfileBinding(input, CreateProfile(), executor);

        var runtime = new AgentRuntime([binding], sink, observations);
        var result = runtime.Run(TestContext.CancellationToken);

        Assert.IsTrue(result.Success);
        Assert.HasCount(3, sink.Records);

        var counts = observations.SnapshotPipelineCounts(new CollectorObservationMetadata {
            AgentId = "test-agent",
            HostId = "test-host"
        });
        Assert.HasCount(2, counts);
        Assert.AreEqual(2, counts[0].ReadCount);
        Assert.AreEqual(1, counts[1].ReadCount);
    }

    [TestMethod]
    public void EndToEnd_MultiProfile_InterleavedOutput()
    {
        var input1 = new TestInput([CreateEvent("from-p1-a"), CreateEvent("from-p1-b")]);
        var input2 = new TestInput([CreateEvent("from-p2-a")]);
        var sink = new RecordingSink();
        var executor = new PassthroughExecutor();
        var bindings = new[]
        {
            new ProfileBinding(input1, CreateProfile("profile-1"), executor),
            new ProfileBinding(input2, CreateProfile("profile-2"), executor)
        };

        var observations = new AgentObservationAccumulator();
        var runtime = new AgentRuntime(bindings, sink, observations);
        var result = runtime.Run(TestContext.CancellationToken);

        Assert.IsTrue(result.Success);
        Assert.HasCount(3, sink.Records);
        var counts = observations.SnapshotPipelineCounts(new CollectorObservationMetadata {
            AgentId = "test-agent", HostId = "test-host"
        });
        Assert.HasCount(2, counts);
        Assert.AreEqual(3L, counts.Sum(c => c.ForwardAttemptedCount));
        Assert.AreEqual(3L, counts.Sum(c => c.ForwardedCount));
        Assert.AreEqual(0L, counts.Sum(c => c.PendingForwardCount));
        Assert.AreEqual(2L, counts.Single(c => c.Metadata.ProfileId == "profile-1").ForwardedCount);
        Assert.AreEqual(1L, counts.Single(c => c.Metadata.ProfileId == "profile-2").ForwardedCount);
    }

    [TestMethod]
    public void ResourcePipeline_QueueAdmissionDoesNotCountAsCompletedOutput()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var mux = new ChannelOutputMultiplexer(new GatedSink(entered, release));
        var observations = new AgentObservationAccumulator();
        var pipeline = new ResourcePipeline(new TestInput([CreateEvent("queued")]),
            source => source.Select(item => ResourceOutputRecord.FromSource(item)),
            mux, observations);
        using var subscription = pipeline.Start(TestContext.CancellationToken);
        var metadata = new CollectorObservationMetadata { AgentId = "test-agent", HostId = "test-host" };
        try
        {
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10), TestContext.CancellationToken));
            var counts = observations.SnapshotPipelineCounts(metadata).Single();
            Assert.AreEqual(0L, counts.ForwardedCount,
                "Admission to the channel is not sink acceptance.");
            Assert.AreEqual(1L, counts.ForwardAttemptedCount);
            Assert.AreEqual(1L, counts.PendingForwardCount);
        }
        finally
        {
            release.Set();
            mux.Complete();
        }

        Assert.IsNull(mux.Error);
        var completed = observations.SnapshotPipelineCounts(metadata).Single();
        Assert.AreEqual(1L, completed.ForwardedCount);
        Assert.AreEqual(0L, completed.PendingForwardCount);
    }

    [TestMethod]
    public void ResourcePipeline_MultiplexerDrainTimeoutDoesNotInventOutputOutcomes()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var mux = new ChannelOutputMultiplexer(new GatedSink(entered, release)) {
            DrainTimeout = TimeSpan.FromSeconds(1)
        };
        var observations = new AgentObservationAccumulator();
        var pipeline = new ResourcePipeline(new TestInput([CreateEvent("executing"), CreateEvent("queued")]),
            source => source.Select(item => ResourceOutputRecord.FromSource(item)),
            mux, observations);
        using var subscription = pipeline.Start(TestContext.CancellationToken);
        var metadata = new CollectorObservationMetadata { AgentId = "test-agent", HostId = "test-host" };
        try
        {
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10), TestContext.CancellationToken));
            mux.Complete();
            Assert.IsInstanceOfType<TimeoutException>(mux.Error);
            var counts = observations.SnapshotPipelineCounts(metadata).Single();
            Assert.AreEqual(2L, counts.ForwardAttemptedCount);
            Assert.AreEqual(2L, counts.PendingForwardCount);
            Assert.AreEqual(0L, counts.ForwardedCount);
            Assert.AreEqual(0L, counts.ForwardFailedCount);
            Assert.AreEqual(0L, counts.ForwardUnresolvedCount);
        }
        finally
        {
            release.Set();
            mux.Complete();
        }

        Assert.IsInstanceOfType<TimeoutException>(mux.Error);
        var completed = observations.SnapshotPipelineCounts(metadata).Single();
        Assert.AreEqual(2L, completed.ForwardedCount);
        Assert.AreEqual(0L, completed.PendingForwardCount);
        Assert.AreEqual(0L, completed.ForwardFailedCount);
        Assert.AreEqual(0L, completed.ForwardUnresolvedCount);
    }

    [TestMethod]
    public void ResourcePipeline_BufferRejectionDoesNotCountAsAcceptedOutput()
    {
        var directory = Directory.CreateTempSubdirectory("deltazulu-output-tests-");
        try
        {
            using var sink = new DeltaZulu.Pipeline.Outputs.Forwarder.BufferedForwarderSink(
                new DeltaZulu.DurableBuffer.Configuration.DurableBufferOptions {
                    StoragePath = directory.FullName,
                    MaxChunkRecords = 1,
                    MaxChunkBytes = 4096,
                    MaxChunkAge = TimeSpan.FromMinutes(5)
                }, new AcceptingTransport(), cancellationToken: TestContext.CancellationToken);
            var observations = new AgentObservationAccumulator();
            var pipeline = new ResourcePipeline(new TestInput([CreateEvent(new string('x', 8192)), CreateEvent("valid")]),
                source => source.Select(item => ResourceOutputRecord.FromSource(item)),
                sink, observations);
            using var subscription = pipeline.Start(TestContext.CancellationToken);

            var health = sink.GetHealthSnapshot();
            Assert.AreEqual(1L, health.Buffer.RecordsRejectedTotal);
            Assert.AreEqual(1L, health.Buffer.RecordsAcceptedTotal);
            var counts = observations.SnapshotPipelineCounts(new CollectorObservationMetadata {
                AgentId = "test-agent", HostId = "test-host"
            }).Single();
            Assert.AreEqual(2L, counts.ReadCount);
            Assert.AreEqual(1L, counts.ForwardedCount,
                "A rejected durable-buffer write must not count as accepted output.");
            Assert.AreEqual(2L, counts.ForwardAttemptedCount);
            Assert.AreEqual(1L, counts.ForwardFailedCount);
            Assert.AreEqual(1L, counts.ForwardRejectedCount);
            Assert.AreEqual(0L, counts.PendingForwardCount);
            Assert.AreEqual(0L, counts.ForwardUnresolvedCount);

            using var diagnostics = new RecordingSink();
            using var reporter = new DeltaZulu.Pipeline.Outputs.Forwarder.ForwarderHealthReporter(
                sink, diagnostics, new CollectorObservationMetadata { AgentId = "test-agent", HostId = "test-host" },
                TimeSpan.FromHours(1), observations);
            reporter.EmitHealthSnapshot();
            var healthRecord = diagnostics.Records.Single();
            Assert.AreEqual(2L, healthRecord.Event["recordsReadTotal"]);
            Assert.AreEqual(1L, healthRecord.Event["recordsAcceptedTotal"]);
            Assert.IsNull(healthRecord.Event["lastEventUtc"]);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void ResourcePipeline_TerminalSinkFailureAccountsForAbandonedQueue()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var mux = new ChannelOutputMultiplexer(new GatedSink(entered, release, fail: true));
        var observations = new AgentObservationAccumulator();
        var pipeline = new ResourcePipeline(new TestInput([CreateEvent("first"), CreateEvent("second"), CreateEvent("third")]),
            source => source.Select(item => ResourceOutputRecord.FromSource(item)),
            mux, observations);
        using var subscription = pipeline.Start(TestContext.CancellationToken);
        var metadata = new CollectorObservationMetadata { AgentId = "test-agent", HostId = "test-host" };
        try
        {
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10), TestContext.CancellationToken));
            Assert.AreEqual(3L, observations.SnapshotPipelineCounts(metadata).Single().PendingForwardCount);
        }
        finally
        {
            release.Set();
            mux.Complete();
        }

        Assert.IsNotNull(mux.Error);
        var counts = observations.SnapshotPipelineCounts(metadata).Single();
        Assert.AreEqual(3L, counts.ForwardAttemptedCount);
        Assert.AreEqual(0L, counts.ForwardedCount);
        Assert.AreEqual(3L, counts.ForwardFailedCount);
        Assert.AreEqual(0L, counts.ForwardRejectedCount);
        Assert.AreEqual(0L, counts.PendingForwardCount);
        Assert.AreEqual(0L, counts.ForwardUnresolvedCount);
    }

    [TestMethod]
    public void ResourcePipeline_SourceObservationKeySurvivesDerivedProviderAlias()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var mux = new ChannelOutputMultiplexer(new GatedSink(entered, release));
        var observations = new AgentObservationAccumulator();
        var original = CreateEvent("original");
        var expectedKey = LogTelemetryKey.FromSourceEvent(original);
        var pipeline = new ResourcePipeline(new TestInput([original]),
            source => source.Select(item => {
                var output = ResourceOutputRecord.FromSource(item);
                var fields = new Dictionary<string, object?>(output.Event, StringComparer.Ordinal) {
                    ["Provider"] = "derived-provider-alias"
                };
                return output with { Event = fields };
            }), mux, observations);
        using var subscription = pipeline.Start(TestContext.CancellationToken);
        var metadata = new CollectorObservationMetadata { AgentId = "test-agent", HostId = "test-host" };
        try
        {
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10), TestContext.CancellationToken));
            var counts = observations.SnapshotPipelineCounts(metadata);
            Assert.HasCount(1, counts);
            Assert.AreEqual(expectedKey, counts[0].LogKey);
            Assert.AreEqual(1L, counts[0].ReadCount);
            Assert.AreEqual(1L, counts[0].KeptAfterFilterCount);
            Assert.AreEqual(1L, counts[0].PendingForwardCount);
        }
        finally
        {
            release.Set();
            mux.Complete();
        }

        Assert.IsNull(mux.Error);
        var completed = observations.SnapshotPipelineCounts(metadata).Single();
        Assert.AreEqual(expectedKey, completed.LogKey);
        Assert.AreEqual(1L, completed.ForwardedCount);
        Assert.AreEqual(0L, completed.PendingForwardCount);
    }

    [TestMethod]
    public void ChannelOutputMultiplexer_ClosedAdmissionReportsExactlyOneRejection()
    {
        using var sink = new RecordingSink();
        using var mux = new ChannelOutputMultiplexer(sink);
        mux.Complete();
        var output = ResourceOutputRecord.FromSource(CreateEvent("late"));
        var outcomes = new List<OutputWriteOutcome>();

        Assert.ThrowsExactly<InvalidOperationException>(() => mux.Write(output, (_, outcome) => outcomes.Add(outcome)));

        Assert.HasCount(1, outcomes);
        Assert.AreEqual(OutputWriteOutcome.Rejected, outcomes[0]);
        Assert.IsEmpty(sink.Records);
        Assert.IsNull(mux.Error);
    }

    [TestMethod]
    public void AgentObservationAccumulator_LastReadTimestampUsesOnlyOriginalEvidence()
    {
        var observations = new AgentObservationAccumulator();
        var original = CreateEvent("known");
        var timestamp = DateTimeOffset.Parse("2026-01-15T10:09:10+02:00");
        observations.RecordRead(original with { Metadata = original.Metadata with { OriginalTimestamp = timestamp } });
        var known = observations.SnapshotSourceReads();
        Assert.AreEqual(1L, known.ReadCount);
        Assert.AreEqual(timestamp.ToUniversalTime(), known.LastEventUtc);
        Assert.AreEqual(TimeSpan.Zero, known.LastEventUtc!.Value.Offset);

        observations.RecordRead(CreateEvent("unknown", eventId: 2));
        var unknown = observations.SnapshotSourceReads();
        Assert.AreEqual(2L, unknown.ReadCount);
        Assert.IsNull(unknown.LastEventUtc);
    }

    [TestMethod]
    public void ForwardLogRecord_JsonRoundTrip()
    {
        var metadata = new Dictionary<string, object?> {
            ["collectorId"] = "agent-1",
            ["sourceType"] = "syslog",
            ["sourceName"] = "auth.log"
        };
        var eventData = new Dictionary<string, object?> { ["Message"] = "test message" };
        var output = new ResourceOutputRecord { Metadata = metadata, Event = eventData };
        var original = ResourceOutputRecordForwardMapper.ToForwardLogRecord(output);

        var options = NdjsonSerializerOptions.CreateDefault();
        var json = JsonSerializer.Serialize(original, options);
        var roundTripped = JsonSerializer.Deserialize<ForwardLogRecord>(json, options);

        Assert.IsNotNull(roundTripped);
        Assert.AreEqual(original.AgentId, roundTripped.AgentId);
        Assert.AreEqual(original.SourceType, roundTripped.SourceType);
        Assert.AreEqual(original.SourceName, roundTripped.SourceName);
        Assert.AreEqual(original.DeliveryId, roundTripped.DeliveryId);
    }

    [TestMethod]
    public void ResourceOutputRecord_JsonRoundTrip()
    {
        var record = new ResourceOutputRecord {
            Metadata = new Dictionary<string, object?> { ["sourceType"] = "test" },
            Event = new Dictionary<string, object?> {
                ["EventId"] = 4688,
                ["Message"] = "Process Created"
            }
        };

        var options = NdjsonSerializerOptions.CreateDefault();
        var json = JsonSerializer.Serialize(record, options);
        var roundTripped = JsonSerializer.Deserialize<ResourceOutputRecord>(json, options);

        Assert.IsNotNull(roundTripped);
        Assert.AreEqual("test", roundTripped.Metadata["sourceType"]?.ToString());
    }

    [TestMethod]
    public void ResourcePipeline_ObservableCompletionDisposesCleanly()
    {
        var input = new TestInput([CreateEvent("single")]);
        var sink = new RecordingSink();
        var pipeline = new ResourcePipeline(
            input,
            source => source.Select(o => ResourceOutputRecord.FromSource(o)),
            sink);

        using (var sub = pipeline.Start(TestContext.CancellationToken))
        {
        }

        Assert.HasCount(1, sink.Records);
        Assert.IsTrue(sink.Disposed);
    }

    [TestMethod]
    public void ResourcePipeline_SchemaConflictRetainedAndCountedSeparately()
    {
        using var executor = new DeltaZulu.Agent.Filter.Kql.ResourceKqlProfileExecutor();
        var profile = CreateProfile();
        profile.Input.Schema = "label:string";
        profile.Filter = new ResourceFilter { Query = "Source | where label == 'keep'" };
        var conflict = CreateEvent("conflict") with {
            DeclaredFieldTypes = new Dictionary<string, string> { ["label"] = "long" },
            Fields = new Dictionary<string, object?> { ["label"] = 42L, ["EventId"] = 1, ["ProviderName"] = "TestProvider" }
        };
        var input = new TestInput([conflict, CreateEvent("drop"), CreateEvent("keep")]);
        var sink = new RecordingSink();
        var observations = new AgentObservationAccumulator();
        var enriched = 0;
        var pipeline = new ResourcePipeline(input, source => executor.Execute(source, profile, TestContext.CancellationToken, observations.RecordFiltered), sink, observations,
            record => { enriched++; return record; });
        using var subscription = pipeline.Start(TestContext.CancellationToken);

        Assert.HasCount(2, sink.Records);
        Assert.AreEqual(42L, sink.Records[0].Event["label"]);
        Assert.HasCount(1, sink.Records[0].SchemaConflicts!);
        Assert.AreEqual("keep", sink.Records[1].Event["label"]);
        Assert.AreEqual(1, enriched);
        var counts = observations.SnapshotPipelineCounts(new CollectorObservationMetadata {
            AgentId = "test-agent", HostId = "test-host"
        }).Single();
        Assert.AreEqual(3L, counts.ReadCount);
        Assert.AreEqual(1L, counts.KeptAfterFilterCount);
        Assert.AreEqual(1L, counts.SchemaConflictCount);
        Assert.AreEqual(1L, counts.DiscardedCount);
        Assert.AreEqual(2L, counts.ForwardedCount);
        Assert.AreEqual(1L, counts.ToOutputRecord().Event["schemaConflictCount"]);
    }

    private static ResourceProfile CreateProfile(string id = "test") => new() {
        SchemaVersion = 1,
        Id = id,
        Name = id,
        Version = "1.0.0",
        Resource = new ResourceDescriptor { Platform = "test", Family = "test" },
        Input = new ResourceInputContract { Table = "Source" },
        Output = new ResourceOutputContract { Format = "ndjson" }
    };

    private static SourceEvent CreateEvent(string label, int eventId = 1) => new(
        new ResourceMetadata {
            SourceType = "test",
            SourceName = "test",
            Platform = "test",
            CollectorId = "test-agent",
            Hostname = "test-host"
        },
        new Dictionary<string, object?> {
            ["label"] = label,
            ["EventId"] = eventId,
            ["ProviderName"] = "TestProvider"
        });


    [TestMethod]
    public void ResourcePipeline_SeparatesQueryFailureFromActualFilterDropAndContinues()
    {
        using var executor = new DeltaZulu.Agent.Filter.Kql.ResourceKqlProfileExecutor();
        var profile = CreateProfile();
        profile.Filter = new ResourceFilter { Query = "Source | where label == 'keep' | extend derived = 1" };
        var collision = CreateEvent("keep") with {
            Fields = new Dictionary<string, object?> { ["label"] = "keep", ["EventId"] = 1,
                ["ProviderName"] = "TestProvider", ["derived"] = "original" }
        };
        var input = new TestInput([collision, CreateEvent("drop"), CreateEvent("keep")]);
        var sink = new RecordingSink();
        var observations = new AgentObservationAccumulator();
        var pipeline = new ResourcePipeline(input,
            source => executor.Execute(source, profile, TestContext.CancellationToken, observations.RecordFiltered),
            sink, observations);
        using var subscription = pipeline.Start(TestContext.CancellationToken);
        Assert.HasCount(2, sink.Records);
        Assert.AreEqual("output-collision", sink.Records[0].QueryFailure);
        Assert.AreEqual("original", sink.Records[0].Event["derived"]);
        Assert.IsNull(sink.Records[1].QueryFailure);
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(sink.Records[0])));
        Assert.AreEqual("output-collision", wire.QueryFailure);
        var counts = observations.SnapshotPipelineCounts(new CollectorObservationMetadata {
            AgentId = "test-agent", HostId = "test-host"
        }).Single();
        Assert.AreEqual(3L, counts.ReadCount);
        Assert.AreEqual(1L, counts.DiscardedCount);
        Assert.AreEqual(1L, counts.QueryFailureCount);
        Assert.AreEqual(1L, counts.KeptAfterFilterCount);
        Assert.AreEqual(0L, counts.UnclassifiedCount);
    }

    [TestMethod]
    public void ResourcePipeline_ActualIntegerEvaluationFailureRetainsEvidenceAndContinues()
    {
        using var executor = new DeltaZulu.Agent.Filter.Kql.ResourceKqlProfileExecutor();
        var profile = CreateProfile();
        profile.Input.Schema = "denominator:long";
        profile.Filter = new ResourceFilter { Query = "Source | extend quotient = 42 / denominator" };
        SourceEvent Event(long denominator) => CreateEvent("keep") with {
            Fields = new Dictionary<string, object?> {
                ["label"] = "keep", ["EventId"] = 1, ["ProviderName"] = "TestProvider",
                ["denominator"] = denominator, ["RawEvent"] = "original evidence"
            }
        };
        var first = Event(0);
        var second = Event(2);
        var sink = new RecordingSink();
        var observations = new AgentObservationAccumulator();
        var pipeline = new ResourcePipeline(new TestInput([first, second]),
            source => executor.Execute(source, profile, TestContext.CancellationToken, observations.RecordFiltered),
            sink, observations);
        using var subscription = pipeline.Start(TestContext.CancellationToken);

        Assert.HasCount(2, sink.Records);
        Assert.AreEqual("evaluation-error", sink.Records[0].QueryFailure);
        Assert.AreEqual(first.Metadata.EventUid, sink.Records[0].AcquisitionId);
        Assert.AreEqual("original evidence", sink.Records[0].Event["RawEvent"]);
        Assert.AreEqual(0L, sink.Records[0].Event["denominator"]);
        Assert.IsFalse(sink.Records[0].Event.ContainsKey("quotient"));
        Assert.IsNull(sink.Records[1].QueryFailure);
        Assert.AreEqual(second.Metadata.EventUid, sink.Records[1].AcquisitionId);
        Assert.AreEqual(21L, sink.Records[1].Event["quotient"]);
        var counts = observations.SnapshotPipelineCounts(new CollectorObservationMetadata {
            AgentId = "test-agent", HostId = "test-host"
        }).Single();
        Assert.AreEqual(2L, counts.ReadCount);
        Assert.AreEqual(1L, counts.QueryFailureCount);
        Assert.AreEqual(1L, counts.KeptAfterFilterCount);
        Assert.AreEqual(0L, counts.DiscardedCount);
        Assert.AreEqual(0L, counts.UnclassifiedCount);
    }

    [TestMethod]
    public void ResourcePipeline_AppliesRpcEnrichmentAfterFilterBeforeSink()
    {
        var input = new TestInput([
            new SourceEvent(
                new ResourceMetadata { SourceType = "WindowsEtw", SourceName = "Microsoft-Windows-RPC", RawPreserved = true },
                new Dictionary<string, object?>
                {
                    ["ProviderName"] = "Microsoft-Windows-RPC",
                    ["InterfaceUuid"] = "367abb81-9844-35f1-ad32-98f038001003",
                    ["ProcNum"] = 12,
                    ["NetworkAddress"] = "192.168.10.25"
                })
        ]);
        var sink = new RecordingSink();
        var sawPreOutputRecord = false;
        var pipeline = new ResourcePipeline(
            input,
            source => source.Select(sourceEvent => {
                var output = ResourceOutputRecord.FromSource(sourceEvent, "windows.etw.rpc.p0", "1.1.0");
                Assert.IsNull(output.Enrichment, "Profile/filter output should not be enriched before the post-filter enrichment stage.");
                sawPreOutputRecord = true;
                return output;
            }),
            sink,
            enrichAfterFilter: ResourceOutputEnricher.EnrichAfterFilter);

        using var subscription = pipeline.Start(TestContext.CancellationToken);

        Assert.IsTrue(sawPreOutputRecord);
        Assert.HasCount(1, sink.Records);
        Assert.IsNotNull(sink.Records[0].Enrichment);
        var rpc = (IReadOnlyDictionary<string, object?>)sink.Records[0].Enrichment!["Rpc"]!;
        Assert.AreEqual("RCreateServiceW", rpc["OperationName"]);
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

    private sealed class PassthroughExecutor : IProfileExecutor
    {
        public IObservable<ResourceOutputRecord> Execute(
            IObservable<SourceEvent> source,
            ResourceProfile profile,
            CancellationToken cancellationToken = default) =>
            source.Select(o => ResourceOutputRecord.FromSource(o, profile.Id, profile.Version));

        public void Dispose()
        { }
    }

    private sealed class GatedSink(ManualResetEventSlim entered, ManualResetEventSlim release, bool fail = false) : IOutputWriter
    {
        public string Name => "gated";

        public void OnNext(ResourceOutputRecord value)
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Test did not release the sink.");
            if (fail)
                throw new InvalidOperationException("Intentional sink failure.");
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void Dispose() { }
    }

    private sealed class AcceptingTransport : IDeliveryTransport
    {
        public ValueTask<DeliveryAck> SendAsync(ForwardLogBatch batch, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new DeliveryAck { BatchId = batch.BatchId, Accepted = true });
    }

    private sealed class RecordingSink : IOutputWriter
    {
        public string Name => "recording";
        public List<ResourceOutputRecord> Records { get; } = [];
        public bool Disposed { get; private set; }

        public void OnNext(ResourceOutputRecord value) => Records.Add(value);

        public void OnError(Exception error)
        { }

        public void OnCompleted()
        { }

        public void Dispose() => Disposed = true;
    }

    public TestContext TestContext { get; set; }
}