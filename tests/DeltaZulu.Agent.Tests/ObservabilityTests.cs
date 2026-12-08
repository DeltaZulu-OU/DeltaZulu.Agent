using System.Reactive.Linq;
using DeltaZulu.Pipeline.Core;
using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Observability;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class ObservabilityTests
{
    [TestMethod]
    public void LogTelemetryKey_UsesSourceChannelProviderAndEventId()
    {
        var source = CreateWindowsEvent(4688, "Microsoft-Windows-Security-Auditing");

        var key = LogTelemetryKey.FromSourceEvent(source);

        Assert.AreEqual("WindowsEventLog", key.SourceType);
        Assert.AreEqual("Security", key.Channel);
        Assert.AreEqual("Microsoft-Windows-Security-Auditing", key.Provider);
        Assert.AreEqual(4688, key.EventId);
    }

    [TestMethod]
    public void PipelineCountsObservation_EmitsPlannedRecordKindAndFields()
    {
        var observation = new PipelineCountsObservation {
            LogKey = new LogTelemetryKey("WindowsEventLog", "Security", "Microsoft-Windows-Security-Auditing", 4688),
            Metadata = new CollectorObservationMetadata {
                AgentId = "endpoint-123",
                HostId = "host-abc",
                ProfileId = "windows-security-default",
                ObservedAt = DateTimeOffset.Parse("2026-06-25T12:00:00Z"),
                WindowStart = DateTimeOffset.Parse("2026-06-25T11:55:00Z"),
                WindowEnd = DateTimeOffset.Parse("2026-06-25T12:00:00Z")
            },
            ReadCount = 1200,
            KeptAfterFilterCount = 1100,
            DiscardedCount = 100,
            ForwardAttemptedCount = 1100,
            ForwardedCount = 1099,
            ForwardFailedCount = 1,
            ForwardRejectedCount = 1
        };

        var record = observation.ToOutputRecord();

        Assert.AreEqual(PipelineCountsObservation.RecordKind, record.Metadata["recordKind"]);
        Assert.AreEqual("endpoint-123", record.Metadata["agentId"]);
        Assert.AreEqual("host-abc", record.Metadata["hostId"]);
        Assert.AreEqual("windows-security-default", record.Metadata["profileId"]);
        Assert.AreEqual("WindowsEventLog", record.Event["sourceType"]);
        Assert.AreEqual("Security", record.Event["channel"]);
        Assert.AreEqual("Microsoft-Windows-Security-Auditing", record.Event["provider"]);
        Assert.AreEqual(4688, record.Event["eventId"]);
        Assert.AreEqual(1200L, record.Event["readCount"]);
        Assert.AreEqual(1100L, record.Event["keptAfterFilterCount"]);
        Assert.AreEqual(100L, record.Event["discardedCount"]);
        Assert.AreEqual(1099L, record.Event["forwardedCount"]);
        Assert.AreEqual(1L, record.Event["forwardFailedCount"]);
        Assert.AreEqual(1100L, record.Event["forwardAttemptedCount"]);
        Assert.AreEqual(1L, record.Event["forwardRejectedCount"]);
        Assert.AreEqual(0L, record.Event["forwardUnresolvedCount"]);
        Assert.AreEqual(0L, record.Event["pendingForwardCount"]);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ResourcePipeline_RecordsExplicitExclusionsAndUnclassifiedOutcomes(bool reportExclusion)
    {
        var observations = new AgentObservationAccumulator();
        var input = new TestInput([
            CreateWindowsEvent(4688, "Microsoft-Windows-Security-Auditing"),
            CreateWindowsEvent(4688, "Microsoft-Windows-Security-Auditing")
        ]);
        using var sink = new TestSink();
        var pipeline = new ResourcePipeline(
            input,
            source => source.Where((sourceEvent, index) => {
                if (index != 0 && reportExclusion)
                    observations.RecordFiltered(sourceEvent);
                return index == 0;
            }).Select(sourceEvent => ResourceOutputRecord.FromSource(sourceEvent)),
            sink,
            observations);

        using var subscription = pipeline.Start(TestContext.CancellationToken);

        var count = observations.SnapshotPipelineCounts(new CollectorObservationMetadata {
            AgentId = "agent",
            HostId = "host",
            ProfileId = "profile"
        }).Single();

        Assert.AreEqual(2, count.ReadCount);
        Assert.AreEqual(1, count.KeptAfterFilterCount);
        Assert.AreEqual(reportExclusion ? 1L : 0L, count.DiscardedCount);
        Assert.AreEqual(reportExclusion ? 0L : 1L, count.UnclassifiedCount);
        Assert.AreEqual(1, count.ForwardedCount);
        Assert.AreEqual(0, count.ForwardFailedCount);
    }

    [TestMethod]
    public void AgentObservationAccumulator_DoesNotInventProfileFilterOrWindowScope()
    {
        var observations = new AgentObservationAccumulator();
        observations.RecordRead(CreateWindowsEvent(4688, "provider"));
        var result = observations.SnapshotPipelineCounts(new CollectorObservationMetadata {
            AgentId = "agent", HostId = "host", ProfileId = "unmeasured-profile",
            FilterId = "unmeasured-filter", WindowStart = DateTimeOffset.UnixEpoch,
            WindowEnd = DateTimeOffset.UnixEpoch.AddMinutes(1)
        }).Single();
        Assert.AreEqual(1L, result.ReadCount);
        Assert.IsNull(result.Metadata.ProfileId);
        Assert.IsNull(result.Metadata.FilterId);
        Assert.IsNull(result.Metadata.WindowStart);
        Assert.IsNull(result.Metadata.WindowEnd);
    }

    [TestMethod]
    public void AgentObservationAccumulator_AggregatesOverflowKeys()
    {
        var observations = new AgentObservationAccumulator();

        for (var i = 0; i <= 10_000; i++)
        {
            observations.RecordRead(CreateWindowsEvent(i, $"provider-{i}"));
        }

        var counts = observations.SnapshotPipelineCounts(new CollectorObservationMetadata {
            AgentId = "agent",
            HostId = "host",
            ProfileId = "profile"
        });

        var overflow = counts.Single(count => count.LogKey.SourceType == "__overflow__");
        Assert.HasCount(10_000, counts);
        Assert.AreEqual(2, overflow.ReadCount);
    }

    [TestMethod]
    public void LocalCoverageStateObservation_EmitsOnlyLocalEvidenceFields()
    {
        var observation = new LocalCoverageStateObservation {
            Metadata = new CollectorObservationMetadata {
                AgentId = "agent-01",
                HostId = "host-01",
                ProfileId = "windows-security-default",
                FilterId = "security-process-filter",
                ObservedAt = DateTimeOffset.Parse("2026-07-04T00:00:00Z"),
                WindowStart = DateTimeOffset.Parse("2026-07-03T23:55:00Z"),
                WindowEnd = DateTimeOffset.Parse("2026-07-04T00:00:00Z")
            },
            LogKey = new LogTelemetryKey("WindowsEventLog", "Security", "Microsoft-Windows-Security-Auditing", 4688),
            CmdbEntityId = "cmdb:host:host-01",
            EvaluationId = "local-eval-20260704-0000",
            AuditPolicyCategory = "Detailed Tracking",
            AuditPolicySubcategory = "Process Creation",
            AuditPolicySubcategoryGuid = "0cce922b-69ae-11d9-bed3-505054503030",
            AuditSuccessEnabled = true,
            AuditFailureEnabled = false,
            SourceExists = true,
            SourceReadable = true,
            ReadErrorCount = 0,
            ActualReadCount = 8,
            KeptAfterFilterCount = 7,
            DiscardedCount = 1,
            OutputAcceptedCount = 7,
            OutputFailedCount = 0
        };

        var record = observation.ToOutputRecord();

        Assert.AreEqual(LocalCoverageStateObservation.RecordKind, record.Metadata["recordKind"]);
        Assert.AreEqual("security-process-filter", record.Metadata["filterId"]);
        Assert.AreEqual("cmdb:host:host-01", record.Event["cmdbEntityId"]);
        Assert.AreEqual("local-eval-20260704-0000", record.Event["evaluationId"]);
        Assert.AreEqual("Detailed Tracking", record.Event["auditPolicyCategory"]);
        Assert.AreEqual("Process Creation", record.Event["auditPolicySubcategory"]);
        Assert.AreEqual("0cce922b-69ae-11d9-bed3-505054503030", record.Event["auditPolicySubcategoryGuid"]);
        Assert.IsTrue((bool?)record.Event["auditSuccessEnabled"]);
        Assert.IsTrue((bool?)record.Event["sourceExists"]);
        Assert.AreEqual(8L, record.Event["actualReadCount"]);
        Assert.AreEqual(7L, record.Event["keptAfterFilterCount"]);
        Assert.AreEqual(1L, record.Event["discardedCount"]);
        Assert.AreEqual(7L, record.Event["outputAcceptedCount"]);
        Assert.IsFalse(record.Event.ContainsKey("expectedCollectCount"));
        Assert.IsFalse(record.Event.ContainsKey("noiseRatio"));
        Assert.IsFalse(record.Event.ContainsKey("opportunityCostCount"));
        Assert.IsFalse(record.Event.ContainsKey("ruleId"));
        Assert.IsFalse(record.Event.ContainsKey("siemAlertId"));
        Assert.IsFalse(record.Event.ContainsKey("recommendation"));
    }

    private static SourceEvent CreateWindowsEvent(int eventId, string provider) => new(
        new ResourceMetadata {
            SourceType = "WindowsEventLog",
            SourceName = "Security",
            Platform = "windows",
            CollectorId = "endpoint-123",
            Hostname = "host-abc"
        },
        new Dictionary<string, object?> {
            ["EventId"] = eventId,
            ["ProviderName"] = provider
        });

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

    private sealed class TestSink : IOutputWriter
    {
        public string Name => "test";
        public List<ResourceOutputRecord> Records { get; } = [];

        public void OnCompleted()
        { }

        public void OnError(Exception error) => throw error;

        public void OnNext(ResourceOutputRecord value) => Records.Add(value);

        public void Dispose()
        { }
    }

    public TestContext TestContext { get; set; }
}