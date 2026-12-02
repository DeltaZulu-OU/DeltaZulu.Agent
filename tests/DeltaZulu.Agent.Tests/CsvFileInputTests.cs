using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Inputs.Files;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class CsvFileInputTests
{
    private static async Task<SourceEvent[]> ReadAsync(string text)
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, text);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return await new CsvFileInput(path).Open(timeout.Token).ToArray().ToTask(timeout.Token);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task Read_PreservesFirstRecordQuotedFieldsAndExistingCoercion()
    {
        var rows = await ReadAsync("count,ratio,flag,message,empty,space\r\n42,1.25,true,\"a,b\",,  text  \r\n43,2.5,false,\"a\"\"b\",,x\r\n");

        Assert.AreEqual(2, rows.Length);
        Assert.AreEqual(42L, rows[0].Fields["count"]);
        Assert.AreEqual(1.25, rows[0].Fields["ratio"]);
        Assert.AreEqual(true, rows[0].Fields["flag"]);
        Assert.AreEqual("a,b", rows[0].Fields["message"]);
        Assert.AreEqual("", rows[0].Fields["empty"]);
        Assert.AreEqual("  text  ", rows[0].Fields["space"]);
        Assert.AreEqual(43L, rows[1].Fields["count"]);
        Assert.AreEqual("a\"b", rows[1].Fields["message"]);
    }

    [TestMethod]
    public async Task Read_HeaderOnlyProducesNoEvents()
    {
        Assert.AreEqual(0, (await ReadAsync("name,value\r\n")).Length);
    }

    [TestMethod]
    public async Task Read_UsesCommaWithoutAutoDetection()
    {
        var rows = await ReadAsync("name;label,value\r\na;b,c\r\n");

        Assert.AreEqual(1, rows.Length);
        Assert.AreEqual("a;b", rows[0].Fields["name;label"]);
        Assert.AreEqual("c", rows[0].Fields["value"]);
    }

    [TestMethod]
    public async Task Read_MissingFieldDoesNotBecomeEmptyString()
    {
        try
        {
            await ReadAsync("name,value\r\nalice\r\n");
            Assert.Fail("A missing field must fail rather than become an empty string.");
        }
        catch (IndexOutOfRangeException)
        {
            // CsvHelper 34 reports a missing column through its configured strict getter.
        }
    }
}
