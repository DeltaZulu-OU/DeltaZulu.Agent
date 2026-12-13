using System.Reactive.Linq;
using DeltaZulu.Agent.Filter.Kql;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Profiles;
using DeltaZulu.Pipeline.Inputs.Etw;
using DeltaZulu.Pipeline.Inputs.Windows;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class TdhEventTimeTests
{
    [TestMethod]
    public void NativeTimeCreatedWinsOverTimestampPayloadAndPreservesDisplacedEvidence()
    {
        var utc = new DateTime(2024, 3, 9, 10, 11, 12, DateTimeKind.Utc).AddTicks(1234567);
        var fields = EtwSourceContractNormalizer.NormalizeTdh(new Dictionary<string, object?> {
            ["TimeCreated"] = utc,
            ["TimeStamp"] = "provider payload",
            ["EtwPayloadCollisions"] = "existing provider payload",
            ["TimestampUtc"] = "2024-03-10T00:00:00Z"
        });
        Assert.AreEqual(utc, fields["TimeStamp"]);
        Assert.AreEqual(utc, fields["TimeCreated"]);
        var collisions = Assert.IsInstanceOfType<Dictionary<string, object?>>(fields["EtwPayloadCollisions"]);
        Assert.AreEqual("provider payload", collisions["TimeStamp"]);
        Assert.AreEqual("existing provider payload", collisions["EtwPayloadCollisions"]);
        Assert.AreEqual("2024-03-10T00:00:00Z", fields["TimestampUtc"]);
        Assert.AreEqual(utc, Evaluate(fields).TemporalEvidence!.CandidateObservedTime);
    }

    [TestMethod]
    [DataRow("TimeStamp", "2024-03-09T12:11:12+02:00", true)]
    [DataRow("Timestamp", "2024-03-09T05:11:12-05:00", true)]
    [DataRow("TimestampUtc", "2024-03-09T10:11:12Z", true)]
    [DataRow("TimeStamp", "2024-03-09 10:11:12", false)]
    [DataRow("Timestamp", "03/09/2024 10:11:12", false)]
    [DataRow("TimestampUtc", "2024-03-09T10:11:12", false)]
    [DataRow("TimeStamp", "malformed", false)]
    public void CompatibilityAliasesRequireExplicitClockContext(string name, string text, bool valid)
    {
        var fields = EtwSourceContractNormalizer.NormalizeTdh(new Dictionary<string, object?> { [name] = text });
        var expected = valid ? new DateTime(2024, 3, 9, 10, 11, 12, DateTimeKind.Utc) : (DateTime?)null;
        Assert.AreEqual(expected, fields["TimeStamp"]);
        if (name == "TimeStamp")
            Assert.AreEqual(text, Assert.IsInstanceOfType<Dictionary<string, object?>>(fields["EtwPayloadCollisions"])["TimeStamp"]);
        else
            Assert.AreEqual(text, fields[name]);
        Assert.AreEqual(expected, Evaluate(fields).TemporalEvidence!.CandidateObservedTime);
    }

    [TestMethod]
    public void InvalidNativeHeaderDoesNotFallBackToPayloadTime()
    {
        var fields = EtwSourceContractNormalizer.NormalizeTdh(new Dictionary<string, object?> {
            ["TimeCreated"] = new DateTime(2024, 3, 9, 10, 11, 12, DateTimeKind.Unspecified),
            ["TimeStamp"] = new DateTime(2024, 3, 9, 10, 11, 12, DateTimeKind.Utc)
        });
        Assert.IsNull(fields["TimeStamp"]);
        Assert.IsNull(Evaluate(fields).TemporalEvidence!.CandidateObservedTime);
        Assert.IsInstanceOfType<Dictionary<string, object?>>(fields["EtwPayloadCollisions"]);
    }

    [TestMethod]
    public void MissingTdhTimestampRemainsAbsent()
    {
        var fields = EtwSourceContractNormalizer.NormalizeTdh(new Dictionary<string, object?> { ["EventId"] = 42 });
        Assert.IsFalse(fields.ContainsKey("TimeStamp"));
        Assert.IsNull(Evaluate(fields).TemporalEvidence!.CandidateObservedTime);
    }

    [TestMethod]
    public void TdhMaterializerPreservesCaseDistinctHeaderAndPayloadFields()
    {
        var utc = new DateTime(2024, 3, 9, 10, 11, 12, DateTimeKind.Utc);
        var raw = new Dictionary<string, object>(StringComparer.Ordinal) {
            ["TimeCreated"] = utc,
            ["TimeStamp"] = "canonical spelling payload",
            ["Timestamp"] = "alternate spelling payload",
            ["timestamp"] = "lowercase payload"
        };
        Assert.IsTrue(EtwTdhEventFields.TryMaterialize(raw, out var fields));
        Assert.AreEqual(utc, fields["TimeStamp"]);
        Assert.AreEqual("alternate spelling payload", fields["Timestamp"]);
        Assert.AreEqual("lowercase payload", fields["timestamp"]);
        var collisions = Assert.IsInstanceOfType<Dictionary<string, object?>>(fields["EtwPayloadCollisions"]);
        Assert.AreEqual("canonical spelling payload", collisions["TimeStamp"]);
        Assert.AreEqual(utc, Evaluate(fields).TemporalEvidence!.CandidateObservedTime);
    }

    private static ResourceOutputRecord Evaluate(IReadOnlyDictionary<string, object?> fields)
    {
        var source = WindowsSourceEventMapper.FromDictionary(fields, "WindowsEtw", "etl", "test") with {
            NativeSchema = "WindowsEtw.Native"
        };
        var profile = new ResourceProfile {
            Id = "tdh.temporal", Version = "1.0.0",
            Resource = new ResourceDescriptor { Family = "etw" },
            Input = new ResourceInputContract { Table = "Source", Schema = "WindowsEtw.Native" },
            Filter = new ResourceFilter { Query = "Source | extend EventTime = TimeStamp" }
        };
        using var executor = new ResourceKqlProfileExecutor(interactive: false, requireEventTime: true);
        executor.ValidateProfile(profile);
        return executor.Execute(Observable.Return(source), profile).ToList().Wait().Single();
    }
}
