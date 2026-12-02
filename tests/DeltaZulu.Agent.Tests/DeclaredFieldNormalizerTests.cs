using System.Reactive.Linq;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Profiles;
using DeltaZulu.Pipeline.Core.Delivery;
using DeltaZulu.Forward;
using DeltaZulu.Agent.Filter.Kql;
using DeltaZulu.Agent.SchemaMetadata;
using DeltaZulu.Kql;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class DeclaredFieldNormalizerTests
{
    [TestMethod]
    public void Execute_BareTablePreservesDeclaredConversionsAndLossesThroughForward()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.normalization",
            Input = new ResourceInputContract { Table = "Source", Schema = "good:long,bad:int,literal:string" },
            Filter = new ResourceFilter { Query = "Source" }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
            ["good"] = 42, ["bad"] = "42", ["literal"] = "0042"
        });
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(result)));
        Assert.AreEqual(42L, wire.Fields["good"]);
        Assert.AreEqual("0042", wire.Fields["literal"]);
        Assert.IsNull(wire.Fields["bad"]);
        Assert.AreEqual("Unrepresentable", wire.ConversionLosses!["bad"].Reason);
        Assert.AreEqual("int", wire.ConversionLosses["bad"].DeclaredType);
        Assert.AreEqual("42", source.Fields["bad"]);
    }

    [TestMethod]
    public void Execute_ProjectionPreservesOnlyDirectFieldProvenance()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.projection",
            Input = new ResourceInputContract { Table = "Source", Schema = "good:long,bad:int,literal:string" },
            Filter = new ResourceFilter { Query = "Source | where good > 0 | project renamed = bad, good, literal, computed = good + 1" }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
            ["good"] = 42, ["bad"] = "42", ["literal"] = "0042"
        });
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(result)));
        Assert.IsNull(wire.Fields["renamed"]);
        Assert.AreEqual("Unrepresentable", wire.ConversionLosses!["renamed"].Reason);
        Assert.AreEqual("int", wire.ConversionLosses["renamed"].DeclaredType);
        Assert.HasCount(1, wire.ConversionLosses);
        Assert.IsFalse(wire.Fields.ContainsKey("bad"));
        Assert.AreEqual(42L, wire.Fields["good"]);
        Assert.AreEqual("0042", wire.Fields["literal"]);
        Assert.AreEqual(43L, Convert.ToInt64(wire.Fields["computed"]));
    }

    [TestMethod]
    public void Execute_ProjectionDistinguishesExplicitNullFromEmptyStrings()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.null-projection",
            Input = new ResourceInputContract { Table = "Source", Schema = "empty:long,blank:string,bad:int" },
            Filter = new ResourceFilter { Query = "Source | project renamed = empty, blank, bad = \"\", computed = \"\"" }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
            ["empty"] = null, ["blank"] = "", ["bad"] = "invalid"
        });
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(result)));
        Assert.IsNull(wire.Fields["renamed"]);
        Assert.AreEqual("", wire.Fields["blank"]);
        Assert.AreEqual("", wire.Fields["bad"]);
        Assert.AreEqual("", wire.Fields["computed"]);
        Assert.IsFalse(wire.Fields.ContainsKey("empty"));
        Assert.IsNotNull(wire.ConversionLosses);
        Assert.HasCount(0, wire.ConversionLosses);
    }

    [TestMethod]
    [DataRow("Source | where isnull(bad)", true)]
    [DataRow("Source | where isnotnull(bad)", false)]
    [DataRow("Source | where isnull(absent)", true)]
    [DataRow("Source | where isnull(blank)", false)]
    [DataRow("Source | where isnotnull(blank)", true)]
    [DataRow("Source | where isnull(space)", false)]
    [DataRow("Source | where isnotnull(space)", true)]
    [DataRow("Source | where isempty(blank)", true)]
    [DataRow("Source | where isempty(space)", false)]
    [DataRow("Source | where isnull(narrow)", false)]
    [DataRow("Source | project alias = bad, blank | where isnotnull(blank) and isnull(alias)", true)]
    [DataRow("Source | extend alias = bad | project alias, blank | where isnotnull(blank) and isnull(alias)", true)]
    public void Execute_NullPredicatesRespectDeclaredScalarTypes(string query, bool expectedMatch)
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.null-predicates",
            Input = new ResourceInputContract {
                Table = "Source",
                Schema = "bad:int,absent:long,blank:string,space:string,narrow:real"
            },
            Filter = new ResourceFilter { Query = query }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
            ["bad"] = "invalid", ["blank"] = "", ["space"] = " ", ["narrow"] = long.MaxValue
        });
        var rows = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait();
        Assert.HasCount(expectedMatch ? 1 : 0, rows);
    }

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
