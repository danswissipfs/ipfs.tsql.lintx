using Microsoft.SqlServer.TransactSql.ScriptDom;
using TsqlLintX.Cli;

namespace TsqlLintX.Rules;

public sealed class LeadingWildcardLikeRule : TSqlFragmentVisitor, IRuleCollector
{
    private readonly string _level;
    private readonly List<(int line, int col, string msg)> _hits = new();
    public LeadingWildcardLikeRule(string level = "warning") => _level = level;

    public override void Visit(LikePredicate node)
    {
        if (node.SecondExpression is StringLiteral s && (s.Value ?? "").StartsWith("%", StringComparison.Ordinal))
            _hits.Add((s.StartLine, s.StartColumn, "Leading wildcard LIKE ('%...') often disables index seeks; consider full-text or specialized indexing."));
        base.Visit(node);
    }

    public IEnumerable<Finding> ToFindings(string file, ScriptDomConfig _)
        => _hits.Select(h => _level switch
        {
            "error" => Finding.Error("TSQL005_LeadingWildcardLike", file, h.line, h.col, h.msg),
            "note" => Finding.Note("TSQL005_LeadingWildcardLike", file, h.line, h.col, h.msg),
            _ => Finding.Warn("TSQL005_LeadingWildcardLike", file, h.line, h.col, h.msg),
        });
}
