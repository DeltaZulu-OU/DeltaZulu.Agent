using Kusto.Language;
using Kusto.Language.Symbols;
using Kusto.Language.Syntax;

namespace DeltaZulu.Agent.Filter.Kql;

/// <summary>Structural source dependency at the prepared-row boundary.
/// Neither a declaration nor successful binding proves source clock quality.</summary>
internal sealed record EventTimeBinding(string SourceField, bool UsesConversion)
{
    internal static EventTimeBinding FromBoundQuery(KustoCode code, TableSymbol source, DeclaredFieldNormalizer normalizer)
    {
        const string name = "EventTime";
        if (source.Columns.Any(column => column.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new NotSupportedException("EventTime conflicts with a declared source field.");

        var statement = (ExpressionStatement)((QueryBlock)code.Syntax).Statements[0].Element;
        var pipeline = new Stack<PipeExpression>();
        for (var expression = statement.Expression; expression is PipeExpression pipe; expression = pipe.Expression)
            pipeline.Push(pipe);

        // Only one explicit definition, even when a later definition would
        // produce the same value or follow a filter. Plain projection is not a write.
        var definitions = 0;
        foreach (var stage in pipeline)
        {
            var expressions = stage.Operator switch {
                ExtendOperator extend => extend.Expressions,
                ProjectOperator project => project.Expressions,
                _ => null
            };
            if (expressions is null)
                continue;
            foreach (var item in expressions)
            {
                if (item.Element is not SimpleNamedExpression named ||
                    !named.Name.SimpleName.Equals(name, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (named.Name.SimpleName != name || ++definitions != 1)
                    throw new NotSupportedException("EventTime requires one exact-case definition without redefinition.");
            }
        }

        var boundary = pipeline.FirstOrDefault(stage => stage.Operator is FilterOperator)?.Expression ?? statement.Expression;
        if (definitions != 1 || boundary.ResultType is not TableSymbol prepared ||
            prepared.Columns.SingleOrDefault(column => column.Name == name) is not { } timestamp ||
            timestamp.Type != ScalarTypes.DateTime)
            throw new NotSupportedException("EventTime must be a datetime defined at the prepared-row boundary.");

        var roots = source.Columns.Where(column => normalizer.IsEventTimeSourceCandidate(column.Name) &&
            (column.Type == ScalarTypes.DateTime || column.Type == ScalarTypes.String))
            .ToHashSet<ColumnSymbol>(ReferenceEqualityComparer.Instance);
        return Trace(timestamp, roots, new HashSet<ColumnSymbol>(ReferenceEqualityComparer.Instance))
            ?? throw new NotSupportedException("EventTime must depend on a declared source datetime or timestamp string.");
    }

    private static EventTimeBinding? Trace(ColumnSymbol column, HashSet<ColumnSymbol> roots, HashSet<ColumnSymbol> visited)
    {
        if (!visited.Add(column))
            return null;
        if (roots.Contains(column))
            return new EventTimeBinding(column.Name, false);
        if (column.Source is NameReference alias && alias.ReferencedSymbol is ColumnSymbol source)
            return Trace(source, roots, visited);
        if (column.Source is FunctionCallExpression call && call.Name.SimpleName == "todatetime" &&
            call.ArgumentList.Expressions.Count == 1 &&
            call.ArgumentList.Expressions[0].Element is NameReference argument &&
            argument.ReferencedSymbol is ColumnSymbol input)
        {
            var dependency = Trace(input, roots, visited);
            return dependency is null ? null : dependency with { UsesConversion = true };
        }
        if (column.Source is null && column.OriginalColumns.Count == 1)
            return Trace(column.OriginalColumns[0], roots, visited);
        return null;
    }
}
