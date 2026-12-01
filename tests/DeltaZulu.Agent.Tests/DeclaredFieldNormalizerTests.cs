using DeltaZulu.Agent.Filter.Kql;
using DeltaZulu.Agent.SchemaMetadata;
using DeltaZulu.Kql;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class DeclaredFieldNormalizerTests
{
    [TestMethod]
    public void Normalize_UsesDeclaredTypesAndSeparateLosses()
    {
        var schema = SchemaTextParser.Parse("Source", "a:long,A:string,instant:datetime,narrow:real,bad:int,missing:long,empty:long", "test");
        var instant = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.FromHours(2));
        var input = new Dictionary<string, object?> {
            ["a"] = 42, ["A"] = "0042", ["instant"] = instant,
            ["narrow"] = long.MaxValue, ["bad"] = "42", ["empty"] = null,
            ["undeclared"] = "2026-01-01T10:00:00Z"
        };

        var (fields, losses) = new DeclaredFieldNormalizer(schema).Normalize(input);
        Assert.AreEqual(42L, fields["a"]);
        Assert.AreEqual("0042", fields["A"]);
        Assert.AreEqual(instant.UtcDateTime, fields["instant"]);
        Assert.AreEqual(DateTimeKind.Utc, ((DateTime)fields["instant"]!).Kind);
        Assert.IsInstanceOfType<double>(fields["narrow"]);
        Assert.AreEqual(KqlLossReason.Narrowed, losses["narrow"]);
        Assert.IsNull(fields["bad"]);
        Assert.AreEqual(KqlLossReason.Unrepresentable, losses["bad"]);
        Assert.IsNull(fields["empty"]);
        Assert.IsFalse(losses.ContainsKey("empty"));
        Assert.IsFalse(fields.ContainsKey("missing"));
        Assert.AreEqual(input["undeclared"], fields["undeclared"]);
        Assert.AreEqual("42", input["bad"]);
        Assert.HasCount(2, losses);
    }
}
