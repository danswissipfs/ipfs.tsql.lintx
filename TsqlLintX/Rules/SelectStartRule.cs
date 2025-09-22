using Microsoft.SqlServer.TransactSql.ScriptDom;
using TsqlLintX.Cli;

namespace TsqlLintX.Rules;

public sealed class SelectStarRule : TSqlFragmentVisitor, IRuleCollector
{
    private readonly string _level;
    private readonly List<(int line, int col, string msg)> _hits = new();
    public SelectStarRule(string level = "warning") => _level = level;

    public override void Visit(SelectStarExpression node)
    {
        // SelectStarExpression inherits TSqlFragment => StartLine/StartColumn available
        _hits.Add((node.StartLine, node.StartColumn,
            "Avoid SELECT *; list required columns explicitly."));
        base.Visit(node);
    }

    public IEnumerable<Finding> ToFindings(string file, ScriptDomConfig _)
        => _hits.Select(h => _level switch
        {
            "error" => Finding.Error("TSQL001_SelectStar", file, h.line, h.col, h.msg),
            "note" => Finding.Note("TSQL001_SelectStar", file, h.line, h.col, h.msg),
            _ => Finding.Warn("TSQL001_SelectStar", file, h.line, h.col, h.msg),
        });
}