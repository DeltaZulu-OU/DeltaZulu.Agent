using System.Reactive.Linq;
using System.Text.Json;
using DeltaZulu.Agent.Filter.Kql;
using DeltaZulu.Forward;
using DeltaZulu.Pipeline.Core.Delivery;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Profiles;
using DeltaZulu.Pipeline.Inputs.Syslog;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class EventTimeEvidenceRetentionTests
{
    [TestMethod]
    [DataRow("Source | extend EventTime = todatetime(Text) | where Denominator == 0 | project Denominator", false, true)]
    [DataRow("Source | extend EventTime = todatetime(Text) | where Denominator == 0 | extend Quotient = 42 / Denominator", true, true)]
    [DataRow("Source | extend Quotient = 42 / Denominator | extend EventTime = todatetime(Text)", true, false)]
    public void RetainedOutputOwnsTemporalEvidenceRegardlessOfProjectionOrFailure(string query, bool failed, bool reached)
    {
        var original = Event("2024-03-09T12:11:12.1234567+02:00");
        using var executor = new ResourceKqlProfileExecutor();
        var output = Execute(executor, original, Profile(query));
        var evidence = output.TemporalEvidence!;
        Assert.IsNotNull(evidence);
        Assert.AreSame(original, evidence.Original);
        Assert.AreEqual(original.Metadata.EventUid, output.AcquisitionId);
        Assert.AreEqual(original.Metadata.IngestedAt.UtcDateTime, evidence.OriginalAcquisitionTime);
        Assert.AreEqual(original.Fields["Text"], output.Event["Text"]);
        Assert.AreEqual("Text", evidence.SourceField);
        Assert.IsTrue(evidence.UsesConversion);
        Assert.AreEqual(reached, evidence.BoundaryReached);
        Assert.AreEqual(failed ? "evaluation-error" : null, output.QueryFailure);
        Assert.AreEqual(output.QueryFailure, evidence.QueryFailure);
        Assert.IsFalse(output.Event.ContainsKey("EventTime"));
        var instant = new DateTime(2024, 3, 9, 10, 11, 12, DateTimeKind.Utc).AddTicks(1234567);
        Assert.AreEqual(reached ? instant : (DateTime?)null, evidence.CandidateObservedTime);
        Assert.AreEqual(reached ? instant : original.Metadata.IngestedAt.UtcDateTime, evidence.CandidateEffectiveTime);
    }

    [TestMethod]
    [DataRow("EventTime")]
    [DataRow("eventtime")]
    public void CollidingSourceValueIsNotReinterpretedAsTemporalEvidence(string field)
    {
        var original = Event("2024-03-09T10:11:12Z");
        var fields = original.Fields.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        fields.Add(field, "source collision");
        original = original with { Fields = fields };
        using var executor = new ResourceKqlProfileExecutor();
        var output = Execute(executor, original, Profile("Source | extend EventTime = todatetime(Text)"));
        Assert.AreEqual("source collision", output.Event[field]);
        Assert.AreEqual("output-collision", output.QueryFailure);
        var evidence = output.TemporalEvidence!;
        Assert.IsNotNull(evidence);
        Assert.AreEqual(EventTimeAvailability.BoundaryNotReached, evidence.Availability);
        Assert.AreEqual("output-collision", evidence.QueryFailure);
        Assert.IsNull(evidence.CandidateObservedTime);
        Assert.AreSame(original, evidence.Original);
    }

    [TestMethod]
    [DataRow("<34>1 2024-03-09T12:11:12.123456+02:00 host app 123 ID47 - payload", true)]
    [DataRow("<34>1 - host app 123 ID47 - payload", false)]
    [DataRow("<34>1 2024-03-09T10:11:12 host app 123 ID47 - payload", false)]
    [DataRow("<34>Mar  9 10:11:12 host app: payload", false)]
    public void ActualSyslogAcquisitionPreservesEnvelopeEvidenceWithoutReparsing(string raw, bool observed)
    {
        var source = new LightweightSyslogParser().Parse(raw, "file");
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "syslog.temporal", Version = "1.0.0",
            Resource = new ResourceDescriptor { Family = "syslog" },
            Input = new ResourceInputContract { Table = "Source", Schema = "LinuxSyslog.Native" },
            Filter = new ResourceFilter { Query = "Source | extend EventTime = Timestamp | where isnotempty(Message) | project Message" }
        };
        var output = Execute(executor, source, profile);
        var evidence = output.TemporalEvidence!;
        Assert.IsNotNull(evidence);
        Assert.AreSame(source, evidence.Original);
        Assert.AreEqual(raw, output.Event["RawMessage"]);
        Assert.AreEqual(raw, evidence.Original.Fields["RawMessage"]);
        Assert.AreEqual("Timestamp", evidence.SourceField);
        Assert.IsFalse(evidence.UsesConversion);
        Assert.IsFalse(output.Event.ContainsKey("EventTime"));
        Assert.AreEqual(source.Metadata.OriginalTimestamp?.UtcDateTime, evidence.CandidateObservedTime);
        Assert.AreEqual(observed, evidence.CandidateObservedTime.HasValue);
        Assert.AreEqual(source.Metadata.IngestedAt.UtcDateTime, evidence.OriginalAcquisitionTime);
    }

    [TestMethod]
    public void LocalEvidenceDoesNotChangeTheExistingWireOrJsonContract()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var original = Event("2024-03-09T10:11:12Z");
        var output = Execute(executor, original, Profile("Source | extend EventTime = todatetime(Text) | where Denominator == 0 | project Denominator"));
        Assert.IsNotNull(output.TemporalEvidence);
        var baseline = output with { TemporalEvidence = null };
        Assert.AreEqual(JsonSerializer.Serialize(baseline), JsonSerializer.Serialize(output));
        var wire = ResourceOutputRecordForwardMapper.ToForwardLogRecord(output);
        var prior = ResourceOutputRecordForwardMapper.ToForwardLogRecord(baseline);
        CollectionAssert.AreEquivalent(prior.Fields.Keys.ToArray(), wire.Fields.Keys.ToArray());
        Assert.AreEqual(prior.AcquisitionId, wire.AcquisitionId);
        Assert.AreEqual(prior.TimestampOrigin, wire.TimestampOrigin);
        Assert.IsFalse(wire.Fields.ContainsKey("EventTime"));
        var decoded = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(wire));
        Assert.AreEqual(original.Fields["Text"], decoded.Fields["Text"]);
    }

    [TestMethod]
    public void LegacyProductionPathDoesNotAttachCandidateEvidence()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var output = executor.Execute(Observable.Return(Event("2024-03-09T10:11:12Z")),
            Profile("Source | where Denominator == 0")).ToList().Wait().Single();
        Assert.IsNull(output.TemporalEvidence);
    }

    private static ResourceOutputRecord Execute(ResourceKqlProfileExecutor executor, SourceEvent source, ResourceProfile profile) =>
        executor.ExecuteWithEventTime(Observable.Return(source), profile, default, null, (_, _, _) => { })
            .ToList().Wait().Single();

    private static ResourceProfile Profile(string query) => new() {
        Id = "temporal.retention", Version = "1.0.0",
        Input = new ResourceInputContract { Table = "Source", Schema = "Text:string,Denominator:long" },
        Filter = new ResourceFilter { Query = query }
    };

    private static SourceEvent Event(string text) => new(
        new ResourceMetadata {
            SourceType = "test", SourceName = "temporal-retention", RawPreserved = true,
            IngestedAt = new DateTimeOffset(2024, 3, 10, 2, 0, 0, TimeSpan.FromHours(2))
        },
        new Dictionary<string, object?> { ["Text"] = text, ["Denominator"] = 0L });
}
