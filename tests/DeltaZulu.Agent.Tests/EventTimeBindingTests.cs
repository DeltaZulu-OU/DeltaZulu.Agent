using DeltaZulu.Agent.SchemaMetadata;
using Kusto.Language;
using Kusto.Language.Symbols;
using Kusto.Language.Syntax;

namespace DeltaZulu.Agent.Tests;

[TestClass]
public sealed class EventTimeBindingTests
{
    // Qualify the existing semantic model before adding mandatory admission
    // to production profiles. Open native tables permit provider payloads,
    // but an inferred field is not an authoritative datetime declaration.
    [TestMethod]
    [DataRow("Source | extend EventTime = TimeCreated | where EventId == 1", true)]
    [DataRow("Source | extend EventTime = TimeCreated | where EventId == 1 | project EventId", true)]
    [DataRow("Source | extend EventTime = todatetime(Message) | where EventId == 1", true)]
    [DataRow("Source | extend EventTime = Message | where EventId == 1", false)]
    [DataRow("Source | extend EventTime = UnknownPayloadField | where EventId == 1", false)]
    [DataRow("Source | where EventId == 1 | extend EventTime = TimeCreated", false)]
    [DataRow("Source | extend eventtime = TimeCreated | where EventId == 1", false)]
    [DataRow("Source | where EventId == 1", false)]
    [DataRow("Source | extend EventTime = TimeCreated | project EventId | where EventId == 1", false)]
    public void BinderExposesExactDatetimeAtFirstFilterBoundary(string query, bool expected)
    {
        var schema = SchemaTextParser.Parse("Source", "WindowsEventLog.Native", "eventlog");
        var table = new TableSymbol("Source", "(" + string.Join(", ",
            schema.Fields.Select(field => field.Name + ":" + field.KqlType)) + ")").WithIsOpen(true);
        var globals = GlobalState.Default.WithDatabase(new DatabaseSymbol("agent", table));
        var code = KustoCode.ParseAndAnalyze(query, globals);
        var errors = code.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.IsEmpty(errors, string.Join("; ", errors.Select(e => e.Message)));
        var statement = (ExpressionStatement)((QueryBlock)code.Syntax).Statements[0].Element;
        var pipeline = new Stack<PipeExpression>();
        for (var expression = statement.Expression; expression is PipeExpression pipe; expression = pipe.Expression)
            pipeline.Push(pipe);
        var firstFilter = pipeline.First(p => p.Operator is FilterOperator);
        var input = firstFilter.Expression.ResultType as TableSymbol;
        Assert.IsNotNull(input);
        Assert.AreEqual(expected, input.Columns.Any(c =>
            c.Name == "EventTime" && c.Type == ScalarTypes.DateTime));
    }
}
