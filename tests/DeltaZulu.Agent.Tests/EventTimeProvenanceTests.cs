using System.Reactive.Linq;
using DeltaZulu.Agent.Filter.Kql;
using DeltaZulu.Forward;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Profiles;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class EventTimeProvenanceTests
{
    [TestMethod]
    [DataRow("2024-03-09T10:11:12Z", (int)EventTimeAvailability.CandidateEstablished)]
    [DataRow("2024-03-09T12:11:12+02:00", (int)EventTimeAvailability.CandidateEstablished)]
    [DataRow("2024-03-09T05:11:12-05:00", (int)EventTimeAvailability.CandidateEstablished)]
    [DataRow("2024-03-09 10:11:12.123", (int)EventTimeAvailability.InsufficientClockContext)]
    [DataRow("malformed", (int)EventTimeAvailability.ConversionFailed)]
    [DataRow("", (int)EventTimeAvailability.EmptyText)]
    [DataRow(null, (int)EventTimeAvailability.SourceNull)]
    public void TextConversionDistinguishesClockContextAndAbsence(string? text, int expectedValue)
    {
        var expected = (EventTimeAvailability)expectedValue;
        var original = Event(new Dictionary<string, object?> { ["Text"] = text });
        var result = Observe(original, "Source | extend EventTime = todatetime(Text)");
        Assert.AreSame(original, result.Original);
        Assert.AreEqual("Text", result.Binding.SourceField);
        Assert.IsTrue(result.Binding.UsesConversion);
        Assert.AreEqual(expected, result.Availability);
        Assert.IsTrue(result.BoundaryReached);
        Assert.IsNull(result.QueryFailure);
        Assert.AreEqual(original.Metadata.IngestedAt.UtcDateTime, result.OriginalAcquisitionTime);
        Assert.AreEqual(text, result.Original.Fields["Text"]);
        if (expected == EventTimeAvailability.CandidateEstablished)
        {
            var instant = new DateTime(2024, 3, 9, 10, 11, 12, DateTimeKind.Utc);
            Assert.AreEqual(instant, result.CandidateObservedTime);
            Assert.AreEqual(instant, result.CandidateEffectiveTime);
        }
        else
        {
            Assert.IsNull(result.CandidateObservedTime);
            Assert.AreEqual(original.Metadata.IngestedAt.UtcDateTime, result.CandidateEffectiveTime);
        }
        if (expected == EventTimeAvailability.InsufficientClockContext)
            Assert.IsNotNull(result.PreparedTime);
    }

    [TestMethod]
    public void MissingFieldPreservesExistingCollectionReason()
    {
        var original = Event(new Dictionary<string, object?>()) with {
            NullReasons = new Dictionary<string, ForwardNullReason> { ["Text"] = ForwardNullReason.PolicyDisabled }
        };
        var result = Observe(original, "Source | extend EventTime = todatetime(Text)");
        Assert.AreEqual(EventTimeAvailability.SourceAbsent, result.Availability);
        Assert.AreEqual(ForwardNullReason.PolicyDisabled, result.CollectionNullReason);
        Assert.IsNull(result.ConversionLoss);
        Assert.IsFalse(result.Original.Fields.ContainsKey("Text"));
        Assert.IsNull(result.CandidateObservedTime);
    }

    [TestMethod]
    public void ExistingConversionLossIsNotReclassifiedAsSourceNull()
    {
        var loss = new ForwardConversionLoss { DeclaredType = "datetime", Reason = "OutOfRange" };
        var original = Event(new Dictionary<string, object?> { ["TimeCreated"] = null }) with {
            ConversionLosses = new Dictionary<string, ForwardConversionLoss> { ["TimeCreated"] = loss }
        };
        var result = Observe(original, "Source | extend EventTime = TimeCreated");
        Assert.AreEqual(EventTimeAvailability.ConversionFailed, result.Availability);
        Assert.AreSame(loss, result.ConversionLoss);
        Assert.IsNull(result.CollectionNullReason);
    }

    [TestMethod]
    public void NativeOffsetCarrierPreservesOriginalValueAndUsesUtcInstant()
    {
        var raw = new DateTimeOffset(2024, 3, 9, 12, 11, 12, TimeSpan.FromHours(2));
        var original = Event(new Dictionary<string, object?> { ["TimeCreated"] = raw });
        var result = Observe(original, "Source | extend EventTime = TimeCreated");
        Assert.AreEqual(EventTimeAvailability.CandidateEstablished, result.Availability);
        Assert.AreEqual(raw.UtcDateTime, result.CandidateObservedTime);
        Assert.AreEqual(DateTimeKind.Utc, result.CandidateObservedTime!.Value.Kind);
        Assert.AreEqual(raw, result.Original.Fields["TimeCreated"]);
        Assert.IsFalse(result.Binding.UsesConversion);
    }

    [TestMethod]
    public void RelayReceiptDoesNotManufactureOriginalAcquisitionOrObservedTime()
    {
        var original = Event(new Dictionary<string, object?> { ["Text"] = "2024-03-09T10:11:12Z" }) with {
            ForwardContext = new ForwardSourceContext { AcquisitionId = "upstream" }
        };
        var result = Observe(original, "Source | extend EventTime = todatetime(Text)");
        Assert.AreEqual(EventTimeAvailability.RelayAuthorityUnqualified, result.Availability);
        Assert.IsNotNull(result.PreparedTime);
        Assert.IsNull(result.OriginalAcquisitionTime);
        Assert.IsNull(result.CandidateObservedTime);
        Assert.IsNull(result.CandidateEffectiveTime);
    }

    [TestMethod]
    public void FailedPreparationAndPostCaptureFailureAreDifferentFacts()
    {
        var original = Event(new Dictionary<string, object?> {
            ["Text"] = "2024-03-09T10:11:12Z", ["Denominator"] = 0L
        });
        var before = Observe(original, "Source | extend Quotient = 42 / Denominator | extend EventTime = todatetime(Text)");
        var after = Observe(original, "Source | extend EventTime = todatetime(Text) | where Denominator == 0 | extend Quotient = 42 / Denominator");
        Assert.AreEqual(EventTimeAvailability.BoundaryNotReached, before.Availability);
        Assert.IsFalse(before.BoundaryReached);
        Assert.IsNull(before.PreparedTime);
        Assert.AreEqual("evaluation-error", before.QueryFailure);
        Assert.AreEqual(EventTimeAvailability.CandidateEstablished, after.Availability);
        Assert.IsTrue(after.BoundaryReached);
        Assert.IsNotNull(after.CandidateObservedTime);
        Assert.AreEqual("evaluation-error", after.QueryFailure);
    }

    [TestMethod]
    public void FilteredOccurrenceHasTemporalEvidenceWithoutDelivery()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var original = Event(new Dictionary<string, object?> {
            ["Text"] = "2024-03-09T10:11:12Z", ["Denominator"] = 0L
        });
        var observations = new List<EventTimeObservation>();
        var filtered = new List<SourceEvent>();
        var outputs = executor.ExecuteWithEventTime(Observable.Return(original),
            Profile("Source | extend EventTime = todatetime(Text) | where Denominator == 1"),
            default, filtered.Add, (_, _, _) => { }, observations.Add).ToList().Wait();
        Assert.IsEmpty(outputs);
        Assert.AreSame(original, filtered.Single());
        Assert.AreSame(original, observations.Single().Original);
        Assert.AreEqual(EventTimeAvailability.CandidateEstablished, observations[0].Availability);
    }

    private static EventTimeObservation Observe(SourceEvent original, string query)
    {
        using var executor = new ResourceKqlProfileExecutor();
        var observations = new List<EventTimeObservation>();
        _ = executor.ExecuteWithEventTime(Observable.Return(original), Profile(query), default, null,
            (_, _, _) => { }, observations.Add).ToList().Wait();
        return observations.Single();
    }

    private static ResourceProfile Profile(string query) => new() {
        Id = "eventtime.provenance", Version = "1.0.0",
        Input = new ResourceInputContract {
            Table = "Source", Schema = "Text:string,TimeCreated:datetime,Denominator:long"
        },
        Filter = new ResourceFilter { Query = query }
    };

    private static SourceEvent Event(IReadOnlyDictionary<string, object?> fields) => new(
        new ResourceMetadata {
            SourceType = "test", SourceName = "temporal-provenance",
            IngestedAt = new DateTimeOffset(2024, 3, 10, 2, 0, 0, TimeSpan.FromHours(2))
        }, fields);
}
