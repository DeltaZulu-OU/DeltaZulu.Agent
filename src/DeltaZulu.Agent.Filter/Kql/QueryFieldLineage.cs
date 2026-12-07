using Kusto.Language;
using Kusto.Language.Syntax;

namespace DeltaZulu.Agent.Filter.Kql;

/// <summary>Conservative, row-local lineage for the supported stateless query subset.
/// Unknown operators invalidate lineage; a computed expression is never a direct alias.
/// </summary>
public sealed class QueryFieldLineage
{
    private readonly Dictionary<string, string?> _columns = new(StringComparer.Ordinal);
    private readonly HashSet<string> _nonIdentityWrites = new(StringComparer.Ordinal);
    internal IReadOnlySet<string> NonIdentityWrites => _nonIdentityWrites;
    private bool _identity = true;
    private bool _supported = true;

    public bool Supported => _supported;
    public string? SourceFor(string output) => !_supported ? null
        : _columns.TryGetValue(output, out var source) ? source : _identity ? output : null;

    public static QueryFieldLineage Compile(string query, string table) =>
        Compile(KustoCode.Parse(query), table);

    internal static QueryFieldLineage Compile(KustoCode code, string table)
    {
        var result = new QueryFieldLineage();
        if (code.GetDiagnostics().Any() || code.Syntax is not QueryBlock block ||
            block.Statements.Count != 1 ||
            block.Statements[0].Element is not ExpressionStatement statement ||
            !result.Visit(statement.Expression, table))
        {
            result._supported = false;
        }
        return result;
    }

    private bool Visit(Expression expression, string table)
    {
        if (expression is NameReference name)
            return string.Equals(name.SimpleName, table, StringComparison.Ordinal);

        if (expression is not PipeExpression pipe || !Visit(pipe.Expression, table))
            return false;

        switch (pipe.Operator)
        {
            case FilterOperator:
                return true;
            case ProjectOperator project:
                return Apply(project.Expressions, replace: true);
            case ExtendOperator extend:
                return Apply(extend.Expressions, replace: false);
            default:
                return false;
        }
    }

    private bool Apply(SyntaxList<SeparatedElement<Expression>> expressions, bool replace)
    {
        var next = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var item in expressions)
        {
            switch (item.Element)
            {
                case NameReference name when replace:
                    if (!next.TryAdd(name.SimpleName, SourceFor(name.SimpleName)))
                        return false;
                    break;
                case SimpleNamedExpression named:
                    if (!next.TryAdd(named.Name.SimpleName,
                        named.Expression is NameReference reference ? SourceFor(reference.SimpleName) : null))
                        return false;
                    break;
                default:
                    return false;
            }
        }

        if (replace)
        {
            _columns.Clear();
            _identity = false;
        }
        foreach (var pair in next)
        {
            _columns[pair.Key] = pair.Value;
            if (!string.Equals(pair.Key, pair.Value, StringComparison.Ordinal))
                _nonIdentityWrites.Add(pair.Key);
        }
        return true;
    }

    public IEnumerable<string> OutputsFor(string source)
    {
        if (!_supported) yield break;
        if (_identity && !_columns.ContainsKey(source))
            yield return source;
        foreach (var pair in _columns)
            if (string.Equals(pair.Value, source, StringComparison.Ordinal))
                yield return pair.Key;
    }
}
