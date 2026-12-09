using DeltaZulu.Pipeline.Inputs.Auditd;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class AuditdTests
{
    [TestMethod]
    public void Parse_DecodesExecveArgumentsAndCoercesScalarFields()
    {
        var record = new AuditdRecordParser().Parse("type=EXECVE msg=audit(1710000000.123:42): argc=2 a0=2F62696E2F7368 a1=2D63 uid=1000 exe=\"/bin/bash\" missing=(null) arch=c000003e");

        Assert.AreEqual("1710000000.123:42", record.Id);
        Assert.AreEqual("EXECVE", record.Type);
        Assert.AreEqual(2L, record.Fields["argc"]);
        Assert.AreEqual("/bin/sh", record.Fields["a0"]);
        Assert.AreEqual("-c", record.Fields["a1"]);
        Assert.AreEqual(1000L, record.Fields["uid"]);
        Assert.AreEqual("/bin/bash", record.Fields["exe"]);
        Assert.IsNull(record.Fields["missing"]);
        Assert.AreEqual("c000003e", record.Fields["arch"]);
    }

    [TestMethod]
    public void Parse_QuotedFields_UnescapesAuditdEscapedCharacters()
    {
        var record = new AuditdRecordParser().Parse(@"type=SYSCALL msg=audit(1710000000.123:42): comm=""cmd\""with quote"" cwd=""/tmp/a\\b""");

        Assert.AreEqual("cmd\"with quote", record.Fields["comm"]);
        Assert.AreEqual(@"/tmp/a\b", record.Fields["cwd"]);
    }

    [TestMethod]
    public void Parse_RejectsLinesWithoutAuditPrefix() => Assert.ThrowsExactly<FormatException>(() => new AuditdRecordParser().Parse("not an audit record"));

    [TestMethod]
    public void Flush_GroupsRecordsAndBuildsOrderedArgvForExecve()
    {
        var parser = new AuditdRecordParser();
        var assembler = new AuditdEventAssembler();
        const string id = "1710000000.123:42";

        Assert.IsNull(assembler.Accept(parser.Parse($"type=SYSCALL msg=audit({id}): syscall=59 comm=\"bash\"")));
        Assert.IsNull(assembler.Accept(parser.Parse($"type=EXECVE msg=audit({id}): argc=2 a1=2D6C a0=2F62696E2F62617368")));
        Assert.IsNull(assembler.Accept(parser.Parse($"type=PATH msg=audit({id}): item=0 name=\"/bin/bash\"")));

        var sourceEvent = assembler.Flush(id);

        Assert.IsNotNull(sourceEvent);
        Assert.AreEqual("LinuxAuditd", sourceEvent.Metadata.SourceType);
        Assert.AreEqual(id, sourceEvent.Fields["ID"]);
        var execve = Assert.IsInstanceOfType<Dictionary<string, object?>>(sourceEvent.Fields["EXECVE"]);
        Assert.AreSequenceEqual(new object?[] { "/bin/bash", "-l" }, Assert.IsInstanceOfType<object?[]>(execve["ARGV"]));
        var paths = Assert.IsInstanceOfType<List<Dictionary<string, object?>>>(sourceEvent.Fields["PATH"]);
        Assert.HasCount(1, paths);
        Assert.AreEqual("/bin/bash", paths[0]["name"]);
    }

    [TestMethod]
    [DataRow("1710000000.123:42", 1710000000L, 1230000L)]
    [DataRow("0.001:1", 0L, 10000L)]
    [DataRow("1.1:2", 1L, 1000000L)]
    [DataRow("1710000000.1234567:43", 1710000000L, 1234567L)]
    public void Flush_UsesOriginalAuditTimestamp(string id, long seconds, long fractionTicks)
    {
        var parser = new AuditdRecordParser();
        var assembler = new AuditdEventAssembler();
        var first = $"type=SYSCALL msg=audit({id}): syscall=59";
        var second = $"type=PATH msg=audit({id}): item=0 name=\"/bin/bash\"";
        assembler.Accept(parser.Parse(first));
        assembler.Accept(parser.Parse(second));

        var evt = assembler.Flush(id);
        Assert.IsNotNull(evt);
        var expected = DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(fractionTicks);
        Assert.AreEqual(expected, evt.Metadata.OriginalTimestamp);
        Assert.AreEqual(TimeSpan.Zero, evt.Metadata.OriginalTimestamp.Value.Offset);
        Assert.AreEqual(id, evt.Fields["ID"]);
        Assert.AreSequenceEqual(new[] { first, second }, Assert.IsInstanceOfType<string[]>(evt.Fields["RawEvent"]));
        Assert.IsTrue(evt.Metadata.RawPreserved);
    }

    [TestMethod]
    [DataRow("not-a-time:42")]
    [DataRow("1710000000.:42")]
    [DataRow("1710000000.12345678:42")]
    [DataRow("253402300800.000:42")]
    [DataRow("1710000000.123")]
    public void Flush_InvalidAuditTimestampRetainsEvidenceWithoutInventingTime(string id)
    {
        var parser = new AuditdRecordParser();
        var assembler = new AuditdEventAssembler();
        var raw = $"type=SYSCALL msg=audit({id}): syscall=59";
        var evt = assembler.Accept(parser.Parse(raw), flushImmediately: true);
        Assert.IsNotNull(evt);
        Assert.IsNull(evt.Metadata.OriginalTimestamp);
        Assert.AreEqual(id, evt.Fields["ID"]);
        Assert.AreSequenceEqual(new[] { raw }, Assert.IsInstanceOfType<string[]>(evt.Fields["RawEvent"]));
        Assert.IsTrue(evt.Metadata.RawPreserved);
    }

    [TestMethod]
    public void FlushAll_EmitsAllPendingEventsOnce()
    {
        var parser = new AuditdRecordParser();
        var assembler = new AuditdEventAssembler();

        assembler.Accept(parser.Parse("type=SYSCALL msg=audit(1.1:1): syscall=59"));
        assembler.Accept(parser.Parse("type=SYSCALL msg=audit(1.1:2): syscall=60"));

        Assert.HasCount(2, assembler.FlushAll());
        Assert.IsEmpty(assembler.FlushAll());
    }
}
