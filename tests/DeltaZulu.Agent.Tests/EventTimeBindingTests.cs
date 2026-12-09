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

    // Experiment: qualify the narrow alias/conversion dependency surface using
    // bound column identities, not identifier spelling. This is not yet a
    // production expression admission policy.
    [TestMethod]
    [DataRow("Source | extend EventTime = TimeCreated | where EventId == 1", "TimeCreated")]
    [DataRow("Source | extend Intermediate = TimeCreated | extend EventTime = Intermediate", "TimeCreated")]
    [DataRow("Source | extend Intermediate = Message | extend EventTime = todatetime(Intermediate) | where EventId == 1", "Message")]
    [DataRow("Source | extend Intermediate = todatetime(Message) | project EventTime = Intermediate, EventId | where EventId == 1", "Message")]
    [DataRow("Source | extend EventTime = now() | where EventId == 1", null)]
    [DataRow("Source | extend Intermediate = now() | extend EventTime = Intermediate | where EventId == 1", null)]
    [DataRow("Source | extend EventTime = datetime(2024-01-01) | where EventId == 1", null)]
    [DataRow("Source | extend EventTime = todatetime('2024-01-01') | where EventId == 1", null)]
    [DataRow("Source | extend EventTime = todatetime(UnknownPayloadField) | where EventId == 1", null)]
    [DataRow("Source | extend EventTime = todatetime(_metadata) | where EventId == 1", null)]
    [DataRow("Source | extend EventTime = TimeCreated | where EventId == 1 | extend EventTime = now()", "TimeCreated")]
    public void BoundColumnDependenciesIdentifySourceOfTimestampAtCapture(string query, string? expected)
    {
        var schema = SchemaTextParser.Parse("Source", "WindowsEventLog.Native", "eventlog");
        var table = new TableSymbol("Source", "(" + string.Join(", ",
            schema.Fields.Select(field => field.Name + ":" + field.KqlType)) + ")").WithIsOpen(true);
        var code = KustoCode.ParseAndAnalyze(query, GlobalState.Default.WithDatabase(new DatabaseSymbol("agent", table)));
        var errors = code.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.IsEmpty(errors, string.Join("; ", errors.Select(e => e.Message)));
        var statement = (ExpressionStatement)((QueryBlock)code.Syntax).Statements[0].Element;
        var pipeline = new Stack<PipeExpression>();
        for (var expression = statement.Expression; expression is PipeExpression pipe; expression = pipe.Expression)
            pipeline.Push(pipe);
        var boundary = pipeline.FirstOrDefault(p => p.Operator is FilterOperator)?.Expression ?? statement.Expression;
        var column = ((TableSymbol)boundary.ResultType).Columns.Single(c => c.Name == "EventTime");
        Assert.AreEqual(ScalarTypes.DateTime, column.Type);

        // Only declared source fields are roots in this experiment.
        var roots = table.Columns.Where(c => c.Name is "TimeCreated" or "Message").ToHashSet();
        Assert.AreEqual(expected, SourceRoot(column, roots, new HashSet<ColumnSymbol>()));
    }

    private static string? SourceRoot(ColumnSymbol column, HashSet<ColumnSymbol> roots, HashSet<ColumnSymbol> visited)
    {
        if (!visited.Add(column))
            return null;
        if (roots.Contains(column))
            return column.Name;
        if (column.Source is NameReference alias && alias.ReferencedSymbol is ColumnSymbol source)
            return SourceRoot(source, roots, visited);
        if (column.Source is FunctionCallExpression call && call.Name.SimpleName == "todatetime" &&
            call.ArgumentList.Expressions.Count == 1 &&
            call.ArgumentList.Expressions[0].Element is NameReference argument &&
            argument.ReferencedSymbol is ColumnSymbol input)
            return SourceRoot(input, roots, visited);
        if (column.Source is null && column.OriginalColumns.Count == 1)
            return SourceRoot(column.OriginalColumns[0], roots, visited);
        return null;
    }
}
