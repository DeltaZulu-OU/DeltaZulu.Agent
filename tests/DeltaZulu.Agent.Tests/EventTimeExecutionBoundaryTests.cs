using System.Reactive.Kql;
using System.Reactive.Linq;
using System.Reactive.Subjects;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class EventTimeExecutionBoundaryTests
{
    [TestMethod]
    public void ExistingObservableOperatorsCanCapturePreparedRowsBeforeFiltering()
    {
        using var rows = new Subject<IDictionary<string, object>>();
        var captures = new List<(int Id, object? EventTime)>();
        var outputs = new List<IDictionary<string, object>>();
        // Both stages use the existing RxKql compiler. The prefix is not
        // repeated by the suffix; this is one subscription to the source.
        var subscriptions = 0;
        var source = Observable.Defer(() => {
            subscriptions++;
            return rows;
        });
        using var subscription = source.KustoQuery("extend EventTime = todatetime(Message)")
            .Do(row => captures.Add(((int)row["EventId"], row["EventTime"])))
            .KustoQuery("where EventId == 1 | project EventId")
            .Subscribe(outputs.Add);
        rows.OnNext(new Dictionary<string, object> { ["EventId"] = 1, ["Message"] = "2024-03-09T12:11:12+02:00" });
        rows.OnNext(new Dictionary<string, object> { ["EventId"] = 2, ["Message"] = "2024-03-09T10:11:13Z" });
        rows.OnNext(new Dictionary<string, object> { ["EventId"] = 3, ["Message"] = "malformed" });
        rows.OnNext(new Dictionary<string, object> { ["EventId"] = 1, ["Message"] = "" });

        Assert.AreEqual(1, subscriptions);
        Assert.HasCount(4, captures);
        Assert.AreEqual((1, (object?)new DateTime(2024, 3, 9, 10, 11, 12, DateTimeKind.Utc)), captures[0]);
        Assert.AreEqual((2, (object?)new DateTime(2024, 3, 9, 10, 11, 13, DateTimeKind.Utc)), captures[1]);
        Assert.AreEqual((3, (object?)null), captures[2]);
        Assert.AreEqual((1, (object?)null), captures[3]);
        Assert.HasCount(2, outputs);
        Assert.IsTrue(outputs.All(row => (int)row["EventId"] == 1 && !row.ContainsKey("EventTime")));
    }
}
