using DeltaZulu.Agent.Filter.Kql;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class QueryFieldLineageTests
{
    [TestMethod]
    public void DirectAliasesAndFiltersPreserveLineage()
    {
        var lineage = QueryFieldLineage.Compile("Source | where x > 0 | project renamed = x, X, computed = x + 1", "Source");
        Assert.IsTrue(lineage.Supported);
        Assert.AreEqual("x", lineage.SourceFor("renamed"));
        Assert.AreEqual("X", lineage.SourceFor("X"));
        Assert.IsNull(lineage.SourceFor("computed"));
        Assert.IsNull(lineage.SourceFor("x"));
        CollectionAssert.AreEqual(new[] { "renamed" }, lineage.OutputsFor("x").ToArray());
    }

    [TestMethod]
    public void ExtendOverwritesDoNotInheritSourceLoss()
    {
        var lineage = QueryFieldLineage.Compile("Source | extend x = x + 1 | project x, y", "Source");
        Assert.IsTrue(lineage.Supported);
        Assert.IsNull(lineage.SourceFor("x"));
        Assert.AreEqual("y", lineage.SourceFor("y"));
    }

    [TestMethod]
    public void UnsupportedOperatorsDoNotClaimLineage()
    {
        var lineage = QueryFieldLineage.Compile("Source | summarize count()", "Source");
        Assert.IsFalse(lineage.Supported);
        Assert.IsNull(lineage.SourceFor("x"));
    }
}
