using DeltaZulu.Agent.Filter.Kql;
using DeltaZulu.Pipeline.Core.Profiles;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class EventTimeAdmissionTests
{
    [TestMethod]
    [DataRow("Source | extend EventTime = TimeCreated | where EventId == 1", "TimeCreated", false)]
    [DataRow("Source | extend Intermediate = TimeCreated | extend EventTime = Intermediate", "TimeCreated", false)]
    [DataRow("Source | extend EventTime = TimeCreated | project EventTime, EventId | where EventId == 1", "TimeCreated", false)]
    [DataRow("Source | extend EventTime = TimeCreated | where EventId == 1 | project EventId", "TimeCreated", false)]
    [DataRow("Source | extend Intermediate = Message | extend EventTime = todatetime(Intermediate) | where EventId == 1", "Message", true)]
    [DataRow("Source | extend Intermediate = todatetime(Message) | project EventTime = Intermediate, EventId", "Message", true)]
    [DataRow("Source | extend EventTime = todatetime(TimeCreated)", "TimeCreated", true)]
    public void CandidateBindsDeclaredSourceDependency(string query, string expectedRoot, bool conversion)
    {
        var result = ProductionQueryAdmission.CompileEventTime(query, "Source", Normalizer());
        Assert.AreEqual(expectedRoot, result.SourceField);
        Assert.AreEqual(conversion, result.UsesConversion);
    }

    [TestMethod]
    [DataRow("Source")]
    [DataRow("Source | where EventId == 1")]
    [DataRow("Source | where EventId == 1 | extend EventTime = TimeCreated")]
    [DataRow("Source | extend eventtime = TimeCreated")]
    [DataRow("Source | extend EventTime = Message")]
    [DataRow("Source | extend EventTime = todatetime(UnknownPayloadField)")]
    [DataRow("Source | extend EventTime = todatetime(EventId)")]
    [DataRow("Source | extend EventTime = todatetime(_metadata)")]
    [DataRow("Source | extend EventTime = todatetime(source)")]
    [DataRow("Source | extend EventTime = now()")]
    [DataRow("Source | extend Intermediate = now() | extend EventTime = Intermediate")]
    [DataRow("Source | extend EventTime = datetime(2024-01-01)")]
    [DataRow("Source | extend EventTime = todatetime('2024-01-01')")]
    [DataRow("Source | extend EventTime = TimeCreated | project EventId | where EventId == 1")]
    [DataRow("Source | extend EventTime = TimeCreated | where EventId == 1 | extend EventTime = TimeCreated")]
    [DataRow("Source | extend EventTime = TimeCreated | project EventId | extend EventTime = TimeCreated")]
    [DataRow("Source | extend EventTime = TimeCreated | where EventId == 1 | extend eventtime = TimeCreated")]
    public void CandidateRejectsUnqualifiedDefinitions(string query)
    {
        Assert.ThrowsExactly<NotSupportedException>(() =>
            ProductionQueryAdmission.CompileEventTime(query, "Source", Normalizer()));
    }

    [TestMethod]
    public void CandidateRejectsDeclaredEventTimeCollision()
    {
        var normalizer = DeclaredFieldNormalizer.ForProfile("Source", new ResourceProfile {
            Input = new ResourceInputContract { Schema = "EventTime:datetime,TimeCreated:datetime" }
        });
        Assert.ThrowsExactly<NotSupportedException>(() =>
            ProductionQueryAdmission.CompileEventTime("Source | extend EventTime = TimeCreated", "Source", normalizer));
        Assert.ThrowsExactly<NotSupportedException>(() =>
            ProductionQueryAdmission.CompileEventTime("Source", "Source", normalizer));
    }

    [TestMethod]
    public void NativeSyslogAcquisitionTimeIsNotObservedTime()
    {
        var normalizer = DeclaredFieldNormalizer.ForProfile("Source", new ResourceProfile {
            Resource = new ResourceDescriptor { Family = "syslog" },
            Input = new ResourceInputContract { Schema = "LinuxSyslog.Native" }
        });
        Assert.ThrowsExactly<NotSupportedException>(() =>
            ProductionQueryAdmission.CompileEventTime("Source | extend EventTime = ReceivedAt", "Source", normalizer));
        var result = ProductionQueryAdmission.CompileEventTime("Source | extend EventTime = Timestamp", "Source", normalizer);
        Assert.AreEqual("Timestamp", result.SourceField);
    }

    [TestMethod]
    public void ExistingProductionAdmissionRemainsUnchangedUntilActivation()
    {
        Assert.IsTrue(ProductionQueryAdmission.Compile("Source | where EventId == 1", "Source", Normalizer()).Supported);
        Assert.ThrowsExactly<NotSupportedException>(() =>
            ProductionQueryAdmission.Compile("Source | extend EventTime = todatetime(Message)", "Source", Normalizer()));
    }

    private static DeclaredFieldNormalizer Normalizer() =>
        DeclaredFieldNormalizer.ForProfile("Source", new ResourceProfile {
            Resource = new ResourceDescriptor { Family = "eventlog" },
            Input = new ResourceInputContract { Schema = "WindowsEventLog.Native" }
        });
}
