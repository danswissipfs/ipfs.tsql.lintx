using System.CommandLine;
using TsqlLintX.Cli;

var root = new RootCommand("T-SQL linter (TSQLLint + ScriptDom) -> SARIF");

// If no args, default to a repo-wide scan that writes SARIF to CodeAnalysisLogs
if (args.Length == 0)
{
    args = new[] {
        "scan",
        "--paths", "**/*.sql",
        "--sarif-out", "CodeAnalysisLogs/tsql-lint.sarif"
    };
}

ScanCommand.Attach(root);     // existing
ScanAdoCommand.Attach(root);  // <-- required for 'scan

return await root.InvokeAsync(args);
