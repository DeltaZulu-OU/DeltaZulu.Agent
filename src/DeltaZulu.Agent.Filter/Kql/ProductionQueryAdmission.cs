using Kusto.Language;
using Kusto.Language.Symbols;
using Kusto.Language.Syntax;

namespace DeltaZulu.Agent.Filter.Kql;

/// <summary>Admits only the qualified row-local query shape. Binding and operand
/// conformance are separate from syntactic admission.</summary>
internal static class ProductionQueryAdmission
{
    private static readonly HashSet<string> Functions = new(StringComparer.OrdinalIgnoreCase) {
        "not", "isnull", "isnotnull", "isempty", "isnotempty",
        "tostring", "toint", "trim", "iff", "strcat_array"
    };

    internal static QueryFieldLineage Compile(string query, string table, DeclaredFieldNormalizer normalizer)
    {
        return Compile(KustoCode.Parse(query), table, normalizer, allowTimestampConversion: false);
    }

    // Candidate only: production activation and mandatory migration are separate gates.
    internal static EventTimeBinding CompileEventTime(string query, string table, DeclaredFieldNormalizer normalizer) =>
        CompileEventTime(query, table, normalizer, out _);

    internal static EventTimeBinding CompileEventTime(string query, string table, DeclaredFieldNormalizer normalizer,
        out QueryFieldLineage lineage)
    {
        var source = normalizer.CreateBindingTable(table);
        var code = KustoCode.ParseAndAnalyze(query, GlobalState.Default.WithDatabase(new DatabaseSymbol("agent", source)));
        lineage = Compile(code, table, normalizer, allowTimestampConversion: true);
        return EventTimeBinding.FromBoundQuery(code, source, normalizer);
    }

    private static QueryFieldLineage Compile(KustoCode code, string table, DeclaredFieldNormalizer normalizer,
        bool allowTimestampConversion)
    {
        var lineage = QueryFieldLineage.Compile(code, table);
        if (!lineage.Supported)
            throw new NotSupportedException("Production profiles require one source table and qualified where, project or extend stages with explicit row-local lineage.");

        foreach (var name in lineage.NonIdentityWrites)
            if (normalizer.IsDeclared(name) ||
                name.Equals("_metadata", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("enrichment", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("source", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException($"Production queries cannot replace authoritative or reserved field '{name}'.");

        // A nested tabular expression is not part of the outer row-local pipeline.
        var block = (QueryBlock)code.Syntax;
        var statement = (ExpressionStatement)block.Statements[0].Element;
        var stages = new HashSet<QueryOperator>();
        for (var expression = statement.Expression; expression is PipeExpression pipe; expression = pipe.Expression)
            stages.Add(pipe.Operator);
        if (code.Syntax.GetDescendants<QueryOperator>().Any(op => !stages.Contains(op)))
            throw new NotSupportedException("Nested tabular operations are not supported in production profiles.");

        foreach (var call in code.Syntax.GetDescendants<FunctionCallExpression>())
            if (!Functions.Contains(call.Name.SimpleName) &&
                !(allowTimestampConversion && call.Name.SimpleName == "todatetime"))
                throw new NotSupportedException($"Scalar function '{call.Name.SimpleName}' is not qualified for production profiles.");

        return lineage;
    }
}
