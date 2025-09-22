using System.CommandLine;
using System.CommandLine.Invocation;
using System.Text;
using TsqlLintX.Services;

namespace TsqlLintX.Cli;

public static class ScanAdoCommand
{
    public static void Attach(RootCommand root)
    {
        var cmd = new Command("scan-ado", "Enumerate ADO repos, fetch *.sql, then run the same scan.");
        var org = new Option<string>("--org", "ADO org name (e.g., imperialpfs) OR full collection URI.");
        var project = new Option<string>("--project", "ADO project name") { IsRequired = true };
        var branch = new Option<string>("--branch", () => "", "Branch name (e.g., main). If empty, uses repo default.");
        var tokenEnv = new Option<string>("--token-env", () => "", "Name of env var holding a PAT (e.g., ADO_PAT). Optional in pipelines.");
        var includeRepos = new Option<string[]>("--repos", () => Array.Empty<string>(), "Restrict to these repo names (optional).");
        var sarifOut = new Option<string>("--sarif-out", () => Path.Combine(Directory.GetCurrentDirectory(), "CodeAnalysisLogs", "tsql-lint.sarif"), "SARIF output path");
        var tsqllintCfg = new Option<string>("--tsqllint-config", () => Path.Combine(AppContext.BaseDirectory, "config", ".tsqllintrc"), "TSQLLint config");
        var scriptdomCfg = new Option<string>("--scriptdom-config", () => Path.Combine(AppContext.BaseDirectory, "config", "tsqllintx.json"), "ScriptDom rule config");
        var modeZip = new Option<bool>("--repo-zip", () => false, "Use $format=zip per repo to fetch content (fewer REST calls).");

        cmd.AddOption(org); cmd.AddOption(project); cmd.AddOption(branch); cmd.AddOption(tokenEnv);
        cmd.AddOption(includeRepos); cmd.AddOption(sarifOut);
        cmd.AddOption(tsqllintCfg); cmd.AddOption(scriptdomCfg); cmd.AddOption(modeZip);

        cmd.SetHandler(async (InvocationContext ctx) =>
        {
            // 1) Read option values from the parse result
            var orgVal = ctx.ParseResult.GetValueForOption(org) ?? "";
            var projectVal = ctx.ParseResult.GetValueForOption(project) ?? "";
            var branchVal = ctx.ParseResult.GetValueForOption(branch) ?? "";
            var tokenEnvVal = ctx.ParseResult.GetValueForOption(tokenEnv) ?? "";
            var reposVal = ctx.ParseResult.GetValueForOption(includeRepos) ?? Array.Empty<string>();
            var sarifOutVal = ctx.ParseResult.GetValueForOption(sarifOut) ?? Path.Combine(Directory.GetCurrentDirectory(), "CodeAnalysisLogs", "tsql-lint.sarif");
            var tsCfgVal = ctx.ParseResult.GetValueForOption(tsqllintCfg) ?? Path.Combine(AppContext.BaseDirectory, "config", ".tsqllintrc");
            var sdCfgVal = ctx.ParseResult.GetValueForOption(scriptdomCfg) ?? Path.Combine(AppContext.BaseDirectory, "config", "tsqllintx.json");
            var repoZipVal = ctx.ParseResult.GetValueForOption(modeZip);

            // 2) Auth: bearer (pipeline) or PAT (local)
            string? bearer = Environment.GetEnvironmentVariable("SYSTEM_ACCESSTOKEN");
            string? pat = !string.IsNullOrWhiteSpace(tokenEnvVal) ? Environment.GetEnvironmentVariable(tokenEnvVal) : null;

            if (string.IsNullOrWhiteSpace(bearer) && string.IsNullOrWhiteSpace(pat))
            {
                Console.WriteLine("No auth found. Set SYSTEM_ACCESSTOKEN (pipeline) or a PAT via --token-env.");
                ctx.ExitCode = 1;
                return;
            }

            var client = new Services.AdoGitClient(orgVal, projectVal, bearerToken: bearer, patToken: pat);

            // 3) Enumerate repos
            var allRepos = await client.ListRepositoriesAsync();
            var selected = (reposVal.Length > 0)
                ? allRepos.Where(r => reposVal.Contains(r.name, StringComparer.OrdinalIgnoreCase)).ToList()
                : allRepos;

            if (selected.Count == 0)
            {
                Console.WriteLine("No repositories matched selection.");
                Directory.CreateDirectory(Path.GetDirectoryName(sarifOutVal)!);
                await File.WriteAllTextAsync(sarifOutVal, SarifWriter.Minimal());
                return;
            }

            // 4) Temp workspace
            var workRoot = Path.Combine(Path.GetTempPath(), $"tsql-lintx-{Guid.NewGuid():N}");
            Directory.CreateDirectory(workRoot);
            var fetchedPaths = new List<string>();

            try
            {
                foreach (var repo in selected)
                {
                    var repoBranch = string.IsNullOrWhiteSpace(branchVal) ? TrimRefsHeads(repo.defaultBranch) : branchVal;
                    var repoDir = Path.Combine(workRoot, Sanitize(repo.name));
                    Directory.CreateDirectory(repoDir);

                    if (repoZipVal)
                    {
                        var files = await client.DownloadRepoAsZipAndExtractSqlAsync(repo.id, repoBranch, repoDir);
                        fetchedPaths.AddRange(files);
                    }
                    else
                    {
                        var sqlItems = await client.ListSqlItemsAsync(repo.id, repoBranch);
                        foreach (var it in sqlItems)
                        {
                            string localPath = Path.Combine(repoDir, it.path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                            Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
                            var content = await client.GetItemContentAsync(repo.id, it.path, repoBranch);
                            await File.WriteAllTextAsync(localPath, content, Encoding.UTF8);
                            fetchedPaths.Add(localPath);
                        }
                    }
                }

                if (fetchedPaths.Count == 0)
                {
                    Console.WriteLine("No .sql files found.");
                    Directory.CreateDirectory(Path.GetDirectoryName(sarifOutVal)!);
                    await File.WriteAllTextAsync(sarifOutVal, SarifWriter.Minimal());
                    return;
                }

                // 5) Call your existing scan pipeline over the temp workspace
                var rootGlob = $"{workRoot.Replace('\\', '/')}/**/*.sql";
                await ScanCommand.RunAsync(new[] { rootGlob }, tsCfgVal, sdCfgVal, sarifOutVal,
                                           postPrSummary: AzurePipelines.IsPr(), teamsWebhook: "",
                                           ct: default);
            }
            finally
            {
                try { Directory.Delete(workRoot, recursive: true); } catch { /* ignore */ }
            }
        });

        root.AddCommand(cmd);
    }

    private static string TrimRefsHeads(string? s)
        => string.IsNullOrWhiteSpace(s) ? "main" :
           (s!.StartsWith("refs/heads/", StringComparison.OrdinalIgnoreCase) ? s.Substring("refs/heads/".Length) : s);

    private static string Sanitize(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name;
    }
}
