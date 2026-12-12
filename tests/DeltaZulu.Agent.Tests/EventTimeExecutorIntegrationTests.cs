using System.Reactive.Linq;
using System.Reactive.Subjects;
using DeltaZulu.Agent.Filter.Kql;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Observability;
using DeltaZulu.Pipeline.Core.Profiles;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class EventTimeExecutorIntegrationTests
{
    [TestMethod]
    public void CaptureUsesOneProductionPipelineAndPreservesOriginalOccurrenceAcrossOutcomes()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var rows = new[] {
            Event(1, 0, 2, "2024-03-09T10:11:12Z"),
            Event(1, 2, 0, "2024-03-09T12:11:12+02:00"),
            Event(2, 2, 2, "2024-03-09T10:11:13Z"),
            Event(1, 2, 2, "malformed"),
            Event(1, 2, 2, ""),
            Event(1, 2, 2, "2024-03-09T10:11:14Z")
        };
        var captures = new List<(SourceEvent Source, EventTimeBinding Binding, DateTime? Time)>();
        var outputs = new List<ResourceOutputRecord>();
        var filtered = new List<SourceEvent>();
        var errors = new List<Exception>();
        var subscriptions = 0;
        var completions = 0;
        var input = Observable.Defer(() => {
            subscriptions++;
            return rows.ToObservable();
        });
        var profile = Profile("Source | extend Prepared = 42 / Before | extend EventTime = todatetime(Text) | where EventId == 1 | extend Quotient = 42 / After | project EventId");
        using var subscription = executor.ExecuteWithEventTime(input, profile, default, filtered.Add,
                (source, binding, time) => captures.Add((source, binding, time)))
            .Subscribe(outputs.Add, errors.Add, () => completions++);

        Assert.AreEqual(1, subscriptions);
        Assert.AreEqual(1, completions);
        Assert.IsEmpty(errors);
        Assert.HasCount(5, captures);
        for (var i = 0; i < captures.Count; i++)
        {
            Assert.AreSame(rows[i + 1], captures[i].Source);
            Assert.AreEqual("Text", captures[i].Binding.SourceField);
            Assert.IsTrue(captures[i].Binding.UsesConversion);
        }
        Assert.AreEqual(new DateTime(2024, 3, 9, 10, 11, 12, DateTimeKind.Utc), captures[0].Time);
        Assert.AreEqual(new DateTime(2024, 3, 9, 10, 11, 13, DateTimeKind.Utc), captures[1].Time);
        Assert.IsNull(captures[2].Time);
        Assert.IsNull(captures[3].Time);
        Assert.AreEqual(new DateTime(2024, 3, 9, 10, 11, 14, DateTimeKind.Utc), captures[4].Time);
        Assert.AreEqual(DateTimeKind.Utc, captures[4].Time!.Value.Kind);
        Assert.HasCount(1, filtered);
        Assert.AreSame(rows[2], filtered[0]);
        Assert.HasCount(5, outputs);
        Assert.AreEqual("evaluation-error", outputs[0].QueryFailure);
        Assert.AreEqual("evaluation-error", outputs[1].QueryFailure);
        Assert.IsTrue(outputs.Skip(2).All(output => output.QueryFailure is null));
        for (var i = 0; i < outputs.Count; i++)
        {
            var original = rows[i < 2 ? i : i + 1];
            Assert.AreEqual(original.Metadata.EventUid, outputs[i].AcquisitionId);
            Assert.AreEqual(original.Metadata.IngestedAt, outputs[i].Metadata["ingestedAt"]);
            Assert.AreEqual(LogTelemetryKey.FromSourceEvent(original), outputs[i].ObservationKey);
            Assert.AreEqual(original.Fields["Text"], outputs[i].Event["Text"]);
            Assert.IsFalse(outputs[i].Event.ContainsKey("EventTime"));
        }
    }

    [TestMethod]
    [DataRow("EventTime")]
    [DataRow("eventtime")]
    public void SourceCollisionRetainsEvidenceWithoutObservation(string field)
    {
        using var executor = new ResourceKqlProfileExecutor();
        var input = Event(1, 2, 2, "2024-03-09T10:11:12Z");
        var fields = input.Fields.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        fields.Add(field, "original collision");
        input = input with { Fields = fields };
        var captures = 0;
        var filtered = 0;
        var output = executor.ExecuteWithEventTime(Observable.Return(input),
            Profile("Source | extend EventTime = todatetime(Text)"), default, _ => filtered++,
            (_, _, _) => captures++).ToList().Wait().Single();

        Assert.AreEqual(0, captures);
        Assert.AreEqual(0, filtered);
        Assert.AreEqual("output-collision", output.QueryFailure);
        Assert.AreEqual("original collision", output.Event[field]);
        Assert.AreEqual(input.Metadata.EventUid, output.AcquisitionId);
    }

    [TestMethod]
    public void InvalidBindingDoesNotSubscribeToSource()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var subscriptions = 0;
        var source = Observable.Defer(() => {
            subscriptions++;
            return Observable.Empty<SourceEvent>();
        });
        var error = Assert.ThrowsExactly<KqlQueryExecutionException>(() =>
            executor.ExecuteWithEventTime(source, Profile("Source | where EventId == 1"), default, null,
                (_, _, _) => Assert.Fail("Unexpected capture")).ToList().Wait());
        Assert.AreEqual(KqlQueryFailureStage.ProductionAdmission, error.Stage);
        Assert.AreEqual(0, subscriptions);
    }

    [TestMethod]
    public void CancellationAndReplacementSubscriptionDoNotShareCaptureState()
    {
        using var executor = new ResourceKqlProfileExecutor();
        using var source = new Subject<SourceEvent>();
        using var cancellation = new CancellationTokenSource();
        var firstCaptures = new List<(SourceEvent Source, DateTime? Time)>();
        var secondCaptures = new List<(SourceEvent Source, DateTime? Time)>();
        var firstOutputs = new List<ResourceOutputRecord>();
        var secondOutputs = new List<ResourceOutputRecord>();
        var completions = 0;
        var disposals = 0;
        using var first = executor.ExecuteWithEventTime(source.Finally(() => disposals++),
            Profile("Source | extend EventTime = todatetime(Text) | where EventId == 1"), cancellation.Token,
            null, (original, _, time) => firstCaptures.Add((original, time)))
            .Subscribe(firstOutputs.Add, () => completions++);
        var original = Event(1, 2, 2, "2024-03-09T10:11:12Z");
        source.OnNext(original);
        cancellation.Cancel();

        using var second = executor.ExecuteWithEventTime(source,
            Profile("Source | extend EventTime = todatetime(Text)"), default,
            null, (original, _, time) => secondCaptures.Add((original, time)))
            .Subscribe(secondOutputs.Add, () => completions++);
        var replacement = Event(1, 2, 2, "malformed");
        source.OnNext(replacement);
        source.OnCompleted();
        Assert.AreEqual(2, completions);
        Assert.AreEqual(1, disposals);
        Assert.HasCount(1, firstCaptures);
        Assert.HasCount(1, secondCaptures);
        Assert.AreSame(original, firstCaptures[0].Source);
        Assert.AreSame(replacement, secondCaptures[0].Source);
        Assert.IsNotNull(firstCaptures[0].Time);
        Assert.IsNull(secondCaptures[0].Time);
        Assert.HasCount(1, firstOutputs);
        Assert.HasCount(1, secondOutputs);
        Assert.AreEqual(replacement.Metadata.EventUid, secondOutputs[0].AcquisitionId);
    }

    private static ResourceProfile Profile(string query) => new() {
        Id = "eventtime.integration",
        Version = "1.0.0",
        Input = new ResourceInputContract {
            Table = "Source", Schema = "EventId:int,Before:long,After:long,Text:string"
        },
        Filter = new ResourceFilter { Query = query }
    };

    private static SourceEvent Event(int id, long before, long after, string text) => new(
        new ResourceMetadata { SourceType = "test", SourceName = "capture", RawPreserved = true },
        new Dictionary<string, object?> {
            ["EventId"] = id, ["Before"] = before, ["After"] = after, ["Text"] = text
        });
}
