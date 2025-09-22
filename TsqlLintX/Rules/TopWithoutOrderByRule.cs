using Microsoft.SqlServer.TransactSql.ScriptDom;
using TsqlLintX.Cli;

namespace TsqlLintX.Rules;

public sealed class TopWithoutOrderByRule : TSqlFragmentVisitor, IRuleCollector
{
    private readonly string _level;
    private readonly List<(int line, int col, string msg)> _hits = new();
    public TopWithoutOrderByRule(string level = "error") => _level = level;

    public override void Visit(SelectStatement node)
    {
        // Handle simple SELECT ... FROM ... cases
        if (node.QueryExpression is QuerySpecification qs)
        {
            var hasTop = qs.TopRowFilter is not null;
            var hasOrder = qs.OrderByClause is not null; // keep this; it's where ORDER BY lives for QuerySpecification

            if (hasTop && !hasOrder)
            {
                var line = qs.TopRowFilter!.StartLine;
                var col = qs.TopRowFilter!.StartColumn;
                _hits.Add((line, col, "SELECT TOP without ORDER BY is non-deterministic; add ORDER BY."));
            }
        }

        base.Visit(node);
    }

    public IEnumerable<Finding> ToFindings(string file, ScriptDomConfig _)
        => _hits.Select(h => _level switch
        {
            "warning" => Finding.Warn("TSQL003_TopNoOrder", file, h.line, h.col, h.msg),
            "note" => Finding.Note("TSQL003_TopNoOrder", file, h.line, h.col, h.msg),
            _ => Finding.Error("TSQL003_TopNoOrder", file, h.line, h.col, h.msg),
        });
}