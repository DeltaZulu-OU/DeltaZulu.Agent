using System.Net;
using System.Net.Sockets;
using System.Reactive.Linq;
using System.Text.Json;
using DeltaZulu.DurableBuffer.Abstractions;
using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Delivery;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Forward;
using DeltaZulu.Pipeline.Core.Observability;
using DeltaZulu.Pipeline.Inputs.Forwarder;
using DeltaZulu.Pipeline.Outputs.Forwarder;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class ForwarderTests
{
    [TestMethod]
    public void BufferedForwarderSink_HealthSnapshot_ReportsBufferAndForwarderCounters()
    {
        using var directory = new TemporaryDirectory();
        var transport = new CapturingTransport();
        var options = new DurableBuffer.Configuration.DurableBufferOptions {
            StoragePath = directory.Path,
            MaxChunkRecords = 1,
            MaxChunkBytes = 4096,
            MaxChunkAge = TimeSpan.FromMinutes(5)
        };

        using var sink = new BufferedForwarderSink(options, transport);
        sink.OnNext(new ResourceOutputRecord {
            Metadata = new Dictionary<string, object?> {
                ["collectorId"] = "agent-01",
                ["sourceType"] = "Syslog",
                ["sourceName"] = "auth.log",
                ["profileId"] = "linux.sshd"
            },
            Event = new Dictionary<string, object?> {
                ["RecordId"] = "42",
                ["Message"] = "accepted publickey"
            }
        });
        sink.OnCompleted();

        var health = sink.GetHealthSnapshot();

        Assert.AreEqual(1, health.Buffer.RecordsAcceptedTotal);
        Assert.IsGreaterThanOrEqualTo(1, health.Buffer.ChunksCompletedTotal);
        Assert.AreEqual(0, health.Buffer.ChunksDeadLetteredTotal);
        Assert.IsNotNull(health.Transport);
        Assert.IsGreaterThanOrEqualTo(1, health.Transport!.SendAttemptsTotal);
        Assert.IsGreaterThanOrEqualTo(1, health.Transport.SendSuccessesTotal);
        Assert.IsNotNull(health.LastForwarderActivityUtc);

        var observation = sink.GetHealthOutputRecord(new CollectorObservationMetadata {
            AgentId = "agent-01",
            HostId = "host-01"
        });

        Assert.AreEqual(ForwarderHealthObservation.RecordKind, observation.Metadata["recordKind"]);
        Assert.AreEqual(1L, observation.Event["recordsAcceptedTotal"]);
        Assert.AreEqual(0L, observation.Event["chunksDeadLetteredTotal"]);
        Assert.IsTrue(observation.Event.ContainsKey("chunksCompletedTotal"));
        Assert.IsTrue(observation.Event.ContainsKey("transportSendAttemptsTotal"));
    }

    [TestMethod]
    public void BufferedForwarderSink_OnNextAfterDispose_IsNoop()
    {
        using var directory = new TemporaryDirectory();
        var transport = new CapturingTransport();
        var options = new DurableBuffer.Configuration.DurableBufferOptions {
            StoragePath = directory.Path,
            MaxChunkRecords = 1,
            MaxChunkBytes = 4096,
            MaxChunkAge = TimeSpan.FromMinutes(5)
        };

        var sink = new BufferedForwarderSink(options, transport);
        sink.Dispose();

        sink.OnNext(CreateTestOutputRecord());
    }

    [TestMethod]
    public void BufferedForwarderSink_CancelledSourceFlushesOpenChunkForReplay()
    {
        using var directory = new TemporaryDirectory();
        using var cancellation = new CancellationTokenSource();
        var options = new DurableBuffer.Configuration.DurableBufferOptions {
            StoragePath = directory.Path,
            MaxChunkRecords = 100,
            MaxChunkBytes = 4096,
            MaxChunkAge = TimeSpan.FromMinutes(5)
        };

        using (var sink = new BufferedForwarderSink(options, new CancelledTransport(), cancellationToken: cancellation.Token))
        {
            sink.OnNext(CreateTestOutputRecord());
            Assert.AreEqual(1L, sink.GetHealthSnapshot().Buffer.RecordsAcceptedTotal);
            Assert.IsGreaterThan(0L, sink.GetHealthSnapshot().Buffer.OpenChunkBytes);
            cancellation.Cancel();
            // The producer cancellation must not cancel the final local persistence operation.
            sink.OnCompleted();
            Assert.AreEqual(0L, sink.GetHealthSnapshot().Buffer.OpenChunkBytes);
        }

        var transport = new CapturingTransport();
        using var recovered = new BufferedForwarderSink(options, transport);
        recovered.OnCompleted();
        Assert.IsNotNull(transport.Batch);
        Assert.HasCount(1, transport.Batch.Records);
        Assert.AreEqual("42", transport.Batch.Records[0].RecordId);
    }

    [TestMethod]
    public async Task BufferedForwarderSink_DisposeWaitsForConcurrentCompletion()
    {
        using var directory = new TemporaryDirectory();
        var transport = new GatedTransport();
        var options = new DurableBuffer.Configuration.DurableBufferOptions {
            StoragePath = directory.Path,
            MaxChunkRecords = 1,
            MaxChunkBytes = 4096,
            MaxChunkAge = TimeSpan.FromMinutes(5)
        };
        using var sink = new BufferedForwarderSink(options, transport);
        var token = TestContext.CancellationToken;
        sink.OnNext(CreateTestOutputRecord());
        await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        var stop = Task.Factory.StartNew(sink.OnCompleted, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? dispose = null;
        try
        {
            Assert.IsTrue(SpinWait.SpinUntil(
                () => sink.GetHealthSnapshot().Buffer.DispatcherWaitReason == DispatchWaitReason.Stopping,
                TimeSpan.FromSeconds(10)));
            dispose = Task.Factory.StartNew(() => {
                disposing.TrySetResult();
                sink.Dispose();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await disposing.Task.WaitAsync(TimeSpan.FromSeconds(10), token);

            // The send remains deliberately blocked while completion is draining.
            // A concurrent disposer must not return or dispose the transport.
            var winner = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromMilliseconds(500), token));
            Assert.AreNotSame(dispose, winner, "Dispose returned while completion still owned the transport.");
            Assert.IsFalse(transport.Disposed);
        }
        finally
        {
            transport.Release.TrySetResult();
            await stop.WaitAsync(TimeSpan.FromSeconds(15), token);
            if (dispose is not null)
                await dispose.WaitAsync(TimeSpan.FromSeconds(15), token);
        }

        Assert.IsTrue(transport.Disposed);
        Assert.IsFalse(transport.DisposedWhileSending);
    }

    [TestMethod]
    public async Task BufferedForwarderSink_StopRejectsBlockedWriteWithoutDisposingActiveTransport()
    {
        using var directory = new TemporaryDirectory();
        var transport = new GatedTransport();
        var options = new DurableBuffer.Configuration.DurableBufferOptions {
            StoragePath = directory.Path,
            MaxDiskBytes = 1,
            MaxChunkRecords = 1,
            MaxChunkBytes = 4096,
            MaxChunkAge = TimeSpan.FromMinutes(5),
            FullPolicy = DurableBuffer.Configuration.BufferFullPolicy.Block
        };
        using var sink = new BufferedForwarderSink(options, transport);
        var token = TestContext.CancellationToken;
        sink.OnNext(CreateTestOutputRecord());
        await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        var outcomes = new List<OutputWriteOutcome>();
        var write = Task.Factory.StartNew(
            () => sink.Write(CreateTestOutputRecord(), (_, outcome) => outcomes.Add(outcome)),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task? stop = null;
        try
        {
            Assert.IsTrue(SpinWait.SpinUntil(
                () => sink.GetHealthSnapshot().Buffer.State == BufferState.Full,
                TimeSpan.FromSeconds(10)));
            Assert.IsFalse(write.IsCompleted);
            stop = Task.Factory.StartNew(sink.OnCompleted, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await write.WaitAsync(TimeSpan.FromSeconds(10), token);
            Assert.HasCount(1, outcomes);
            Assert.AreEqual(OutputWriteOutcome.Rejected, outcomes[0]);
            Assert.AreEqual(1L, sink.GetHealthSnapshot().Buffer.RecordsAcceptedTotal);
            Assert.AreEqual(1L, sink.GetHealthSnapshot().Buffer.RecordsRejectedTotal);
            Assert.IsFalse(transport.Disposed);
        }
        finally
        {
            transport.Release.TrySetResult();
            if (stop is not null)
                await stop.WaitAsync(TimeSpan.FromSeconds(15), token);
            await write.WaitAsync(TimeSpan.FromSeconds(15), token);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BufferedForwarderSink_DrainTimeoutPreservesUnacknowledgedChunkAndWorkerOwnership(bool delaysCancellation)
    {
        using var directory = new TemporaryDirectory();
        var transport = new GatedTransport(delaysCancellation);
        var options = new DurableBuffer.Configuration.DurableBufferOptions {
            StoragePath = directory.Path,
            MaxChunkRecords = 1,
            MaxChunkBytes = 4096,
            MaxChunkAge = TimeSpan.FromMinutes(5)
        };
        using (var sink = new BufferedForwarderSink(options, transport) {
            WorkerDrainTimeout = TimeSpan.FromSeconds(1)
        })
        {
            try
            {
                sink.OnNext(CreateTestOutputRecord());
                await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
                if (delaysCancellation)
                {
                    Assert.ThrowsExactly<TimeoutException>(sink.Dispose);
                    Assert.IsTrue(sink.GetHealthSnapshot().Transport!.IsRunning);
                }
                else
                {
                    sink.OnCompleted();
                    Assert.IsFalse(sink.GetHealthSnapshot().Transport!.IsRunning);
                }

                Assert.IsFalse(transport.Disposed);
                Assert.AreEqual(0L, sink.GetHealthSnapshot().Transport!.RecordsAcknowledgedTotal);
                var outcomes = new List<OutputWriteOutcome>();
                sink.Write(CreateTestOutputRecord(), (_, outcome) => outcomes.Add(outcome));
                Assert.HasCount(1, outcomes);
                Assert.AreEqual(OutputWriteOutcome.Rejected, outcomes[0]);
            }
            finally
            {
                transport.Release.TrySetResult();
            }
        }

        Assert.IsTrue(transport.Disposed);
        Assert.IsFalse(transport.DisposedWhileSending);
        Assert.IsNotNull(transport.Batch);
        var recoveredTransport = new CapturingTransport();
        using var recovered = new BufferedForwarderSink(options, recoveredTransport);
        recovered.OnCompleted();
        Assert.IsNotNull(recoveredTransport.Batch);
        Assert.AreEqual(transport.Batch.BatchId, recoveredTransport.Batch.BatchId);
        Assert.AreEqual(transport.Batch.Records.Single().DeliveryId, recoveredTransport.Batch.Records.Single().DeliveryId);
        Assert.AreEqual(1L, recovered.GetHealthSnapshot().Transport!.RecordsAcknowledgedTotal);
    }

    [TestMethod]
    public void BufferedForwarderSink_PermanentFailure_DeadLettersChunk()
    {
        using var directory = new TemporaryDirectory();
        var transport = new RejectingTransport(accepted: false, reason: "permanent error");
        var options = new DurableBuffer.Configuration.DurableBufferOptions {
            StoragePath = directory.Path,
            MaxChunkRecords = 1,
            MaxChunkBytes = 4096,
            MaxChunkAge = TimeSpan.FromMinutes(5)
        };
        var retry = new ForwarderRetryConfiguration {
            MaxAttempts = 2,
            BaseDelay = TimeSpan.FromMilliseconds(10),
            MaxDelay = TimeSpan.FromMilliseconds(50)
        };

        using var sink = new BufferedForwarderSink(options, transport, retry);
        sink.OnNext(CreateTestOutputRecord());
        SpinWait.SpinUntil(
            () => sink.GetHealthSnapshot().Transport?.ChunksDeadLetteredTotal > 0
                || sink.GetHealthSnapshot().Buffer.ChunksDeadLetteredTotal > 0,
            TimeSpan.FromSeconds(5));
        sink.OnCompleted();

        var health = sink.GetHealthSnapshot();
        var deadLetterDir = Path.Combine(directory.Path, "deadletter");
        var hasDeadLettered = health.Buffer.ChunksDeadLetteredTotal > 0
            || health.Transport?.ChunksDeadLetteredTotal > 0
            || (Directory.Exists(deadLetterDir) && Directory.EnumerateFiles(deadLetterDir).Any());
        Assert.IsTrue(hasDeadLettered, "Expected dead-lettered chunks after retry exhaustion");
    }

    [TestMethod]
    public void BufferedForwarderSink_TransientFailure_SchedulesRetry()
    {
        using var directory = new TemporaryDirectory();
        long callCount = 0;
        var transport = new CallbackTransport(batch => {
            var attempt = Interlocked.Increment(ref callCount);
            if (attempt <= 2)
            {
                return new DeliveryAck { BatchId = batch.BatchId, Accepted = false, Reason = "transient" };
            }

            return new DeliveryAck { BatchId = batch.BatchId, Accepted = true };
        });

        var options = new DurableBuffer.Configuration.DurableBufferOptions {
            StoragePath = directory.Path,
            MaxChunkRecords = 1,
            MaxChunkBytes = 4096,
            MaxChunkAge = TimeSpan.FromMinutes(5)
        };
        var retry = new ForwarderRetryConfiguration {
            MaxAttempts = 5,
            BaseDelay = TimeSpan.FromMilliseconds(50),
            MaxDelay = TimeSpan.FromMilliseconds(200)
        };

        using var sink = new BufferedForwarderSink(options, transport, retry);
        sink.OnNext(CreateTestOutputRecord());
        SpinWait.SpinUntil(() => Interlocked.Read(ref callCount) >= 3, TimeSpan.FromSeconds(5));
        sink.OnCompleted();

        var health = sink.GetHealthSnapshot();
        Assert.IsGreaterThanOrEqualTo(2, Interlocked.Read(ref callCount), $"Expected at least 2 send attempts, got {callCount}");
        Assert.IsGreaterThanOrEqualTo(1, health.Buffer.ChunksCompletedTotal, "Expected at least one acknowledged batch");
        Assert.AreEqual(0, health.Buffer.ChunksDeadLetteredTotal);
    }

    [TestMethod]
    public void ResourceOutputRecordForwardMapper_ToForwardLogRecord_AssignsUniqueDeliveryId()
    {
        var output = new ResourceOutputRecord {
            Metadata = new Dictionary<string, object?> {
                ["collectorId"] = "agent-01",
                ["sourceType"] = "Syslog",
                ["sourceName"] = "auth.log"
            },
            Event = new Dictionary<string, object?> { ["Message"] = "test" }
        };

        var record1 = ResourceOutputRecordForwardMapper.ToForwardLogRecord(output);
        var record2 = ResourceOutputRecordForwardMapper.ToForwardLogRecord(output);

        Assert.IsFalse(string.IsNullOrWhiteSpace(record1.DeliveryId));
        Assert.IsFalse(string.IsNullOrWhiteSpace(record2.DeliveryId));
        Assert.AreNotEqual(record1.DeliveryId, record2.DeliveryId,
            "Each enqueue must get a distinct delivery ID for at-least-once deduplication.");
    }

    [TestMethod]
    public void ResourceOutputRecordForwardMapper_ToForwardLogRecord_PreservesEventFieldsOnEnrichmentCollision()
    {
        var output = new ResourceOutputRecord {
            Metadata = new Dictionary<string, object?> {
                ["collectorId"] = "agent-01",
                ["sourceType"] = "Syslog",
                ["sourceName"] = "auth.log"
            },
            Event = new Dictionary<string, object?> {
                ["Message"] = "raw",
                ["Severity"] = "info"
            },
            Enrichment = new Dictionary<string, object?> {
                ["Message"] = "enriched",
                ["GeoCountry"] = "EE"
            }
        };

        var record = ResourceOutputRecordForwardMapper.ToForwardLogRecord(output);

        var restored = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(record));
        Assert.AreEqual("raw", restored.Fields["Message"]);
        Assert.AreEqual("info", restored.Fields["Severity"]);
        Assert.IsFalse(restored.Fields.ContainsKey("GeoCountry"));
        Assert.AreEqual("enriched", restored.Enrichment!["Message"]);
        Assert.AreEqual("EE", restored.Enrichment["GeoCountry"]);
    }

    [TestMethod]
    [DataRow("2026-01-15T08:09:10")]
    [DataRow("2026-01-15T08:09:10Z")]
    [DataRow("2026-01-15T08:09:10.1234567-05:00")]
    public void ForwarderV0TimestampShapedStrings_RemainLiteral(string text)
    {
        var record = CreateTestForwardLogRecord() with {
            Fields = new Dictionary<string, object?> { ["raw"] = text, ["nested"] = new object?[] { text } }
        };
        var bytes = new ForwarderDeliveryRecordSerializer().Serialize(record);
        var restored = ForwarderDeliveryRecordSerializer.Deserialize(bytes);
        Assert.AreEqual(text, restored.Fields["raw"]);
        Assert.AreEqual(text, Assert.IsInstanceOfType<IReadOnlyList<object?>>(restored.Fields["nested"])[0]);
    }

    [TestMethod]
    public void ForwarderV0DistinguishesTypedInstantFromIdenticalText()
    {
        var instant = new DateTime(2026, 1, 15, 8, 9, 10, DateTimeKind.Utc).AddTicks(1234567);
        var text = instant.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var record = CreateTestForwardLogRecord();
        var serializer = new ForwarderDeliveryRecordSerializer();
        var typed = serializer.Serialize(record with { Fields = new Dictionary<string, object?> { ["value"] = instant } });
        var literal = serializer.Serialize(record with { Fields = new Dictionary<string, object?> { ["value"] = text } });
        Assert.IsFalse(typed.Span.SequenceEqual(literal.Span));
        Assert.AreEqual(instant, Assert.IsInstanceOfType<DateTime>(ForwarderDeliveryRecordSerializer.Deserialize(typed).Fields["value"]));
        Assert.AreEqual(text, Assert.IsInstanceOfType<string>(ForwarderDeliveryRecordSerializer.Deserialize(literal).Fields["value"]));
        Assert.AreEqual(DateTimeKind.Utc, Assert.IsInstanceOfType<DateTime>(ForwarderDeliveryRecordSerializer.Deserialize(typed).Fields["value"]).Kind);
    }

    [TestMethod]
    public void ForwarderV0RejectsUnsupportedHeadersAndVersions()
    {
        var payload = new ForwarderDeliveryRecordSerializer().Serialize(CreateTestForwardLogRecord()).ToArray();
        Assert.IsTrue(payload.AsSpan(0, 5).SequenceEqual(new byte[] { 68, 90, 70, 82, 0 }));
        Assert.ThrowsExactly<InvalidDataException>(() => ForwarderDeliveryRecordSerializer.Deserialize(payload.AsMemory(0, 4)));
        Assert.ThrowsExactly<InvalidDataException>(() => ForwarderDeliveryRecordSerializer.Deserialize("{}"u8.ToArray()));
        payload[4] = 1;
        Assert.ThrowsExactly<InvalidDataException>(() => ForwarderDeliveryRecordSerializer.Deserialize(payload));
        payload[4] = 0;
        payload[0] = 0;
        Assert.ThrowsExactly<InvalidDataException>(() => ForwarderDeliveryRecordSerializer.Deserialize(payload));
    }

    [TestMethod]
    public void SourceShapedOutputPreservesCaseDistinctFieldsThroughV0()
    {
        var source = new SourceEvent(new ResourceMetadata {
            SourceType = "Syslog", SourceName = "auth.log"
        }, new Dictionary<string, object?>(StringComparer.Ordinal) {
            ["a"] = 1, ["A"] = 2L, ["literal"] = "2026-01-15T08:09:10Z"
        });

        var output = ResourceOutputRecord.FromSource(source);
        var record = ResourceOutputRecordForwardMapper.ToForwardLogRecord(output);
        var restored = ForwarderDeliveryRecordSerializer.Deserialize(new ForwarderDeliveryRecordSerializer().Serialize(record));

        Assert.AreEqual(3, restored.Fields.Count);
        Assert.AreEqual(1, Assert.IsInstanceOfType<int>(restored.Fields["a"]));
        Assert.AreEqual(2L, Assert.IsInstanceOfType<long>(restored.Fields["A"]));
        Assert.AreEqual("2026-01-15T08:09:10Z", restored.Fields["literal"]);
    }

    [TestMethod]
    public void ForwarderV0PreservesCaseDistinctFieldsAndExistingUntypedJsonValues()
    {
        using var source = JsonDocument.Parse("{\"a\":1,\"A\":2}");
        var output = CreateTestOutputRecord() with {
            Event = new Dictionary<string, object?> { ["a"] = 1, ["A"] = 2L, ["object"] = source.RootElement }
        };
        var record = ResourceOutputRecordForwardMapper.ToForwardLogRecord(output);
        var restored = ForwarderDeliveryRecordSerializer.Deserialize(new ForwarderDeliveryRecordSerializer().Serialize(record));
        Assert.AreEqual(1, Assert.IsInstanceOfType<int>(restored.Fields["a"]));
        Assert.AreEqual(2L, Assert.IsInstanceOfType<long>(restored.Fields["A"]));
        var nested = Assert.IsInstanceOfType<IReadOnlyDictionary<string, object?>>(restored.Fields["object"]);
        Assert.AreEqual(1L, nested["a"]);
        Assert.AreEqual(2L, nested["A"]);

        using var duplicate = JsonDocument.Parse("{\"a\":1,\"a\":2}");
        Assert.ThrowsExactly<InvalidDataException>(() => new ForwarderDeliveryRecordSerializer().Serialize(record with {
            Fields = new Dictionary<string, object?> { ["object"] = duplicate.RootElement }
        }));
    }

    [TestMethod]
    public void ForwarderDeliveryRecordSerializer_RoundtripsDeliveryId()
    {
        var record = new ForwardLogRecord {
            DeliveryId = "test-delivery-id-abc123",
            AgentId = "agent-01",
            SourceType = "Syslog",
            SourceName = "auth.log",
            RecordId = "42",
            CreatedAt = DateTimeOffset.UtcNow,
            Fields = new Dictionary<string, object?> { ["Message"] = "hello" }
        };
        var serializer = new ForwarderDeliveryRecordSerializer();

        var bytes = serializer.Serialize(record);
        var deserialized = ForwarderDeliveryRecordSerializer.Deserialize(bytes);

        Assert.IsNotNull(deserialized);
        Assert.AreEqual("test-delivery-id-abc123", deserialized.DeliveryId);
    }

    [TestMethod]
    public void ForwarderInput_RawEnvelopeReturnsNonCommittedOutcomeWithoutPublishing()
    {
        var input = new ForwarderInput(new ForwarderInputConfiguration());
        var published = 0;
        var observer = System.Reactive.Observer.Create<SourceEvent>(_ => published++);
        var outcome = input.HandleBatch(ForwardFrameType.RawEnvelope, new byte[] { 1, 2, 3 }, observer);
        Assert.IsFalse(outcome.Committed);
        Assert.AreEqual(0, published);
    }

    [TestMethod]
    public void ForwarderInput_ToSourceEvent_AddsNestedForwarderMetadata()
    {
        var createdAt = DateTimeOffset.Parse("2026-07-02T07:21:49.4311395+00:00");
        var forwardRecord = new ForwardLogRecord {
            DeliveryId = "351ddc6968b94697b9369fe81bc9c14f",
            AgentId = "agent-01",
            SourceType = "Syslog",
            SourceName = "auth.log",
            ProfileId = "linux.sshd",
            RecordId = "05f821f93196441ab90bcd64395a836e",
            CreatedAt = createdAt,
            Fields = new Dictionary<string, object?> { ["Message"] = "hello" }
        };

        var method = typeof(ForwarderInput).GetMethod("ToSourceEvent", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert.IsNotNull(method);
        var sourceEvent = Assert.IsInstanceOfType<SourceEvent>(method.Invoke(null, [forwardRecord]));
        Assert.IsFalse(sourceEvent.Metadata.RawPreserved);
        var metadata = sourceEvent.Metadata.ToDictionary();

        Assert.IsFalse(metadata.ContainsKey("forwarder.deliveryId"));
        Assert.IsFalse(metadata.ContainsKey("forwarder.recordId"));
        Assert.IsFalse(metadata.ContainsKey("forwarder.createdAt"));

        var forwarder = Assert.IsInstanceOfType<Dictionary<string, object?>>(metadata["forwarder"]);
        Assert.AreEqual("351ddc6968b94697b9369fe81bc9c14f", forwarder["deliveryID"]);
        Assert.AreEqual("05f821f93196441ab90bcd64395a836e", forwarder["recordId"]);
        Assert.AreEqual(createdAt, forwarder["createdAt"]);
    }

    [TestMethod]
    public void ForwarderInput_PreservesIndependentProvenanceAndOrdinalFields()
    {
        var input = new ForwardLogRecord {
            DeliveryId = "delivery", AgentId = "agent", SourceType = "test",
            SourceName = "source", RecordId = "record", CreatedAt = DateTimeOffset.UtcNow,
            Fields = new Dictionary<string, object?> { ["a"] = null, ["A"] = 42 },
            DeclaredFieldTypes = new Dictionary<string, string> { ["A"] = "int" },
            SchemaConflicts = [new("A", "int", "string")],
            ConversionLosses = new Dictionary<string, ForwardConversionLoss> {
                ["a"] = new() { DeclaredType = "int", Reason = "Unrepresentable" }
            },
            NullReasons = new Dictionary<string, ForwardNullReason> {
                ["missing"] = ForwardNullReason.RecordSourceMissing
            }
        };
        var method = typeof(ForwarderInput).GetMethod("ToSourceEvent", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert.IsNotNull(method);
        var source = Assert.IsInstanceOfType<SourceEvent>(method.Invoke(null, [input]));
        var output = ResourceOutputRecord.FromSource(source);
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(output)));
        Assert.IsNull(wire.Fields["a"]);
        Assert.AreEqual(42, wire.Fields["A"]);
        Assert.AreEqual("int", wire.DeclaredFieldTypes!["A"]);
        Assert.AreEqual(new ForwardSchemaConflict("A", "int", "string"), wire.SchemaConflicts!.Single());
        Assert.AreEqual("Unrepresentable", wire.ConversionLosses!["a"].Reason);
        Assert.AreEqual(ForwardNullReason.RecordSourceMissing, wire.NullReasons!["missing"]);
        Assert.IsFalse(wire.Fields.ContainsKey("missing"));
    }

    [TestMethod]
    public void ForwarderInput_RelayPreservesKnownProvenanceAndIncrementsKnownHops()
    {
        var input = new ForwardLogRecord {
            DeliveryId = "prior-delivery", AgentId = "previous-sender", SourceType = "test",
            SourceName = "source", RecordId = "record", CreatedAt = DateTimeOffset.UtcNow,
            Fields = new Dictionary<string, object?> { ["value"] = 42, ["alias"] = 42 },
            AcquisitionId = "original-acquisition", QueryResultId = "original-result",
            DerivedFieldSources = new Dictionary<string, string?> { ["alias"] = "value" },
            Enrichment = new Dictionary<string, object?> { ["value"] = 7 },
            CollectionTier = ForwardCollectionTier.Linux, MatrixVersion = 2,
            ParserId = "parser", ParserVersion = 3, RulebaseHash = "hash",
            ParserLocationAgentId = "parser-host", OriginAgentId = "origin",
            HopCount = 2, RawPreserved = true
        };
        var method = typeof(ForwarderInput).GetMethod("ToSourceEvent", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var source = Assert.IsInstanceOfType<SourceEvent>(method.Invoke(null, [input]));
        var output = ResourceOutputRecord.FromSource(source);
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(output, "relay")));
        Assert.AreEqual("relay", wire.AgentId);
        Assert.AreEqual("origin", wire.OriginAgentId);
        Assert.AreEqual(3, wire.HopCount);
        Assert.AreEqual(input.AcquisitionId, wire.AcquisitionId);
        Assert.AreEqual(input.QueryResultId, wire.QueryResultId);
        Assert.AreEqual(input.RawPreserved, wire.RawPreserved);
        Assert.AreEqual(input.CollectionTier, wire.CollectionTier);
        Assert.AreEqual(input.MatrixVersion, wire.MatrixVersion);
        Assert.AreEqual(input.ParserId, wire.ParserId);
        Assert.AreEqual(input.ParserVersion, wire.ParserVersion);
        Assert.AreEqual(input.RulebaseHash, wire.RulebaseHash);
        Assert.AreEqual(input.ParserLocationAgentId, wire.ParserLocationAgentId);
        Assert.AreEqual("value", wire.DerivedFieldSources!["alias"]);
        Assert.AreEqual(42, wire.Fields["value"]);
        Assert.AreEqual(7, wire.Enrichment!["value"]);
        Assert.AreNotEqual(input.DeliveryId, wire.DeliveryId);

        var unknown = Assert.IsInstanceOfType<SourceEvent>(method.Invoke(null, [input with {
            AcquisitionId = null, OriginAgentId = null, HopCount = null, RawPreserved = null
        }]));
        var relayed = ResourceOutputRecordForwardMapper.ToForwardLogRecord(ResourceOutputRecord.FromSource(unknown), "relay");
        Assert.IsNull(relayed.AcquisitionId);
        Assert.IsNull(relayed.OriginAgentId);
        Assert.IsNull(relayed.HopCount);
        Assert.IsNull(relayed.RawPreserved);
    }

    [TestMethod]
    public void ForwarderHealthReporter_EmitHealthSnapshot_WritesToDiagnosticSink()
    {
        using var directory = new TemporaryDirectory();
        var transport = new CapturingTransport();
        var options = new DurableBuffer.Configuration.DurableBufferOptions {
            StoragePath = directory.Path,
            MaxChunkRecords = 10,
            MaxChunkBytes = 4096,
            MaxChunkAge = TimeSpan.FromMinutes(5)
        };

        using var sink = new BufferedForwarderSink(options, transport);
        var capturingSink = new CapturingResourceSink();
        var metadata = new CollectorObservationMetadata { AgentId = "agent-01", HostId = "host-01" };

        using var reporter = new ForwarderHealthReporter(
            sink,
            capturingSink,
            metadata,
            interval: TimeSpan.FromHours(1));

        reporter.EmitHealthSnapshot();

        Assert.HasCount(1, capturingSink.Records);
        var record = capturingSink.Records[0];
        Assert.AreEqual(ForwarderHealthObservation.RecordKind, record.Metadata["recordKind"]);
        Assert.AreEqual("agent-01", record.Metadata["agentId"]);
        Assert.IsTrue(record.Event.ContainsKey("bufferState"));
        Assert.IsTrue(record.Event.ContainsKey("chunksCompletedTotal"));
    }

    [TestMethod]
    public void ForwarderHealthReporter_AfterDispose_EmitIsNoop()
    {
        using var directory = new TemporaryDirectory();
        var transport = new CapturingTransport();
        var options = new DurableBuffer.Configuration.DurableBufferOptions {
            StoragePath = directory.Path,
            MaxChunkRecords = 10,
            MaxChunkBytes = 4096,
            MaxChunkAge = TimeSpan.FromMinutes(5)
        };

        using var sink = new BufferedForwarderSink(options, transport);
        var capturingSink = new CapturingResourceSink();
        var metadata = new CollectorObservationMetadata { AgentId = "agent-01", HostId = "host-01" };

        var reporter = new ForwarderHealthReporter(
            sink,
            capturingSink,
            metadata,
            interval: TimeSpan.FromHours(1));

        reporter.Dispose();
        reporter.EmitHealthSnapshot();

        Assert.HasCount(0, capturingSink.Records);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ForwarderHealthReporter_DisposeJoinsActiveEmission(bool timer)
    {
        using var directory = new TemporaryDirectory();
        using var sink = new BufferedForwarderSink(new DurableBuffer.Configuration.DurableBufferOptions {
            StoragePath = directory.Path,
            MaxChunkRecords = 10,
            MaxChunkBytes = 4096,
            MaxChunkAge = TimeSpan.FromMinutes(5)
        }, new CapturingTransport());
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var disposeStarted = new ManualResetEventSlim(false);
        var diagnostic = new GatedDiagnosticSink(entered, release);
        using var reporter = new ForwarderHealthReporter(sink, diagnostic,
            new CollectorObservationMetadata { AgentId = "agent-01", HostId = "host-01" },
            timer ? TimeSpan.FromMilliseconds(20) : TimeSpan.FromHours(1));
        var emission = timer ? Task.CompletedTask : Task.Run(reporter.EmitHealthSnapshot);
        Task? disposal = null;
        try
        {
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
            disposal = Task.Factory.StartNew(() => {
                disposeStarted.Set();
                reporter.Dispose();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.IsTrue(disposeStarted.Wait(TimeSpan.FromSeconds(5), TestContext.CancellationToken));
            Assert.AreNotSame(disposal, await Task.WhenAny(disposal, Task.Delay(250, TestContext.CancellationToken)),
                "Reporter disposal returned while an emission was active.");
            Assert.AreEqual(0, diagnostic.DisposeCount);
            Assert.AreEqual(0, diagnostic.CompletionCount);
        }
        finally
        {
            release.Set();
            await emission.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
            if (disposal is not null)
                await disposal.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        }
        Assert.AreEqual(1, diagnostic.DisposeCount);
        Assert.AreEqual(1, diagnostic.CompletionCount);
        Assert.IsFalse(diagnostic.TerminatedWhileWriting);
        var writes = diagnostic.WriteCount;
        reporter.EmitHealthSnapshot();
        Assert.AreEqual(writes, diagnostic.WriteCount);
    }

    private sealed class GatedDiagnosticSink(ManualResetEventSlim entered, ManualResetEventSlim release) : IOutputWriter
    {
        private int _active, _writes, _completed, _disposed, _premature;
        public string Name => "gated-diagnostic";
        public int DisposeCount => Volatile.Read(ref _disposed);
        public int CompletionCount => Volatile.Read(ref _completed);
        public int WriteCount => Volatile.Read(ref _writes);
        public bool TerminatedWhileWriting => Volatile.Read(ref _premature) != 0;
        public void OnNext(ResourceOutputRecord value)
        {
            Interlocked.Increment(ref _active);
            try
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("Test diagnostic gate was not released.");
                Interlocked.Increment(ref _writes);
            }
            finally { Interlocked.Decrement(ref _active); }
        }
        public void OnError(Exception error) { }
        public void OnCompleted()
        {
            if (Volatile.Read(ref _active) != 0) Interlocked.Exchange(ref _premature, 1);
            Interlocked.Increment(ref _completed);
        }
        public void Dispose()
        {
            if (Volatile.Read(ref _active) != 0) Interlocked.Exchange(ref _premature, 1);
            Interlocked.Increment(ref _disposed);
        }
    }

    [TestMethod]
    public void ResourceOutputRecordForwardMapper_ToForwardLogRecord_FallsBackToHostnameWhenCollectorIdMissing()
    {
        var output = new ResourceOutputRecord {
            Metadata = new Dictionary<string, object?> {
                ["hostname"] = "webhost-01",
                ["sourceType"] = "LinuxAuditd",
                ["sourceName"] = "auditd"
            },
            Event = new Dictionary<string, object?> {
                ["ID"] = "1710000000.123:42"
            }
        };

        var delivery = ResourceOutputRecordForwardMapper.ToForwardLogRecord(output);

        Assert.AreEqual("webhost-01", delivery.AgentId);
        Assert.AreEqual("LinuxAuditd", delivery.SourceType);
        Assert.AreEqual("auditd", delivery.SourceName);
        Assert.AreEqual("1710000000.123:42", delivery.RecordId);
    }

    [TestMethod]
    public void ResourceOutputRecordForwardMapper_ToForwardLogRecord_FallsBackToMachineNameForMissingCollectorId()
    {
        var output = new ResourceOutputRecord {
            Metadata = new Dictionary<string, object?> {
                ["sourceType"] = "Syslog",
                ["sourceName"] = "auth.log"
            },
            Event = new Dictionary<string, object?> {
                ["Message"] = "test"
            }
        };

        var delivery = ResourceOutputRecordForwardMapper.ToForwardLogRecord(output);

        Assert.AreEqual(Environment.MachineName, delivery.AgentId);
        Assert.AreEqual("Syslog", delivery.SourceType);
        Assert.AreEqual("auth.log", delivery.SourceName);
        Assert.IsNull(delivery.ProfileId);
        Assert.IsFalse(string.IsNullOrWhiteSpace(delivery.RecordId));
    }

    [TestMethod]
    public void ResourceOutputRecordForwardMapper_ToForwardLogRecord_PreservesAgentSourceProfileAndRecordIdentity()
    {
        var output = new ResourceOutputRecord {
            Metadata = new Dictionary<string, object?> {
                ["collectorId"] = "agent-01",
                ["sourceType"] = "Syslog",
                ["sourceName"] = "auth.log",
                ["profileId"] = "linux.sshd"
            },
            Event = new Dictionary<string, object?> {
                ["RecordId"] = 42,
                ["Message"] = "accepted publickey"
            }
        };

        var delivery = ResourceOutputRecordForwardMapper.ToForwardLogRecord(output);

        Assert.AreEqual("agent-01", delivery.AgentId);
        Assert.AreEqual("Syslog", delivery.SourceType);
        Assert.AreEqual("auth.log", delivery.SourceName);
        Assert.AreEqual("linux.sshd", delivery.ProfileId);
        Assert.AreEqual("42", delivery.RecordId);
        Assert.AreEqual("accepted publickey", delivery.Fields["Message"]);
    }

    [TestMethod]
    public void ForwarderDeliveryRecordSerializer_RoundtripsV0()
    {
        var original = CreateTestForwardLogRecord();
        var serializer = new ForwarderDeliveryRecordSerializer();

        var bytes = serializer.Serialize(original);
        var deserialized = ForwarderDeliveryRecordSerializer.Deserialize(bytes);

        Assert.IsNotNull(deserialized);
        Assert.AreEqual(original.AgentId, deserialized.AgentId);
        Assert.AreEqual(original.SourceType, deserialized.SourceType);
        Assert.AreEqual(original.SourceName, deserialized.SourceName);
        Assert.AreEqual(original.RecordId, deserialized.RecordId);
        Assert.AreEqual(original.ProfileId, deserialized.ProfileId);
    }

    [TestMethod]
    public void YamlForwarderOutputConfigurationLoader_LoadFile_LoadsBufferAndForwarderSettings()
    {
        using var directory = new TemporaryDirectory();
        var configPath = Path.Combine(directory.Path, "forwarder.yaml");
        File.WriteAllText(configPath, """
            id: test-forwarder
            buffer:
              path: /tmp/dz-buffer
              maxChunkRecords: 25
              maxChunkAgeSeconds: 3.5
            forwarder:
              useTls: true
              tls:
                certificateValidation: Thumbprint
                allowedServerCertificateThumbprints:
                  - 00112233445566778899AABBCCDDEEFF00112233
                certificateExpiryWarningDays: 14
                clientCertificateEnabled: false
                clientCertificatePath: /tmp/missing-dev-client-cert.pfx
              endpoints:
                - host: forwarder-a.example
                  port: 6514
                - host: forwarder-b.example
                  port: 6515
            """);

        var configuration = new YamlForwarderOutputConfigurationLoader().LoadFile(configPath);

        Assert.AreEqual("test-forwarder", configuration.Id);
        Assert.AreEqual("/tmp/dz-buffer", configuration.Buffer.Path);
        Assert.AreEqual(25, configuration.Buffer.MaxChunkRecords);
        Assert.AreEqual(3.5, configuration.Buffer.MaxChunkAgeSeconds);
        Assert.IsTrue(configuration.Transport.UseTls);
        Assert.AreEqual(CertificateValidationMode.Thumbprint, configuration.Transport.Tls.CertificateValidation);
        Assert.HasCount(1, configuration.Transport.Tls.AllowedServerCertificateThumbprints);
        Assert.AreEqual(14, configuration.Transport.Tls.CertificateExpiryWarningDays);
        Assert.IsFalse(configuration.Transport.Tls.ClientCertificateEnabled);
        Assert.AreEqual("/tmp/missing-dev-client-cert.pfx", configuration.Transport.Tls.ClientCertificatePath);
        Assert.HasCount(2, configuration.Transport.Endpoints);
        Assert.AreEqual("forwarder-b.example", configuration.Transport.Endpoints[1].Host);
        Assert.AreEqual(6515, configuration.Transport.Endpoints[1].Port);
    }

    [TestMethod]
    public void ForwarderInput_Constructor_RejectsTlsInputWithoutCertificate() =>
        Assert.ThrowsExactly<InvalidDataException>(() => new ForwarderInput(new ForwarderInputConfiguration {
            Address = "127.0.0.1",
            Port = 6514,
            UseTls = true
        }));

    [TestMethod]
    public void ForwarderInput_Open_WhenBindFails_ReportsEndpointContext()
    {
        var occupiedListener = new TcpListener(IPAddress.Loopback, 0);
        occupiedListener.Start();
        try
        {
            var port = ((IPEndPoint)occupiedListener.LocalEndpoint).Port;
            var input = new ForwarderInput(new ForwarderInputConfiguration {
                Address = IPAddress.Loopback.ToString(),
                Port = port
            });

            var exception = Assert.ThrowsExactly<InvalidOperationException>(() => input.Open(TestContext.CancellationToken).Subscribe(_ => { }));

            Assert.Contains($"{IPAddress.Loopback}:{port}", exception.Message);
            Assert.IsInstanceOfType<SocketException>(exception.InnerException);
        }
        finally
        {
            occupiedListener.Stop();
        }
    }

    [TestMethod]
    public void YamlForwarderOutputConfigurationLoader_LoadFile_RejectsInvalidEndpoint()
    {
        using var directory = new TemporaryDirectory();
        var configPath = Path.Combine(directory.Path, "forwarder.yaml");
        File.WriteAllText(configPath, """
            buffer:
              path: /tmp/dz-buffer
            forwarder:
              endpoints:
                - host: ""
                  port: 6514
            """);

        Assert.ThrowsExactly<InvalidDataException>(() => new YamlForwarderOutputConfigurationLoader().LoadFile(configPath));
    }

    [TestMethod]
    public void YamlForwarderOutputConfigurationLoader_LoadFile_RejectsThumbprintValidationWithoutThumbprints()
    {
        using var directory = new TemporaryDirectory();
        var configPath = Path.Combine(directory.Path, "forwarder.yaml");
        File.WriteAllText(configPath, """
            forwarder:
              useTls: true
              tls:
                certificateValidation: Thumbprint
              endpoints:
                - host: forwarder.example
                  port: 6514
            """);

        Assert.ThrowsExactly<InvalidDataException>(() => new YamlForwarderOutputConfigurationLoader().LoadFile(configPath));
    }

    [TestMethod]
    public void ForwarderOptions_GetConfiguredEndpoints_UsesFailoverListWhenProvided()
    {
        var options = new ForwarderOptions {
            Host = "primary.example",
            Port = 6514,
            Endpoints = [
                new ForwarderEndpoint { Host = "forwarder-a.example", Port = 6514 },
                new ForwarderEndpoint { Host = "forwarder-b.example", Port = 6515 }
            ]
        };

        var endpoints = options.GetConfiguredEndpoints();

        Assert.HasCount(2, endpoints);
        Assert.AreEqual("forwarder-a.example", endpoints[0].Host);
        Assert.AreEqual(6515, endpoints[1].Port);
    }

    [TestMethod]
    public void ForwarderTransportConfiguration_ToForwarderOptions_MapsTlsAndEndpointSettings()
    {
        var configuration = new ForwarderTransportConfiguration {
            UseTls = true,
            Endpoints = [
                new ForwarderEndpoint { Host = "forwarder-a.example", Port = 6514 },
                new ForwarderEndpoint { Host = "forwarder-b.example", Port = 6515 }
            ],
            Tls = new ForwarderTlsConfiguration {
                CertificateValidation = CertificateValidationMode.Thumbprint,
                AllowedServerCertificateThumbprints = ["AA11"],
                CertificateExpiryWarningDays = 14
            }
        };

        var options = configuration.ToForwarderOptions();

        Assert.AreEqual("forwarder-a.example", options.Host);
        Assert.AreEqual(6514, options.Port);
        Assert.IsTrue(options.UseTls);
        Assert.AreEqual(CertificateValidationMode.Thumbprint, options.CertificateValidation);
        Assert.HasCount(1, options.AllowedServerCertificateThumbprints);
        Assert.AreEqual("AA11", options.AllowedServerCertificateThumbprints[0]);
        Assert.AreEqual(14, options.CertificateExpiryWarningDays);
        Assert.HasCount(2, options.GetConfiguredEndpoints());
    }

    [TestMethod]
    public void ForwarderTransportConfiguration_ToForwarderOptions_AppliesTunnelOverrides()
    {
        var configuration = new ForwarderTransportConfiguration {
            UseTls = true,
            Endpoints = [new ForwarderEndpoint { Host = "upstream.example", Port = 6514 }]
        };
        IReadOnlyList<ForwarderEndpoint> tunnelEndpoints = [new ForwarderEndpoint { Host = "127.0.0.1", Port = 2515 }];

        var options = configuration.ToForwarderOptions(endpoints: tunnelEndpoints, useTls: false);

        Assert.AreEqual("127.0.0.1", options.Host);
        Assert.AreEqual(2515, options.Port);
        Assert.AreSame(tunnelEndpoints, options.Endpoints);
        Assert.IsFalse(options.UseTls);
    }

    [TestMethod]
    public void ForwarderTransport_Constructor_RejectsInvalidFailoverEndpoint() => Assert.ThrowsExactly<ArgumentException>(() => new ForwarderTransport(new ForwarderOptions {
        Host = "primary.example",
        Port = 6514,
        Endpoints = [new ForwarderEndpoint { Host = " ", Port = 6514 }]
    }));

    [TestMethod]
    public async Task ForwarderTransport_SendAsync_SendsBatchAndReturnsAcceptedAck()
    {
        using var timeout = CreateForwarderTestTimeout();
        await using var server = await FakeForwarderServer.StartAsync(acceptSyslog: true, timeout.Token);
        await using var transport = new ForwarderTransport(new ForwarderOptions {
            Host = "127.0.0.1",
            Port = server.Port
        });

        var batchId = Guid.NewGuid();
        var batch = new ForwardLogBatch {
            BatchId = batchId,
            Records = [CreateTestForwardLogRecord()]
        };

        var ack = await transport.SendAsync(batch, timeout.Token).AsTask().WaitAsync(timeout.Token);

        Assert.IsTrue(ack.Accepted);
        Assert.AreEqual(batchId, ack.BatchId);

        var receivedBatch = await server.GetSyslogBatchAsync(timeout.Token);
        Assert.IsNotNull(receivedBatch);
        Assert.AreEqual(batchId, receivedBatch.BatchId);
        Assert.AreEqual(batchId, server.ReceivedEnvelopeBatchId);
        Assert.HasCount(1, receivedBatch.Records);
        Assert.AreEqual("42", receivedBatch.Records[0].RecordId);
    }

    [TestMethod]
    public async Task ForwarderTransport_SendAsync_ReturnsRejectedAckWhenForwarderServerRejectsBatch()
    {
        using var timeout = CreateForwarderTestTimeout();
        await using var server = await FakeForwarderServer.StartAsync(acceptSyslog: false, timeout.Token);
        await using var transport = new ForwarderTransport(new ForwarderOptions {
            Host = "127.0.0.1",
            Port = server.Port
        });

        var batchId = Guid.NewGuid();
        var ack = await transport.SendAsync(new ForwardLogBatch {
            BatchId = batchId,
            Records = [CreateTestForwardLogRecord()]
        }, timeout.Token).AsTask().WaitAsync(timeout.Token);

        Assert.IsFalse(ack.Accepted);
        Assert.AreEqual(batchId, ack.BatchId);
        Assert.Contains("Forwarder send failed", ack.Reason!);
    }

    [TestMethod]
    public async Task ForwarderTransport_Dispose_IsIdempotentAcrossSyncAndAsyncCalls()
    {
        var transport = new ForwarderTransport(new ForwarderOptions {
            Host = "127.0.0.1",
            Port = 6514
        });

        transport.Dispose();
        transport.Dispose();
        await transport.DisposeAsync();
    }

    [TestMethod]
    public void ForwarderHealthObservation_ToOutputRecord_ContainsAllExpectedFields()
    {
        var now = DateTimeOffset.UtcNow;
        var observation = new ForwarderHealthObservation {
            Metadata = new CollectorObservationMetadata { AgentId = "agent-01", HostId = "host-01" },
            Health = new ForwarderHealthSnapshot {
                Buffer = new BufferSnapshot {
                    State = BufferState.Healthy,
                    DiskBytesUsed = 1024,
                    DiskBytesLimit = 1024 * 1024,
                    MemoryBytesUsed = 512,
                    OpenChunkBytes = 256,
                    SealedChunkCount = 2,
                    AvailableChunks = 2,
                    InFlightChunks = 0,
                    MaxInFlightChunks = 4,
                    DispatchQueueDepth = 0,
                    DispatchQueueCapacity = 16,
                    DispatcherWaitReason = DispatchWaitReason.NoAvailableChunks,
                    OldestChunkAge = TimeSpan.FromSeconds(5),
                    OldestAvailableChunkAge = TimeSpan.FromSeconds(5),
                    OldestDispatchedChunkAge = null,
                    RecordsAcceptedTotal = 100,
                    RecordsRejectedTotal = 0,
                    RecordsDroppedTotal = 0,
                    ChunksCompletedTotal = 9,
                    ChunksReleasedTotal = 2,
                    ChunksDeadLetteredTotal = 0,
                    DeadLetterBytesLimit = 10_000,
                    DeadLetterBytesUsed = 0,
                    ChunksDeadLetterEvictedTotal = 0,
                    QuarantineBytesLimit = 10_000,
                    QuarantineBytesUsed = 0,
                    ChunksQuarantineEvictedTotal = 0,
                },
                Transport = new ForwarderTransportSnapshot {
                    SendAttemptsTotal = 12,
                    SendSuccessesTotal = 9,
                    RecordAttemptsTotal = 24,
                    RecordsAcknowledgedTotal = 18,
                    TransientFailuresTotal = 3,
                    PermanentFailuresTotal = 0,
                    ChunksDeadLetteredTotal = 0,
                    ChunksDiscardedTotal = 0,
                    IsRunning = true
                },
                LastForwarderActivityUtc = now
            }
        };

        var record = observation.ToOutputRecord();

        Assert.AreEqual(ForwarderHealthObservation.RecordKind, record.Metadata["recordKind"]);
        Assert.AreEqual("Healthy", record.Event["bufferState"]);
        Assert.AreEqual(2, record.Event["availableChunks"]);
        Assert.AreEqual(0, record.Event["inFlightChunks"]);
        Assert.AreEqual(4, record.Event["maxInFlightChunks"]);
        Assert.AreEqual(0, record.Event["dispatchQueueDepth"]);
        Assert.AreEqual(16, record.Event["dispatchQueueCapacity"]);
        Assert.AreEqual("idle", record.Event["dispatcherWaitReason"]);
        Assert.AreEqual(5000d, record.Event["oldestAvailableChunkAgeMs"]);
        Assert.IsNull(record.Event["oldestDispatchedChunkAgeMs"]);
        Assert.AreEqual(100L, record.Event["recordsAcceptedTotal"]);
        Assert.AreEqual(9L, record.Event["chunksCompletedTotal"]);
        Assert.AreEqual(2L, record.Event["chunksReleasedTotal"]);
        Assert.AreEqual(0L, record.Event["chunksDeadLetteredTotal"]);
        Assert.AreEqual(12L, record.Event["transportSendAttemptsTotal"]);
        Assert.AreEqual(9L, record.Event["transportSendSuccessesTotal"]);
        Assert.AreEqual(24L, record.Event["transportRecordAttemptsTotal"]);
        Assert.AreEqual(18L, record.Event["transportRecordsAcknowledgedTotal"]);
        Assert.AreEqual(3L, record.Event["transportTransientFailuresTotal"]);
        Assert.IsTrue((bool?)record.Event["transportIsRunning"]);
        Assert.AreEqual(now, record.Event["lastForwarderActivityUtc"]);
    }

    private static ForwardLogRecord CreateTestForwardLogRecord() => new() {
        DeliveryId = Guid.NewGuid().ToString("N"),
        AgentId = "agent-01",
        SourceType = "Syslog",
        SourceName = "auth.log",
        ProfileId = "linux.sshd",
        RecordId = "42",
        CreatedAt = DateTimeOffset.UtcNow,
        Fields = new Dictionary<string, object?> {
            ["RecordId"] = "42",
            ["Message"] = "accepted publickey"
        }
    };

    private static ResourceOutputRecord CreateTestOutputRecord() => new() {
        Metadata = new Dictionary<string, object?> {
            ["collectorId"] = "agent-01",
            ["sourceType"] = "Syslog",
            ["sourceName"] = "auth.log",
            ["profileId"] = "linux.sshd"
        },
        Event = new Dictionary<string, object?> {
            ["RecordId"] = "42",
            ["Message"] = "accepted publickey"
        }
    };

    private sealed class CallbackTransport : IDeliveryTransport
    {
        private readonly Func<ForwardLogBatch, DeliveryAck> _handler;

        public CallbackTransport(Func<ForwardLogBatch, DeliveryAck> handler)
        {
            _handler = handler;
        }

        public ValueTask<DeliveryAck> SendAsync(ForwardLogBatch batch, CancellationToken cancellationToken = default) => ValueTask.FromResult(_handler(batch));
    }

    private sealed class CancelledTransport : IDeliveryTransport
    {
        public ValueTask<DeliveryAck> SendAsync(ForwardLogBatch batch, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new DeliveryAck { BatchId = batch.BatchId, Accepted = false });
        }
    }

    private sealed class GatedTransport(bool delaysCancellation = false) : IDeliveryTransport, IDisposable
    {
        private int _sending;
        private int _disposed;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed => Volatile.Read(ref _disposed) != 0;
        public bool DisposedWhileSending { get; private set; }
        public ForwardLogBatch? Batch { get; private set; }

        public async ValueTask<DeliveryAck> SendAsync(ForwardLogBatch batch, CancellationToken cancellationToken = default)
        {
            Batch = batch;
            Volatile.Write(ref _sending, 1);
            Entered.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(delaysCancellation ? CancellationToken.None : cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return new DeliveryAck { BatchId = batch.BatchId, Accepted = true };
            }
            finally
            {
                Volatile.Write(ref _sending, 0);
            }
        }

        public void Dispose()
        {
            DisposedWhileSending = Volatile.Read(ref _sending) != 0;
            Volatile.Write(ref _disposed, 1);
        }
    }

    private sealed class CapturingTransport : IDeliveryTransport
    {
        public ForwardLogBatch? Batch { get; private set; }

        public ValueTask<DeliveryAck> SendAsync(ForwardLogBatch batch, CancellationToken cancellationToken = default)
        {
            Batch = batch;
            return ValueTask.FromResult(new DeliveryAck {
                BatchId = batch.BatchId,
                Accepted = true
            });
        }
    }

    private sealed class RejectingTransport : IDeliveryTransport
    {
        private readonly bool _accepted;
        private readonly string? _reason;

        public RejectingTransport(bool accepted, string? reason = null)
        {
            _accepted = accepted;
            _reason = reason;
        }

        public ValueTask<DeliveryAck> SendAsync(ForwardLogBatch batch, CancellationToken cancellationToken = default) => ValueTask.FromResult(new DeliveryAck {
            BatchId = batch.BatchId,
            Accepted = _accepted,
            Reason = _reason
        });
    }

    private CancellationTokenSource CreateForwarderTestTimeout()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        return timeout;
    }

    private sealed class FakeForwarderServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly bool _acceptSyslog;
        private readonly Task _serverTask;
        private readonly TaskCompletionSource<ForwardLogBatch?> _batchSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _cts = new();
        private TcpClient? _client;

        private FakeForwarderServer(TcpListener listener, bool acceptSyslog)
        {
            _listener = listener;
            _acceptSyslog = acceptSyslog;
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _serverTask = Task.Run(RunAsync);
        }

        public int Port { get; }
        public Guid ReceivedEnvelopeBatchId { get; private set; }

        public static Task<FakeForwarderServer> StartAsync(bool acceptSyslog, CancellationToken cancellationToken)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new FakeForwarderServer(listener, acceptSyslog));
        }

        public async Task<ForwardLogBatch?> GetSyslogBatchAsync(CancellationToken cancellationToken)
        {
            await using var registration = cancellationToken.UnsafeRegister(static state =>
                ((TaskCompletionSource<ForwardLogBatch?>)state!).TrySetCanceled(), _batchSource);
            return await _batchSource.Task.ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            _client?.Close();
            _batchSource.TrySetCanceled(_cts.Token);
            try
            {
                await _serverTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
            }
            _client?.Dispose();
            _cts.Dispose();
        }

        private async Task RunAsync()
        {
            try
            {
                _client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                await using var connection = ForwardConnection.FromAcceptedClient(_client);
                var options = new ForwardSessionOptions {
                    BatchHandler = (frameType, batchId, payload, ct) =>
                    {
                        if (frameType != ForwardFrameType.TypedBatch)
                        {
                            return Task.FromResult(new ForwardAckOutcome(2, $"Unsupported batch frame type {frameType}"));
                        }

                        ReceivedEnvelopeBatchId = batchId;
                        _batchSource.TrySetResult(ForwardLogBatchCodec.Decode(payload));
                        return Task.FromResult(_acceptSyslog
                            ? new ForwardAckOutcome(0, null)
                            : new ForwardAckOutcome(1, "rejected"));
                    }
                };

                await using var session = await ForwardSession.AcceptAsync(
                    connection,
                    offer => new ForwardHandshakeAck(
                        Accepted: true,
                        ProtocolVersion: offer.ProtocolVersion,
                        SessionId: Guid.NewGuid(),
                        GrantedWindowSize: offer.RequestedWindowSize,
                        DedupWindowSize: offer.DedupWindowSize,
                        CompressionSelected: offer.CompressionOffered,
                        UnknownSchemaFingerprints: [],
                        RejectReason: string.Empty),
                    options,
                    _cts.Token).ConfigureAwait(false);

                await session.ReceiveLoopCompletion!.WaitAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested)
            {
            }
            finally
            {
                _batchSource.TrySetCanceled(_cts.Token);
            }
        }
    }

    private sealed class CapturingResourceSink : IOutputWriter
    {
        public string Name => "capturing";
        public List<ResourceOutputRecord> Records { get; } = [];

        public void OnNext(ResourceOutputRecord value) => Records.Add(value);

        public void OnError(Exception error)
        { }

        public void OnCompleted()
        { }

        public void Dispose()
        { }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "deltazulu-forwarder-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }

    public TestContext TestContext { get; set; }
}
