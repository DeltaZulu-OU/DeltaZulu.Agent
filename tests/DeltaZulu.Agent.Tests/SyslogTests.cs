using DeltaZulu.Pipeline.Inputs.Syslog;
using System.Reactive.Linq;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class SyslogTests
{
    [TestMethod]
    public void Parse_Rfc5424Message_DecodesPriorityStructuredFieldsAndKeyValues()
    {
        var evt = new LightweightSyslogParser().Parse("<34>1 2024-03-09T10:11:12Z host1 sshd 123 ID47 - Accepted user=bob src=10.0.0.5", "tcp", "192.0.2.10");

        Assert.AreEqual("LinuxSyslog", evt.Metadata.SourceType);
        Assert.AreEqual("host1", evt.Metadata.Hostname);
        Assert.AreEqual(34, evt.Fields["Priority"]);
        Assert.AreEqual("auth", evt.Fields["Facility"]);
        Assert.AreEqual("crit", evt.Fields["Severity"]);
        Assert.AreEqual(123, evt.Fields["ProcessId"]);
        Assert.AreEqual("Accepted user=bob src=10.0.0.5", evt.Fields["Message"]);
        Assert.AreEqual("192.0.2.10", evt.Fields["SourceIpAddress"]);
        var extracted = Assert.IsInstanceOfType<Dictionary<string, object?>>(evt.Fields["ExtractedData"]);
        Assert.AreEqual("bob", extracted["user"]);
        Assert.AreEqual("10.0.0.5", extracted["src"]);
    }

    [TestMethod]
    [DataRow("2024-03-09T10:11:12Z", 0)]
    [DataRow("2024-03-09T12:11:12+02:00", 0)]
    [DataRow("2024-03-09T05:11:12-05:00", 0)]
    [DataRow("2024-03-09T10:11:12.123456Z", 1234560)]
    public void Parse_Rfc5424Timestamp_UsesSourceInstant(string token, int fractionTicks)
    {
        var raw = $"<34>1 {token} host app 123 ID47 - payload";
        var parser = new LightweightSyslogParser();
        var evt = parser.Parse(raw, "live");
        var replay = parser.Parse(raw, "replay");
        var expected = new DateTimeOffset(2024, 3, 9, 10, 11, 12, TimeSpan.Zero).AddTicks(fractionTicks);
        Assert.AreEqual(expected, evt.Metadata.OriginalTimestamp);
        Assert.AreEqual(TimeSpan.Zero, evt.Metadata.OriginalTimestamp!.Value.Offset);
        Assert.AreEqual(expected, replay.Metadata.OriginalTimestamp);
        Assert.AreEqual(expected, ((DateTimeOffset)evt.Fields["Timestamp"]!).ToUniversalTime());
        Assert.AreEqual(raw, evt.Fields["RawMessage"]);
        Assert.IsTrue(evt.Metadata.RawPreserved);
    }

    [TestMethod]
    [DataRow("<34>1 - host app 123 ID47 - payload")]
    [DataRow("<34>1 2024-03-09T10:11:12 host app 123 ID47 - payload")]
    [DataRow("<34>1 2024-03-09T10:11:12.1234567Z host app 123 ID47 - payload")]
    [DataRow("<34>1 2024-03-09t10:11:12z host app 123 ID47 - payload")]
    [DataRow("<34>1 2024-02-30T10:11:12Z host app 123 ID47 - payload")]
    [DataRow("<34>1 2024-03-09T10:11:60Z host app 123 ID47 - payload")]
    [DataRow("<34>Mar  9 10:11:12 host app: payload")]
    [DataRow("plain message")]
    public void Parse_UnestablishedSourceTime_DoesNotInventInstant(string raw)
    {
        var evt = new LightweightSyslogParser().Parse(raw, "file");
        Assert.IsNull(evt.Metadata.OriginalTimestamp);
        Assert.IsTrue(!evt.Fields.TryGetValue("Timestamp", out var time) || time is null,
            "An unestablished source instant must not survive as a typed timestamp field.");
        Assert.AreEqual(raw, evt.Fields["RawMessage"]);
        Assert.IsTrue(evt.Metadata.RawPreserved);
        Assert.IsInstanceOfType<DateTimeOffset>(evt.Fields["ReceivedAt"]);
    }

    [TestMethod]
    public void Parse_Rfc3164Message_ExtractsProcessAndQuotedKeyValues()
    {
        var evt = new LightweightSyslogParser().Parse("<38>Mar  9 10:11:12 web sudo[321]: action=\"session opened\" path=\"/tmp/a\\\\b\" user=root", "file");

        Assert.AreEqual("web", evt.Fields["Hostname"]);
        Assert.AreEqual("sudo", evt.Fields["ProcessName"]);
        Assert.AreEqual(321, evt.Fields["ProcessId"]);
        var extracted = Assert.IsInstanceOfType<Dictionary<string, object?>>(evt.Fields["ExtractedData"]);
        Assert.AreEqual("session opened", extracted["action"]);
        Assert.AreEqual(@"/tmp/a\b", extracted["path"]);
        Assert.AreEqual("root", extracted["user"]);
    }

    [TestMethod]
    public void Parse_Rfc3164MessageWithPriority_DecodesEnvelopeAndPriority()
    {
        const string raw = "<134>Jun  2 00:41:47 sensor snort[427]: [1:19559:5] SERVER-OTHER sample alert";

        var evt = new LightweightSyslogParser().Parse(raw, "syslog-udp");

        Assert.AreEqual(134, evt.Fields["Priority"]);
        Assert.AreEqual("local0", evt.Fields["Facility"]);
        Assert.AreEqual("info", evt.Fields["Severity"]);
        Assert.AreEqual("sensor", evt.Fields["Hostname"]);
        Assert.AreEqual("snort", evt.Fields["AppName"]);
        Assert.AreEqual(427, evt.Fields["ProcessId"]);
        Assert.AreEqual(" [1:19559:5] SERVER-OTHER sample alert", evt.Fields["Message"]);
        Assert.AreEqual(raw, evt.Fields["RawMessage"]);
    }

    [TestMethod]
    public void Parse_Rfc3164MessageWithoutPriority_DecodesEnvelopeWithoutPriorityFields()
    {
        const string raw = "Jun  2 00:41:47 sensor snort[427]: [1:19559:5] SERVER-OTHER sample alert";

        var evt = new LightweightSyslogParser().Parse(raw, "syslog-file");

        Assert.IsFalse(evt.Fields.ContainsKey("Priority"));
        Assert.IsFalse(evt.Fields.ContainsKey("Facility"));
        Assert.IsFalse(evt.Fields.ContainsKey("Severity"));
        Assert.AreEqual("sensor", evt.Fields["Hostname"]);
        Assert.AreEqual("snort", evt.Fields["AppName"]);
        Assert.AreEqual(427, evt.Fields["ProcessId"]);
        Assert.AreEqual(" [1:19559:5] SERVER-OTHER sample alert", evt.Fields["Message"]);
        Assert.AreEqual(raw, evt.Fields["RawMessage"]);
    }

    [TestMethod]
    public void Parse_Rfc3164SnortMessage_PreservesPdagMessageBody()
    {
        const string raw = "Jun  2 00:41:47 demo snort: [1:19559:5] SERVER-OTHER sample alert";

        var evt = new LightweightSyslogParser().Parse(raw, "syslog-tcp");

        Assert.AreEqual("demo", evt.Fields["Hostname"]);
        Assert.AreEqual("snort", evt.Fields["AppName"]);
        Assert.AreEqual(" [1:19559:5] SERVER-OTHER sample alert", evt.Fields["Message"]);
        Assert.AreEqual(raw, evt.Fields["RawMessage"]);
    }

    [TestMethod]
    public void Parse_Rfc5424Message_PreservesStructuredDataWithQuotedBrackets()
    {
        const string raw = "<165>1 2024-03-09T10:11:12.123456Z router app 999 ID47 [exampleSDID@32473 note=\"contains ] bracket\" path=\"/tmp/a b\"] Configuration reload";

        var evt = new LightweightSyslogParser().Parse(raw, "tcp");

        Assert.AreEqual("2024-03-09T10:11:12.1234560+00:00", ((DateTimeOffset)evt.Fields["Timestamp"]!).ToString("O"));
        Assert.AreEqual("[exampleSDID@32473 note=\"contains ] bracket\" path=\"/tmp/a b\"]", evt.Fields["StructuredData"]);
        Assert.AreEqual("Configuration reload", evt.Fields["Message"]);
    }

    [TestMethod]
    public void Parse_Rfc5424ShapeWithoutPriority_IsNotMistakenForSyslogEnvelope()
    {
        const string raw = "1 2024-03-09T10:11:12Z host1 snort 123 ID47 - payload";

        var evt = new LightweightSyslogParser().Parse(raw, "stdin");

        Assert.AreEqual(raw, evt.Fields["Message"]);
        Assert.AreEqual(raw, evt.Fields["RawMessage"]);
        Assert.IsFalse(evt.Fields.ContainsKey("Priority"));
        Assert.IsFalse(evt.Fields.ContainsKey("Hostname"));
        Assert.IsFalse(evt.Fields.ContainsKey("AppName"));
        Assert.IsFalse(evt.Fields.ContainsKey("SyslogVersion"));
    }

    [TestMethod]
    public async Task SyslogFileTailInput_ContinuesAfterFileTruncation()
    {
        var path = Path.Combine(Path.GetTempPath(), $"deltazulu-syslog-tail-{Guid.NewGuid():N}.log");
        await File.WriteAllTextAsync(path, "<38>Mar  9 10:11:12 web sudo[321]: old=true\n", TestContext.CancellationToken);
        var input = new SyslogFileTailInput(path, "tail-test", TimeSpan.FromMilliseconds(20));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var seen = new List<string>();
        using var subscription = input.Open(cts.Token).Subscribe(evt => {
            if (evt.Fields.TryGetValue("Message", out var message) && message is string text)
            {
                lock (seen)
                {
                    seen.Add(text);
                }
            }
        });

        await File.AppendAllTextAsync(path, "<38>Mar  9 10:11:13 web sudo[321]: first=true\n", TestContext.CancellationToken);
        await WaitUntilAsync(() => {
            lock (seen)
            {
                return seen.Contains(" first=true");
            }
        }, cts.Token);

        await File.WriteAllTextAsync(path, "<38>Mar  9 10:11:14 web sudo[321]: after_truncate=true\n", TestContext.CancellationToken);
        await WaitUntilAsync(() => {
            lock (seen)
            {
                return seen.Contains(" after_truncate=true");
            }
        }, cts.Token);

        File.Delete(path);
    }

    [TestMethod]
    public void Parse_UnstructuredMessage_PreservesRawMessageAndBody()
    {
        var evt = new LightweightSyslogParser().Parse("plain message without syslog header", "stdin");

        Assert.AreEqual("plain message without syslog header", evt.Fields["RawMessage"]);
        Assert.AreEqual("plain message without syslog header", evt.Fields["Message"]);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(20, cancellationToken);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public void EnsureFifo_CreatesLinuxNamedPipe()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"deltazulu-fifo-{Guid.NewGuid():N}");
        var fifoPath = Path.Combine(directory, "logs.fifo");
        try
        {
            FifoSyslogInput.EnsureFifo(fifoPath);
            Assert.IsTrue(FifoExists(fifoPath), "EnsureFifo should create the FIFO path.");

            FifoSyslogInput.EnsureFifo(fifoPath);
            Assert.IsTrue(FifoExists(fifoPath), "EnsureFifo should leave an existing FIFO in place.");
        }
        finally
        {
            if (FifoExists(fifoPath))
            {
                File.Delete(fifoPath);
            }

            if (Directory.Exists(directory))
            {
                Directory.Delete(directory);
            }
        }
    }

    private static bool FifoExists(string path)
    {
        var directory = Path.GetDirectoryName(path);
        return !string.IsNullOrWhiteSpace(directory)
            && Directory.Exists(directory)
            && Directory.EnumerateFileSystemEntries(directory).Contains(path);
    }

    public TestContext TestContext { get; set; }
}
