using System.Reactive.Linq;
using DeltaZulu.Agent.Filter.Kql;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Profiles;
using DeltaZulu.Pipeline.Inputs.Auditd;
using DeltaZulu.Pipeline.Inputs.Etw;
using DeltaZulu.Pipeline.Inputs.Windows;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class NativeEventTimeAuthorityTests
{
    [TestMethod]
    [DataRow("1710000000.123:42", 1710000000L, 1230000L)]
    [DataRow("0.001:1", 0L, 10000L)]
    [DataRow("1710000000.1234567:43", 1710000000L, 1234567L)]
    [DataRow("253402300799.9999999:1", 253402300799L, 9999999L)]
    public void AuditdAssemblerExposesExistingDecodedInstantToKql(string id, long seconds, long fractionTicks)
    {
        var raw = $"type=SYSCALL msg=audit({id}): syscall=59";
        var source = new AuditdEventAssembler().Accept(new AuditdRecordParser().Parse(raw), flushImmediately: true)!;
        var expected = DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(fractionTicks).UtcDateTime;
        Assert.AreEqual(expected, source.Fields["Timestamp"]);
        Assert.AreEqual(expected, source.Metadata.OriginalTimestamp?.UtcDateTime);
        var output = Evaluate(source, "auditd", "LinuxAuditd.AssembledEvent", "Timestamp");
        Assert.AreEqual(expected, output.TemporalEvidence!.CandidateObservedTime);
        Assert.AreEqual("Timestamp", output.TemporalEvidence.SourceField);
        Assert.AreEqual(id, output.Event["ID"]);
        Assert.AreSequenceEqual(new[] { raw }, Assert.IsInstanceOfType<string[]>(source.Fields["RawEvent"]));
        Assert.AreSame(source, output.TemporalEvidence.Original);
    }

    [TestMethod]
    [DataRow("not-a-time:42")]
    [DataRow("1710000000.12345678:42")]
    [DataRow("253402300800.000:42")]
    public void InvalidAuditTimeRemainsNullThroughExecutor(string id)
    {
        var raw = $"type=SYSCALL msg=audit({id}): syscall=59";
        var source = new AuditdEventAssembler().Accept(new AuditdRecordParser().Parse(raw), flushImmediately: true)!;
        Assert.IsNull(source.Fields["Timestamp"]);
        var output = Evaluate(source, "auditd", "LinuxAuditd.AssembledEvent", "Timestamp");
        Assert.IsNull(output.TemporalEvidence!.CandidateObservedTime);
        Assert.AreEqual(source.Metadata.IngestedAt.UtcDateTime, output.TemporalEvidence.CandidateEffectiveTime);
        Assert.AreEqual(id, output.Event["ID"]);
        Assert.AreSequenceEqual(new[] { raw }, Assert.IsInstanceOfType<string[]>(source.Fields["RawEvent"]));
    }

    [TestMethod]
    public void AuditRecordTypeCannotReplaceNativeTimestamp()
    {
        var source = new AuditdEventAssembler().Accept(
            new AuditdRecordParser().Parse("type=TIMESTAMP msg=audit(1.1:2): value=123"), flushImmediately: true)!;
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1).AddTicks(1000000).UtcDateTime, source.Fields["Timestamp"]);
        Assert.IsInstanceOfType<Dictionary<string, object?>>(source.Fields["TIMESTAMP"]);
        var output = Evaluate(source, "auditd", "LinuxAuditd.AssembledEvent", "Timestamp");
        Assert.AreEqual(source.Fields["Timestamp"], output.TemporalEvidence!.CandidateObservedTime);
    }

    [TestMethod]
    public void NativeWindowsReaderLocalPresentationRoundTripsToUtc()
    {
        var utc = new DateTime(2024, 10, 27, 1, 30, 0, DateTimeKind.Utc).AddTicks(1234567);
        Assert.AreEqual(utc, WindowsSourceEventMapper.NormalizeNativeTimestamp(utc));
        var converted = WindowsSourceEventMapper.NormalizeNativeTimestamp(utc.ToLocalTime());
        Assert.AreEqual(utc, converted);
        Assert.AreEqual(DateTimeKind.Utc, converted!.Value.Kind);
        Assert.IsNull(WindowsSourceEventMapper.NormalizeNativeTimestamp(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified)));
        Assert.IsNull(WindowsSourceEventMapper.NormalizeNativeTimestamp(null));
    }

    [TestMethod]
    [DataRow("WindowsEventLog", "eventlog", "WindowsEventLog.Native", "TimeCreated")]
    [DataRow("WindowsEtw", "etw", "WindowsEtw.Native", "TimeStamp")]
    public void WindowsNativeHeaderEstablishesSourceInstant(string sourceType, string family, string schema, string field)
    {
        var utc = new DateTime(2024, 10, 27, 1, 30, 0, DateTimeKind.Utc).AddTicks(1234567);
        var fields = new Dictionary<string, object?> { [field] = WindowsSourceEventMapper.NormalizeNativeTimestamp(utc.ToLocalTime()) };
        var source = WindowsSourceEventMapper.FromDictionary(fields, sourceType, "native", "test") with { NativeSchema = schema };
        Assert.AreEqual(utc, source.Metadata.OriginalTimestamp?.UtcDateTime);
        var output = Evaluate(source, family, schema, field);
        Assert.AreEqual(utc, output.TemporalEvidence!.CandidateObservedTime);
        Assert.AreEqual(utc, output.Event[field]);
        Assert.AreEqual(source.Metadata.IngestedAt.UtcDateTime, output.TemporalEvidence.OriginalAcquisitionTime);
    }

    [TestMethod]
    public void EtwEnvelopeKeepsRawCounterSeparateFromUtcInstant()
    {
        var utc = new DateTime(2024, 10, 27, 1, 30, 0, DateTimeKind.Utc);
        var envelope = new NativeEtwEnvelope {
            ProviderName = "test", ProviderGuid = Guid.Empty, TimestampUtc = utc, TimestampRaw = 123456789
        };
        var fields = envelope.ToDictionary();
        var source = WindowsSourceEventMapper.FromDictionary(fields, "WindowsEtw", "native", "TraceEvent") with { NativeSchema = "WindowsEtw.Native" };
        var output = Evaluate(source, "etw", "WindowsEtw.Native", "TimeStamp");
        Assert.AreEqual(utc, output.TemporalEvidence!.CandidateObservedTime);
        Assert.AreEqual(123456789L, output.Event["TimestampRaw"]);
        Assert.AreEqual(utc, source.Metadata.OriginalTimestamp?.UtcDateTime);
    }

    [TestMethod]
    public void WindowsMapperDoesNotInventTimestampWhenNativeHeaderIsMissing()
    {
        var source = WindowsSourceEventMapper.FromDictionary(new Dictionary<string, object?> { ["EventId"] = 1 },
            "WindowsEventLog", "native", "test") with { NativeSchema = "WindowsEventLog.Native" };
        Assert.IsNull(source.Metadata.OriginalTimestamp);
        Assert.IsNull(Evaluate(source, "eventlog", "WindowsEventLog.Native", "TimeCreated").TemporalEvidence!.CandidateObservedTime);
    }

    private static ResourceOutputRecord Evaluate(SourceEvent source, string family, string schema, string field)
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "native.temporal", Version = "1.0.0",
            Resource = new ResourceDescriptor { Family = family },
            Input = new ResourceInputContract { Table = "Source", Schema = schema },
            Filter = new ResourceFilter { Query = $"Source | extend EventTime = {field} | where isnotempty(source) | project source" }
        };
        return executor.ExecuteWithEventTime(Observable.Return(source), profile, default, null, (_, _, _) => { })
            .ToList().Wait().Single();
    }
}
