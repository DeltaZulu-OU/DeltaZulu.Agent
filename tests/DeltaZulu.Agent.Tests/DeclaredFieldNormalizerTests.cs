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
    [DataRow("EventId:long", "EventId", "int", "long")]
    [DataRow("RecordId:string", "RecordId", "long", "string")]
    [DataRow("TimeCreated:string", "TimeCreated", "datetime", "string")]
    public void Execute_RejectsConflictingNativeDeclarationBeforeSourceSubscription(
        string schema, string field, string nativeType, string receivingType)
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.native-schema-conflict",
            Resource = new ResourceDescriptor { Family = "eventlog" },
            Input = new ResourceInputContract { Table = "EventLog", Schema = schema },
            Filter = new ResourceFilter { Query = "EventLog" }
        };
        var subscribed = false;
        var source = Observable.Defer(() => {
            subscribed = true;
            return Observable.Return(new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
                ["EventId"] = 4624, ["RecordId"] = 42L
            }));
        });

        var exception = Assert.ThrowsExactly<KqlQueryExecutionException>(() =>
            executor.Execute(source, profile).Timeout(TimeSpan.FromSeconds(5)).ToList().Wait());
        Assert.IsFalse(subscribed);
        Assert.IsNotNull(exception.InnerException);
        Assert.Contains(field, exception.InnerException.Message);
        Assert.Contains(nativeType, exception.InnerException.Message);
        Assert.Contains(receivingType, exception.InnerException.Message);
    }

    [TestMethod]
    [DataRow("EventId:int32,custom:string")]
    [DataRow("custom:string")]
    [DataRow("")]
    public void Execute_ExplicitSchemaRetainsApplicableNativeDeclarations(string schema)
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.native-schema-extension",
            Resource = new ResourceDescriptor { Family = "eventlog" },
            Input = new ResourceInputContract { Table = "EventLog", Schema = schema },
            Filter = new ResourceFilter { Query = "EventLog" }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
            ["EventId"] = 4624, ["RecordId"] = 42, ["custom"] = "0042"
        });

        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        Assert.AreEqual(42L, result.Event["RecordId"]);
        Assert.AreEqual(4624, result.Event["EventId"]);
        Assert.AreEqual("0042", result.Event["custom"]);
        Assert.IsInstanceOfType<int>(source.Fields["RecordId"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Execute_ReceivingConflictRetainsOriginalEvidenceWithoutEvaluatingFilter(bool priorLoss)
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.receiving-conflict",
            Input = new ResourceInputContract { Table = "Source", Schema = "value:string" },
            Filter = new ResourceFilter { Query = "Source | where false" }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
            ["value"] = priorLoss ? null : 42L, ["RawEvent"] = "original evidence"
        }) {
            DeclaredFieldTypes = priorLoss ? null : new Dictionary<string, string> { ["value"] = "long" },
            ConversionLosses = priorLoss ? new Dictionary<string, ForwardConversionLoss> {
                ["value"] = new() { DeclaredType = "long", Reason = "Unrepresentable" }
            } : null
        };
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        Assert.AreEqual(source.Fields["value"], result.Event["value"]);
        Assert.AreEqual("original evidence", result.Event["RawEvent"]);
        Assert.AreEqual(source.Metadata.EventUid, result.Metadata["eventUid"]);
        Assert.AreEqual("schema-conflict", result.Metadata["queryDisposition"]);
        Assert.AreSame(source.ConversionLosses, result.ConversionLosses);
        Assert.HasCount(1, result.SchemaConflicts!);
        Assert.AreEqual(new ForwardSchemaConflict("value", "long", "string"), result.SchemaConflicts!.Single());
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(result)));
        Assert.AreEqual(source.Fields["value"], wire.Fields["value"]);
        Assert.AreEqual("original evidence", wire.Fields["RawEvent"]);
        Assert.AreSequenceEqual(result.SchemaConflicts, wire.SchemaConflicts!);
        if (!priorLoss)
            Assert.AreEqual("long", wire.DeclaredFieldTypes!["value"]);
        if (priorLoss)
            Assert.AreEqual(source.ConversionLosses!["value"], wire.ConversionLosses!["value"]);
        else
            Assert.IsNull(wire.ConversionLosses);
    }

    [TestMethod]
    public void Execute_CompatibleAndUndeclaredIncomingFieldsDoNotConflict()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.compatible",
            Input = new ResourceInputContract { Table = "Source", Schema = "value:long" },
            Filter = new ResourceFilter { Query = "Source | where value == 42" }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
            ["value"] = 42L, ["lexical"] = "0042"
        }) {
            DeclaredFieldTypes = new Dictionary<string, string> { ["value"] = "long", ["lexical"] = "string" }
        };
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        Assert.IsNull(result.SchemaConflicts);
        Assert.AreEqual(42L, result.Event["value"]);
        Assert.AreEqual("0042", result.Event["lexical"]);
        Assert.AreEqual("long", result.DeclaredFieldTypes!["value"]);
        Assert.AreEqual("string", result.DeclaredFieldTypes["lexical"]);
    }

    [TestMethod]
    public void Execute_DeclarationFollowsDirectAliasButNotComputedReplacement()
    {
        using var executor = new ResourceKqlProfileExecutor(interactive: true);
        var profile = new ResourceProfile {
            Id = "test.declaration-lineage",
            Input = new ResourceInputContract { Table = "Source", Schema = "value:long" },
            Filter = new ResourceFilter { Query = "Source | project alias = value, value = value + 1" }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> { ["value"] = 42L }) {
            DeclaredFieldTypes = new Dictionary<string, string> { ["value"] = "long" }
        };
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(result)));
        Assert.AreEqual(42L, wire.Fields["alias"]);
        Assert.AreEqual(43L, wire.Fields["value"]);
        Assert.HasCount(1, wire.DeclaredFieldTypes!);
        Assert.AreEqual("long", wire.DeclaredFieldTypes!["alias"]);
    }

    [TestMethod]
    public void Execute_PreviousNarrowingConflictPreservesRetainedCarrier()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.narrowed",
            Input = new ResourceInputContract { Table = "Source", Schema = "value:long" },
            Filter = new ResourceFilter { Query = "Source | where false" }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
            ["value"] = 9007199254740992d
        }) {
            ConversionLosses = new Dictionary<string, ForwardConversionLoss> {
                ["value"] = new() { DeclaredType = "real", Reason = "Narrowed" }
            }
        };
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(result)));
        Assert.AreEqual(9007199254740992d, wire.Fields["value"]);
        Assert.AreEqual(source.ConversionLosses!["value"], wire.ConversionLosses!["value"]);
        Assert.AreEqual(new ForwardSchemaConflict("value", "real", "long"), result.SchemaConflicts!.Single());
    }

    [TestMethod]
    public void Execute_ValidatesIncomingDeclarationWithoutReceivingDeclaration()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.incoming-only",
            Input = new ResourceInputContract { Table = "Source" },
            Filter = new ResourceFilter { Query = "Source" }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
            ["widened"] = 42, ["invalid"] = "42", ["RawEvent"] = "original evidence"
        }) {
            DeclaredFieldTypes = new Dictionary<string, string> { ["widened"] = "long", ["invalid"] = "long" }
        };
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(result)));
        Assert.AreEqual(42L, wire.Fields["widened"]);
        Assert.IsNull(wire.Fields["invalid"]);
        Assert.AreEqual("long", wire.DeclaredFieldTypes!["invalid"]);
        Assert.AreEqual("Unrepresentable", wire.ConversionLosses!["invalid"].Reason);
        Assert.AreEqual("original evidence", wire.Fields["RawEvent"]);
        Assert.AreEqual("42", source.Fields["invalid"]);
    }

    [TestMethod]
    public void Execute_SyslogNativeContractAppliesWithoutReceivingSchema()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var source = new DeltaZulu.Pipeline.Inputs.Syslog.LightweightSyslogParser()
            .Parse("<34>1 2026-07-01T10:00:00Z host app 0042 - - uid=0007", "syslog");
        var profile = new ResourceProfile {
            Id = "test.syslog-declarations",
            Input = new ResourceInputContract { Table = "Source" },
            Filter = new ResourceFilter { Query = "Source" }
        };
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(result)));
        Assert.AreEqual("string", wire.DeclaredFieldTypes!["ProcId"]);
        Assert.AreEqual("int", wire.DeclaredFieldTypes["ProcessId"]);
        Assert.AreEqual("datetime", wire.DeclaredFieldTypes["Timestamp"]);
        Assert.AreEqual("0042", wire.Fields["ProcId"]);
        Assert.AreEqual(42, wire.Fields["ProcessId"]);
        Assert.AreEqual(DateTimeKind.Utc, Assert.IsInstanceOfType<DateTime>(wire.Fields["Timestamp"]).Kind);
        var extracted = Assert.IsInstanceOfType<IReadOnlyDictionary<string, object?>>(wire.Fields["ExtractedData"]);
        Assert.AreEqual("0007", extracted["uid"]);
    }

    [TestMethod]
    public void Execute_AuditdDeclaresAdditionalRecordGroupsAsDynamic()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var assembler = new DeltaZulu.Pipeline.Inputs.Auditd.AuditdEventAssembler();
        var record = new DeltaZulu.Pipeline.Inputs.Auditd.AuditdRecordParser()
            .Parse("type=USER_AUTH msg=audit(1710000000.123:42): uid=1000");
        var source = assembler.Accept(record, flushImmediately: true)!;
        var profile = new ResourceProfile {
            Id = "test.auditd-declarations",
            Input = new ResourceInputContract { Table = "Source" },
            Filter = new ResourceFilter { Query = "Source" }
        };
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(result)));
        Assert.AreEqual("dynamic", wire.DeclaredFieldTypes!["USER_AUTH"]);
        Assert.AreEqual("string", wire.DeclaredFieldTypes["ID"]);
        Assert.AreEqual("dynamic", wire.DeclaredFieldTypes["RawEvent"]);
        Assert.AreEqual("1710000000.123:42", wire.Fields["ID"]);
    }

    [TestMethod]
    public void Execute_ProductionProjectionPreservesNativeEvidenceIdentityAndLineage()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.evidence", Input = new ResourceInputContract { Table = "Source", Schema = "value:long" },
            Filter = new ResourceFilter { Query = "Source | project alias = value, computed = value + 1" }
        };
        var source = new SourceEvent(new ResourceMetadata { RawPreserved = true }, new Dictionary<string, object?> {
            ["value"] = 42L, ["RawEvent"] = "<Event/>", ["RecordId"] = 7L
        }) { DeclaredFieldTypes = new Dictionary<string, string> { ["value"] = "long" } };
        var output = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(output)));
        Assert.AreEqual(source.Metadata.EventUid, wire.AcquisitionId);
        Assert.IsNotNull(wire.QueryResultId);
        Assert.AreNotEqual(wire.AcquisitionId, wire.QueryResultId);
        Assert.AreEqual(true, wire.RawPreserved);
        Assert.AreEqual("<Event/>", wire.Fields["RawEvent"]);
        Assert.AreEqual(7L, wire.Fields["RecordId"]);
        Assert.AreEqual(42L, wire.Fields["value"]);
        Assert.AreEqual("long", wire.DeclaredFieldTypes!["value"]);
        Assert.AreEqual("long", wire.DeclaredFieldTypes["alias"]);
        Assert.AreEqual("value", wire.DerivedFieldSources!["alias"]);
        Assert.IsNull(wire.DerivedFieldSources["computed"]);
    }

    [TestMethod]
    public void Execute_ProductionRejectsDeclaredReplacementBeforeSubscription()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.replacement", Input = new ResourceInputContract { Table = "Source", Schema = "value:long" },
            Filter = new ResourceFilter { Query = "Source | extend value = value + 1 | project value" }
        };
        var error = Assert.ThrowsExactly<KqlQueryExecutionException>(() => executor.ValidateProfile(profile));
        Assert.AreEqual(KqlQueryFailureStage.ProductionAdmission, error.Stage);
    }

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
        using var executor = new ResourceKqlProfileExecutor(interactive: true);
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
        using var executor = new ResourceKqlProfileExecutor(interactive: true);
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
    [DataRow("Source | where not(bad > 0)", false)]
    [DataRow("Source | where (bad > 0) or (narrow > 0)", true)]
    [DataRow("Source | where (bad > 0) or (narrow < 0)", false)]
    [DataRow("Source | where (bad > 0) and (narrow > 0)", false)]
    [DataRow("Source | where not((bad > 0) and (narrow < 0))", true)]
    [DataRow("Source | extend unknown = bad > 0 | project unknown | where isnull(unknown)", true)]
    [DataRow("Source | extend unknown = bad > 0 | project unknown | where not(unknown)", false)]
    [DataRow("Source | where bad in (0, 1)", false)]
    [DataRow("Source | where bad !in (0, 1)", true)]
    [DataRow("Source | where bad in (bad, 0)", false)]
    [DataRow("Source | where bad !in (bad, 0)", false)]
    [DataRow("Source | where 0 < narrow", true)]
    [DataRow("Source | where 0 >= narrow", false)]
    [DataRow("Source | where isnull(bad)", true)]
    [DataRow("Source | where isnotnull(bad)", false)]
    [DataRow("Source | where isnull(absent)", true)]
    [DataRow("Source | where isnotnull(absent)", false)]
    [DataRow("Source | where absent > 0", false)]
    [DataRow("Source | where bad == absent", false)]
    [DataRow("Source | where isnull(missingText)", false)]
    [DataRow("Source | where isempty(missingText)", true)]
    [DataRow("Source | where isnull(nullText)", false)]
    [DataRow("Source | where isempty(nullText)", true)]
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
                Schema = "bad:int,absent:long,blank:string,space:string,narrow:real,missingText:string,nullText:string"
            },
            Filter = new ResourceFilter { Query = query }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
            ["bad"] = "invalid", ["blank"] = "", ["space"] = " ", ["narrow"] = long.MaxValue, ["nullText"] = null
        });
        var rows = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait();
        Assert.HasCount(expectedMatch ? 1 : 0, rows);
    }

    [TestMethod]
    [DataRow("Source | where isnull(absent) and isempty(missingText)", "present", "nullText")]
    [DataRow("Source | project kept = present, empty = nullText, missingNumber = absent, missingString = missingText", "kept", "empty")]
    public void Execute_QueryDefaultsDoNotFabricateSourceFacts(string query, string presentName, string nullName)
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.query-defaults",
            Input = new ResourceInputContract {
                Table = "Source", Schema = "present:long,absent:long,missingText:string,nullText:string"
            },
            Filter = new ResourceFilter { Query = query }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
            ["present"] = 7L, ["nullText"] = null
        });
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        Assert.AreEqual(7L, result.Event[presentName]);
        Assert.IsTrue(result.Event.ContainsKey(nullName));
        Assert.IsNull(result.Event[nullName]);
        foreach (var name in new[] { "absent", "missingText", "missingNumber", "missingString" })
            Assert.IsFalse(result.Event.ContainsKey(name), name);
        Assert.HasCount(2, source.Fields);
    }

    [TestMethod]
    public void Execute_ComposedPredicateOutputPreservesNullWithoutSourceLoss()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.null-logic",
            Input = new ResourceInputContract { Table = "Source", Schema = "bad:int,good:long" },
            Filter = new ResourceFilter {
                Query = "Source | project bad, derived = not(bad > 0), match = (bad > 0) or (good > 0)"
            }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
            ["bad"] = "invalid", ["good"] = 42L
        });
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(result)));
        Assert.IsNull(wire.Fields["bad"]);
        Assert.IsNull(wire.Fields["derived"]);
        Assert.AreEqual(true, wire.Fields["match"]);
        Assert.HasCount(1, wire.ConversionLosses!);
        Assert.AreEqual("int", wire.ConversionLosses!["bad"].DeclaredType);
        Assert.IsFalse(wire.ConversionLosses!.ContainsKey("derived"));
    }

    [TestMethod]
    public void Execute_ArithmeticAndMembershipPreserveNumericCarriersThroughForward()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.numeric-carriers",
            Input = new ResourceInputContract {
                Table = "Source", Schema = "large:long,small:int,one:long,fraction:real"
            },
            Filter = new ResourceFilter {
                Query = "Source | where one !in (fraction) | extend next = large + small, quotient = one / 2, ratio = one / fraction | project large, next, quotient, ratio"
            }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
            ["large"] = 9007199254740992L, ["small"] = 1, ["one"] = 1L, ["fraction"] = 1.25d
        });
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(result)));
        Assert.AreEqual(9007199254740992L, wire.Fields["large"]);
        Assert.AreEqual(9007199254740993L, wire.Fields["next"]);
        Assert.AreEqual(0L, wire.Fields["quotient"]);
        Assert.AreEqual(0.8d, wire.Fields["ratio"]);
        Assert.HasCount(0, wire.ConversionLosses!);
    }

    [TestMethod]
    public void Execute_DecimalArithmeticAndMembershipPreservePrecisionThroughForward()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.decimal-carriers",
            Input = new ResourceInputContract {
                Table = "Source", Schema = "amount:decimal,cent:decimal,one:long,fraction:decimal"
            },
            Filter = new ResourceFilter {
                Query = "Source | where one !in (fraction) and one < fraction | extend total = amount + cent, half = cent / 2 | project amount, total, half"
            }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
            ["amount"] = 9007199254740992.01m, ["cent"] = 0.01m, ["one"] = 1L, ["fraction"] = 1.25m
        });
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(result)));
        Assert.AreEqual(9007199254740992.01m, wire.Fields["amount"]);
        Assert.AreEqual(9007199254740992.02m, wire.Fields["total"]);
        Assert.AreEqual(0.005m, wire.Fields["half"]);
        Assert.HasCount(0, wire.ConversionLosses!);
    }

    [TestMethod]
    public void Execute_ExceptionalRealCarriersSurviveNormalizationAndForward()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.exceptional-real",
            Input = new ResourceInputContract {
                Table = "Source", Schema = "nan:real,pos:real,neg:real,zero:real,one:real,minus:real"
            },
            Filter = new ResourceFilter {
                Query = "Source | project nan, pos, neg, computedNan = zero / zero, computedPos = one / zero, computedNeg = minus / zero"
            }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
            ["nan"] = double.NaN, ["pos"] = double.PositiveInfinity, ["neg"] = double.NegativeInfinity,
            ["zero"] = 0d, ["one"] = 1d, ["minus"] = -1d
        });
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(result)));
        foreach (var name in new[] { "nan", "computedNan" })
            Assert.IsTrue(double.IsNaN((double)wire.Fields[name]!), name);
        foreach (var name in new[] { "pos", "computedPos" })
            Assert.AreEqual(double.PositiveInfinity, wire.Fields[name], name);
        foreach (var name in new[] { "neg", "computedNeg" })
            Assert.AreEqual(double.NegativeInfinity, wire.Fields[name], name);
        Assert.HasCount(0, wire.ConversionLosses!);
    }

    [TestMethod]
    [DataRow(4624, null, true)]
    [DataRow(5156, null, false)]
    [DataRow(5156, 49152, true)]
    [DataRow(5156, 65535, true)]
    [DataRow(5156, 49151, false)]
    public void Execute_DeclaredRangeFilterRetainsOnlyMatchingEvidence(int eventId, int? port, bool expected)
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.numeric-range",
            Input = new ResourceInputContract { Table = "Source", Schema = "eventId:int,port:int" },
            Filter = new ResourceFilter {
                Query = "Source | where eventId != 5156 or port between (49152 .. 65535) | project eventId, port, matches = port between (49152 .. 65535)"
            }
        };
        var fields = new Dictionary<string, object?> { ["eventId"] = eventId };
        if (port.HasValue)
            fields.Add("port", port.Value);
        var source = new SourceEvent(new ResourceMetadata(), fields);
        var results = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait();
        Assert.HasCount(expected ? 1 : 0, results);
        if (!expected)
            return;
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(results.Single())));
        Assert.AreEqual(eventId, wire.Fields["eventId"]);
        Assert.AreEqual(port.HasValue, wire.Fields.ContainsKey("port"));
        if (port.HasValue)
            Assert.AreEqual(port.Value, wire.Fields["port"]);
        Assert.AreEqual(port.HasValue ? (object)true : null, wire.Fields["matches"]);
        Assert.HasCount(0, wire.ConversionLosses!);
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

    [TestMethod]
    [DataRow("5", false)]
    [DataRow("2", true)]
    public void Execute_WindowsSecurityLogonTypeUsesNativeNumericSemantics(string logonType, bool expectedMatch)
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.windows-security-logon",
            Input = new ResourceInputContract { Table = "EventLog", Schema = "WindowsEventLog.Native" },
            Filter = new ResourceFilter {
                Query = "EventLog | where not (EventId in (4624, 4625, 4634) and LogonType in (0, 5))"
            }
        };
        var xml = $"<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><EventData><Data Name='LogonType'>{logonType}</Data><Data Name='SubjectLogonId'>0x3e7</Data></EventData></Event>";
        var fields = new Dictionary<string, object?>(
            DeltaZulu.Pipeline.Inputs.Windows.WindowsEventLogInput.ExtractNamedEventData(xml), StringComparer.Ordinal) {
            ["EventId"] = 4624, ["RawEvent"] = xml
        };
        var source = new SourceEvent(new ResourceMetadata { SourceName = "Security" }, fields);
        var results = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait();
        Assert.HasCount(expectedMatch ? 1 : 0, results);
        if (expectedMatch)
        {
            Assert.AreEqual(xml, results.Single().Event["RawEvent"]);
            Assert.AreEqual("0x3e7", results.Single().Event["SubjectLogonId"]);
        }
    }


    [TestMethod]
    [DataRow(5156, "DestinationPort", "49152", true)]
    [DataRow(5156, "DestinationPort", "65535", true)]
    [DataRow(5156, "DestinationPort", "49151", false)]
    [DataRow(5156, "DestinationPort", "65536", false)]
    [DataRow(5156, "DestinationPort", "invalid", false)]
    [DataRow(5156, "DestinationPort", "", false)]
    [DataRow(5156, "DestPort", "49152", true)]
    [DataRow(5156, "Destination_Port", "49152", true)]
    [DataRow(5156, "Destination Port", "49152", true)]
    [DataRow(5156, "ApplicationPath", @"C:\Windows\System32\services.exe", true)]
    [DataRow(5156, null, null, false)]
    [DataRow(4624, null, null, true)]
    [DataRow(4662, null, null, true)]
    [DataRow(5157, null, null, false)]
    public void Execute_ShippedRpcProfileEvaluatesNativeXmlPayload(int eventId, string? name, string? value, bool expectedMatch)
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new YamlResourceProfileLoader().LoadFile(
            Path.Combine("profiles", "windows", "eventlog", "security-rpc-correlation.yaml"));
        profile.Enabled = true;
        var element = name is null ? string.Empty : $"<Data Name='{name}'>{value}</Data>";
        var xml = $"<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><EventData>{element}</EventData></Event>";
        var fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) {
            ["EventId"] = eventId, ["RawEvent"] = xml
        };
        var declarations = DeltaZulu.Pipeline.Inputs.Windows.WindowsEventLogInput.AddNamedEventData(fields, xml);
        var source = new SourceEvent(new ResourceMetadata { SourceName = "Security", RawPreserved = true }, fields) {
            DeclaredFieldTypes = declarations
        };
        var results = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait();
        Assert.HasCount(expectedMatch ? 1 : 0, results);
        if (!expectedMatch)
            return;
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(results.Single())));
        Assert.AreEqual(eventId, wire.Fields["EventId"]);
        Assert.AreEqual(xml, wire.Fields["RawEvent"]);
        if (name is not null)
            Assert.AreEqual(value, wire.Fields[name]);
    }

    [TestMethod]
    [DataRow("powershell-operational.yaml", 4104, true)]
    [DataRow("powershell-operational.yaml", 4103, false)]
    [DataRow("powershell-core-operational.yaml", 4104, true)]
    [DataRow("powershell-core-operational.yaml", 4103, false)]
    public void Execute_ShippedPowerShellProfileUsesNativeEventId(string file, int eventId, bool expectedMatch)
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new YamlResourceProfileLoader().LoadFile(
            Path.Combine("profiles", "windows", "eventlog", file));
        var source = new SourceEvent(new ResourceMetadata { SourceName = profile.Resource.Channel },
            new Dictionary<string, object?> {
                ["EventId"] = eventId, ["UserName"] = "S-1-5-21-1-2-3-1001",
                ["TargetLogonId"] = "0x1234", ["ScriptBlockText"] = "Get-Date",
                ["Path"] = @"C:\Temp\script.ps1", ["RawEvent"] = "<Event/>"
            });
        var results = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait();
        Assert.HasCount(expectedMatch ? 1 : 0, results);
        if (expectedMatch)
            Assert.AreEqual(eventId, results.Single().Event["EventId"]);
    }

    [TestMethod]
    public void Execute_XmlExtractionDeclaresLexicalFieldsAndPreservesEnvelope()
    {
        const string xml = "<Event><EventData><Data Name='EventId'>9</Data><Data Name='DestPort'>0042</Data><Data Name='Message'>test</Data></EventData></Event>";
        var fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) {
            ["EventId"] = 5156, ["RawEvent"] = xml
        };
        var declarations = DeltaZulu.Pipeline.Inputs.Windows.WindowsEventLogInput.AddNamedEventData(fields, xml);
        Assert.AreEqual(5156, fields["EventId"]);
        Assert.IsFalse(declarations.ContainsKey("EventId"));
        Assert.AreEqual("string", declarations["DestPort"]);
        Assert.AreEqual("string", declarations["DestinationPort"]);
        Assert.AreEqual("dynamic", declarations["EventData"]);
        Assert.AreEqual("0042", fields["DestinationPort"]);

        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.lexical-conflict",
            Resource = new ResourceDescriptor { Family = "eventlog" },
            Input = new ResourceInputContract { Table = "EventLog", Schema = "DestinationPort:int" },
            Filter = new ResourceFilter { Query = "EventLog | where false" }
        };
        var source = new SourceEvent(new ResourceMetadata(), fields) { DeclaredFieldTypes = declarations };
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        Assert.AreEqual(new ForwardSchemaConflict("DestinationPort", "string", "int"), result.SchemaConflicts!.Single());
        Assert.AreEqual("0042", result.Event["DestinationPort"]);
        Assert.AreEqual(xml, result.Event["RawEvent"]);
    }

    [TestMethod]
    public void Execute_UndeclaredWindowsPayloadPreservesLexicalValue()
    {
        using var executor = new ResourceKqlProfileExecutor();
        var profile = new ResourceProfile {
            Id = "test.windows-payload-carrier",
            Input = new ResourceInputContract { Table = "EventLog", Schema = "WindowsEventLog.Native" },
            Filter = new ResourceFilter { Query = "EventLog | where LogonType in (2, 5)" }
        };
        var source = new SourceEvent(new ResourceMetadata(), new Dictionary<string, object?> {
            ["EventId"] = 4624, ["LogonType"] = "2", ["SubjectLogonId"] = "0x3e7"
        });
        var result = executor.Execute(Observable.Return(source), profile)
            .Timeout(TimeSpan.FromSeconds(5)).ToList().Wait().Single();
        var wire = ForwardLogRecordCodec.Decode(ForwardLogRecordCodec.Encode(
            ResourceOutputRecordForwardMapper.ToForwardLogRecord(result)));
        Assert.AreEqual("2", wire.Fields["LogonType"]);
        Assert.AreEqual("0x3e7", wire.Fields["SubjectLogonId"]);
    }

}
