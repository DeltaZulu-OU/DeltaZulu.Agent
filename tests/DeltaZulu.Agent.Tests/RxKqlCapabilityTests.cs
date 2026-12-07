using System.Reactive.Linq;
using DeltaZulu.Agent.Filter.Kql;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Profiles;

namespace DeltaZulu.Agent.Tests;

/// <summary>
/// Executable compatibility contract for the pinned Microsoft.Rx.Kql package.
/// Keep each test feature-oriented; this is deliberately not an Agent operator deny list.
/// </summary>
[TestClass]
public sealed class RxKqlCapabilityTests
{
    [TestMethod]
    [DataRow("Source", "Value")]
    [DataRow("Source | where Value == 2 and Label has \"ok\"", "Value")]
    [DataRow("Source | extend Twice = Value * 2", "Twice")]
    [DataRow("Source | project Value, Label", "Label")]
    [DataRow("Source | project Renamed = Value", "Renamed")]
    public void RxKqlSupported_SourceFilteringExtensionAndProjection_Execute(string query, string expectedField)
    {
        var rows = Execute(query);

        Assert.HasCount(1, rows);
        Assert.IsTrue(rows[0].Event.ContainsKey(expectedField), $"Expected '{expectedField}' in the Rx.Kql output.");
    }

    [TestMethod]
    [DataRow("Source | summarize Total = count()")]
    [DataRow("Source | union Source")]
    [DataRow("Source | join (Source) on Value")]
    public void UnsupportedByPinnedEngine_ReportsRxKqlParsingFailure(string query)
    {
        var failure = Assert.ThrowsExactly<KqlQueryExecutionException>(() => Execute(query));

        Assert.AreEqual(KqlQueryFailureStage.RxKqlParsing, failure.Stage);
        Assert.AreEqual(query, failure.OriginalQuery);
        Assert.AreEqual(query, failure.NormalizedQuery);
    }

    [TestMethod]
    public void AgentCompatibleShims_ExecuteAgainstThePinnedEngine()
    {
        var rows = Execute("EventLog | where Value notin (1) and Label has_any (\"ok\", \"other\") | extend Present = isnotempty(Label)", "EventLog");

        Assert.HasCount(1, rows);
        Assert.IsTrue((bool?)rows[0].Event["Present"]);
    }

    [TestMethod]
    public void QueryResultProvenance_DistinguishesSourceShapedExtendedAndProjectedOutputs()
    {
        var sourceShapedRows = Execute("Source | where Value == 2");
        Assert.HasCount(1, sourceShapedRows);
        var sourceShaped = sourceShapedRows[0];
        Assert.IsTrue((bool?)sourceShaped.Metadata["rawPreserved"]);
        Assert.AreEqual(ResourceOutputRecord.SourceShapedQueryResult, sourceShaped.Metadata[ResourceOutputRecord.QueryResultShapeMetadataKey]);
        Assert.IsEmpty((string[])sourceShaped.Metadata[ResourceOutputRecord.QueryDerivedFieldsMetadataKey]!);

        var extendedRows = Execute("Source | extend Twice = Value * 2");
        Assert.HasCount(1, extendedRows);
        var extended = extendedRows[0];
        Assert.AreEqual(ResourceOutputRecord.DerivedProjectedQueryResult, extended.Metadata[ResourceOutputRecord.QueryResultShapeMetadataKey]);
        Assert.Contains("Twice", (string[])extended.Metadata[ResourceOutputRecord.QueryDerivedFieldsMetadataKey]!);

        var projectedRows = Execute("Source | project Renamed = Value");
        Assert.HasCount(1, projectedRows);
        var projected = projectedRows[0];
        Assert.AreEqual(ResourceOutputRecord.DerivedProjectedQueryResult, projected.Metadata[ResourceOutputRecord.QueryResultShapeMetadataKey]);
        Assert.Contains("Renamed", (string[])projected.Metadata[ResourceOutputRecord.QueryDerivedFieldsMetadataKey]!);
    }

    [TestMethod]
    public void QueryFailureDiagnostics_IdentifyProfileStageAndStructuredQueryText()
    {
        const string query = "Source | union Source";
        var failure = Assert.ThrowsExactly<KqlQueryExecutionException>(() => Execute(query, profileId: "profiles.capability.diagnostic"));

        Assert.AreEqual("profiles.capability.diagnostic", failure.ProfileId);
        Assert.AreEqual(KqlQueryFailureStage.RxKqlParsing, failure.Stage);
        Assert.AreEqual(query, failure.OriginalQuery);
        Assert.AreEqual(query, failure.NormalizedQuery);
        Assert.Contains("profiles.capability.diagnostic", failure.Message);
        Assert.IsFalse(failure.Message.Contains(query, StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("Source | summarize count()")]
    [DataRow("Source | take 1")]
    [DataRow("Source | limit 1")]
    [DataRow("Source | join (Source) on Value")]
    [DataRow("Source | union Source")]
    [DataRow("Source | sort by Value")]
    [DataRow("Source | project-away Label")]
    [DataRow("Source | extend Now = now()")]
    [DataRow("Source | extend Name = getprocessname(Value)")]
    [DataRow("Other | where Value == 2")]
    public void ProductionAdmissionRejectsUnqualifiedQueryBeforeSourceSubscription(string query)
    {
        using var executor = new ResourceKqlProfileExecutor();
        var subscribed = false;
        var input = Observable.Defer(() => {
            subscribed = true;
            return Observable.Empty<SourceEvent>();
        });
        var profile = new ResourceProfile {
            Id = "production.admission",
            Input = new ResourceInputContract { Table = "Source" },
            Filter = new ResourceFilter { Query = query }
        };
        var error = Assert.ThrowsExactly<KqlQueryExecutionException>(() =>
            executor.Execute(input, profile).ToList().Wait());
        Assert.AreEqual(KqlQueryFailureStage.ProductionAdmission, error.Stage);
        Assert.IsFalse(subscribed);
    }

    [TestMethod]
    public void ProductionAdmissionAcceptsAllShippedProfileSyntaxAndLineage()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var files = Directory.EnumerateFiles("profiles", "*.yaml", SearchOption.AllDirectories).ToArray();
        Assert.IsTrue(files.Length >= 104);
        var errors = new List<string>();
        foreach (var file in files)
        {
            var profile = new YamlResourceProfileLoader().LoadFile(file);
            profile.Enabled = true;
            try { executor.ValidateProfile(profile); }
            catch (Exception ex) { errors.Add($"{file}: {ex.GetBaseException().Message}"); }
        }
        Assert.IsEmpty(errors, string.Join(Environment.NewLine, errors));
    }

    private static IList<ResourceOutputRecord> Execute(string query, string table = "Source", string profileId = "rxkql.capability")
    {
        using var executor = new ResourceKqlProfileExecutor(interactive: true);
        var profile = new ResourceProfile {
            Id = profileId,
            Version = "1.0.0",
            Input = new ResourceInputContract { Table = table },
            Filter = new ResourceFilter { Query = query }
        };
        var source = new SourceEvent(
            new ResourceMetadata { SourceName = "capability", RawPreserved = true },
            new Dictionary<string, object?> { ["Value"] = 2, ["Label"] = "ok" });

        return executor.Execute(Observable.Return(source), profile).ToList().Wait();
    }
}
