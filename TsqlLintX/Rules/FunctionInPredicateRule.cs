using Microsoft.SqlServer.TransactSql.ScriptDom;
using TsqlLintX.Cli;

namespace TsqlLintX.Rules;


public sealed class FunctionInPredicateRule : TSqlFragmentVisitor, IRuleCollector
{
    private readonly string _level;
    private readonly List<(int line, int col, string msg)> _hits = new();
    public FunctionInPredicateRule(string level = "warning") => _level = level;

    public override void Visit(BooleanComparisonExpression node)
    {
        if (node.FirstExpression is FunctionCall || node.SecondExpression is FunctionCall)
            _hits.Add((node.StartLine, node.StartColumn, "Avoid functions on columns in predicates; prefer SARGable forms."));
        base.Visit(node);
    }

    public override void Visit(LikePredicate node)
    {
        if (node.FirstExpression is FunctionCall || node.SecondExpression is FunctionCall)
            _hits.Add((node.StartLine, node.StartColumn, "Avoid functions in LIKE predicates; may prevent index seeks."));
        base.Visit(node);
    }

    public override void Visit(InPredicate node)
    {
        if (node.Expression is FunctionCall)
            _hits.Add((node.StartLine, node.StartColumn, "Avoid functions in IN predicates; consider computed columns or precomputed values."));
        base.Visit(node);
    }

    public IEnumerable<Finding> ToFindings(string file, ScriptDomConfig _)
        => _hits.Select(h => _level switch
        {
            "error" => Finding.Error("TSQL004_FunctionPredicate", file, h.line, h.col, h.msg),
            "note" => Finding.Note("TSQL004_FunctionPredicate", file, h.line, h.col, h.msg),
            _ => Finding.Warn("TSQL004_FunctionPredicate", file, h.line, h.col, h.msg),
        });
}
