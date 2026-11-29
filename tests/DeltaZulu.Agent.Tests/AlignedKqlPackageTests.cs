using DeltaZulu.Kql;
using Kusto.Language.Symbols;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class AlignedKqlPackageTests
{
    [TestMethod]
    public void PackedScalarContractUsesHostKustoSymbols()
    {
        ScalarSymbol symbol = KqlTypes.FromName("long")!;
        Assert.AreSame(ScalarTypes.Long, symbol);
        Assert.AreEqual(typeof(long), KqlTypes.ClrCarrier(symbol));
        Assert.AreEqual(10, KqlTypes.All.Count);
        Assert.IsTrue(KqlTypes.TryNormalize(42L, symbol, out var value, out var reason));
        Assert.AreEqual(KqlLossReason.None, reason);
    }
}
