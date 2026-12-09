using System.Reactive.Linq;
using System.Reactive.Subjects;
using DeltaZulu.Agent.Filter.Kql;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Observability;
using DeltaZulu.Pipeline.Core.Profiles;

namespace DeltaZulu.Agent.Tests;

/// <summary>Baseline production lifecycle before adding the EventTime capture hook.</summary>
[TestClass]
public sealed class EventTimeExecutorLifecycleTests
{
    [TestMethod]
    [DataRow("Source | extend Quotient = 42 / Denominator | extend EventTime = TimeCreated | where EventId == 1 | project EventTime, Quotient")]
    [DataRow("Source | extend EventTime = TimeCreated | where EventId == 1 | extend Quotient = 42 / Denominator | project EventTime, Quotient")]
    public void EvaluationFailureAndFilterDropRemainDistinctAcrossTimestampStages(string query)
    {
        using var executor = new ResourceKqlProfileExecutor();
        var failed = Event(1, 0, 1);
        var dropped = Event(2, 2, 2);
        var kept = Event(1, 2, 3);
        var inputs = new[] { failed, dropped, kept };
        var subscriptions = 0;
        var outputs = new List<ResourceOutputRecord>();
        var filtered = new List<SourceEvent>();
        var errors = new List<Exception>();
        var completions = 0;
        var source = Observable.Defer(() => {
            subscriptions++;
            return inputs.ToObservable();
        });

        using var subscription = executor.Execute(source, Profile(query), default, filtered.Add)
            .Subscribe(outputs.Add, errors.Add, () => completions++);

        Assert.AreEqual(1, subscriptions);
        Assert.AreEqual(1, completions);
        Assert.IsEmpty(errors);
        Assert.HasCount(2, outputs);
        Assert.HasCount(1, filtered);
        Assert.AreSame(dropped, filtered[0]);
        Assert.AreEqual("evaluation-error", outputs[0].QueryFailure);
        Assert.IsFalse(outputs[0].Event.ContainsKey("Quotient"));
        Assert.IsNull(outputs[1].QueryFailure);
        Assert.AreEqual(21L, outputs[1].Event["Quotient"]);
        Assert.AreEqual(kept.Fields["TimeCreated"], outputs[1].Event["EventTime"]);
        Assert.AreEqual("TimeCreated", outputs[1].DerivedFieldSources!["EventTime"]);
        AssertOriginalEvidence(failed, outputs[0]);
        AssertOriginalEvidence(kept, outputs[1]);
    }

    [TestMethod]
    [DataRow("complete")]
    [DataRow("error")]
    [DataRow("cancel")]
    public void TimestampPipelineTerminatesExactlyOnceAndReleasesSource(string termination)
    {
        using var executor = new ResourceKqlProfileExecutor();
        using var input = new Subject<SourceEvent>();
        using var cancellation = new CancellationTokenSource();
        var subscriptions = 0;
        var disposals = 0;
        var outputs = new List<ResourceOutputRecord>();
        var filtered = new List<SourceEvent>();
        var errors = new List<Exception>();
        var completions = 0;
        var source = Observable.Defer(() => {
            subscriptions++;
            return input.Finally(() => disposals++);
        });
        using var subscription = executor.Execute(source,
                Profile("Source | extend EventTime = TimeCreated | where EventId == 1 | project EventTime"),
                cancellation.Token, filtered.Add)
            .Subscribe(outputs.Add, errors.Add, () => completions++);
        var first = Event(1, 2, 1);
        input.OnNext(first);
        var sourceError = new InvalidOperationException("synthetic source termination");

        switch (termination)
        {
            case "complete":
                input.OnCompleted();
                break;
            case "error":
                input.OnError(sourceError);
                break;
            case "cancel":
                cancellation.Cancel();
                break;
            default:
                Assert.Fail("Unknown termination mode.");
                break;
        }

        // Competing terminal notifications and later input cannot create another result.
        cancellation.Cancel();
        input.OnNext(Event(1, 2, 2));
        input.OnNext(Event(2, 2, 3));
        input.OnCompleted();

        Assert.AreEqual(1, subscriptions);
        Assert.AreEqual(1, disposals);
        Assert.AreEqual(termination == "error" ? 0 : 1, completions);
        Assert.HasCount(termination == "error" ? 1 : 0, errors);
        if (termination == "error")
            Assert.AreSame(sourceError, errors[0]);
        Assert.HasCount(1, outputs);
        Assert.IsEmpty(filtered);
        Assert.AreEqual(first.Fields["TimeCreated"], outputs[0].Event["EventTime"]);
        AssertOriginalEvidence(first, outputs[0]);
    }

    private static ResourceProfile Profile(string query) => new() {
        Id = "eventtime.lifecycle",
        Version = "1.0.0",
        Input = new ResourceInputContract {
            Table = "Source",
            Schema = "EventId:int,Denominator:long,TimeCreated:datetime,RawEvent:string"
        },
        Filter = new ResourceFilter { Query = query }
    };

    private static SourceEvent Event(int eventId, long denominator, int sequence) => new(
        new ResourceMetadata {
            SourceType = "test", SourceName = "timestamp-lifecycle", RawPreserved = true,
            IngestedAt = new DateTimeOffset(2024, 3, 10, 0, 0, sequence, TimeSpan.Zero)
        },
        new Dictionary<string, object?> {
            ["EventId"] = eventId,
            ["Denominator"] = denominator,
            ["TimeCreated"] = new DateTime(2024, 3, 9, 0, 0, sequence, DateTimeKind.Utc),
            ["RawEvent"] = $"original evidence {sequence}"
        });

    private static void AssertOriginalEvidence(SourceEvent source, ResourceOutputRecord output)
    {
        Assert.AreEqual(source.Metadata.EventUid, output.AcquisitionId);
        Assert.AreEqual(source.Metadata.IngestedAt, output.Metadata["ingestedAt"]);
        Assert.AreEqual(LogTelemetryKey.FromSourceEvent(source), output.ObservationKey);
        Assert.AreEqual(source.Fields["RawEvent"], output.Event["RawEvent"]);
        Assert.AreEqual(source.Fields["TimeCreated"], output.Event["TimeCreated"]);
        Assert.AreEqual(source.Fields["Denominator"], output.Event["Denominator"]);
    }
}
