using Microsoft.SqlServer.TransactSql.ScriptDom;
using TsqlLintX.Cli;

namespace TsqlLintX.Rules;

public sealed class NoLockRule : TSqlFragmentVisitor, IRuleCollector
{
    private readonly string _level;
    private readonly List<(int line, int col, string msg)> _hits = new();
    public NoLockRule(string level = "error") => _level = level;

    public override void Visit(TableHint node)
    {
        if (node.HintKind is TableHintKind.NoLock or TableHintKind.ReadUncommitted)
            _hits.Add((node.StartLine, node.StartColumn, "Avoid NOLOCK/READUNCOMMITTED due to dirty reads."));
    }

    public IEnumerable<Finding> ToFindings(string file, ScriptDomConfig _)
        => _hits.Select(h => _level switch
        {
            "warning" => Finding.Warn("TSQL002_NoLock", file, h.line, h.col, h.msg),
            "note" => Finding.Note("TSQL002_NoLock", file, h.line, h.col, h.msg),
            _ => Finding.Error("TSQL002_NoLock", file, h.line, h.col, h.msg),
        });
}
