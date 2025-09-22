using Microsoft.SqlServer.TransactSql.ScriptDom;
using System;
using System.CommandLine;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TsqlLintX.Cli;

public static class ScanCommand
{
    public static void Attach(RootCommand root)
    {
        var cmd = new Command("scan", "Run T-SQL lint (TSQLLint + ScriptDom) and emit SARIF");

        var paths = new Option<string[]>(
            name: "--paths",
            description: "Files, folders, or globs (e.g. **/*.sql)",
            getDefaultValue: () => Array.Empty<string>())
        { Arity = ArgumentArity.ZeroOrMore, AllowMultipleArgumentsPerToken = true };

        var tsqllintConfig = new Option<string>(
            name: "--tsqllint-config",
            description: "Path to .tsqllintrc",
            getDefaultValue: () => Path.Combine(AppContext.BaseDirectory, "config", ".tsqllintrc"));

        var scriptdomConfig = new Option<string>(
            name: "--scriptdom-config",
            description: "Path to tsqllintx.json",
            getDefaultValue: () => Path.Combine(AppContext.BaseDirectory, "config", "tsqllintx.json"));

        var sarifOut = new Option<string>(
            name: "--sarif-out",
            description: "SARIF output path",
            getDefaultValue: () => Path.Combine(Directory.GetCurrentDirectory(), "CodeAnalysisLogs", "tsql-lint.sarif"));

        var postPr = new Option<bool>(
            name: "--post-pr",
            description: "Post PR summary comment (Azure Pipelines only)",
            getDefaultValue: () => false);

        var teamsWebhook = new Option<string>(
            name: "--teams-webhook",
            description: "Teams Workflows webhook (Adaptive Card summary). Leave blank to skip.",
            getDefaultValue: () => string.Empty);

        cmd.AddOption(paths);
        cmd.AddOption(tsqllintConfig);
        cmd.AddOption(scriptdomConfig);
        cmd.AddOption(sarifOut);
        cmd.AddOption(postPr);
        cmd.AddOption(teamsWebhook);

        cmd.SetHandler(async (ctx) =>
        {
            var p = ctx.ParseResult.GetValueForOption(paths)!;
            var tsCfg = ctx.ParseResult.GetValueForOption(tsqllintConfig)!;
            var sdCfg = ctx.ParseResult.GetValueForOption(scriptdomConfig)!;
            var sarif = ctx.ParseResult.GetValueForOption(sarifOut)!;
            var doPr = ctx.ParseResult.GetValueForOption(postPr);
            var webhook = ctx.ParseResult.GetValueForOption(teamsWebhook)!;

            var exit = await RunAsync(p, tsCfg, sdCfg, sarif, doPr, webhook, ctx.GetCancellationToken());
            ctx.ExitCode = exit;
        });

        root.AddCommand(cmd);
    }

    public static async Task<int> RunAsync(
        string[] inputPaths,
        string tsqllintConfigPath,
        string scriptDomConfigPath,
        string sarifOutPath,
        bool postPrSummary,
        string teamsWebhook,
        CancellationToken ct)
    {
        var files = FileResolver.ResolveSqlFiles(inputPaths);
        Directory.CreateDirectory(Path.GetDirectoryName(sarifOutPath)!);

        if (files.Count == 0)
        {
            await File.WriteAllTextAsync(sarifOutPath, SarifWriter.Minimal(), ct);
            return 0;
        }

        // Load ScriptDom rule config
        var cfg = await ScriptDomConfig.LoadAsync(scriptDomConfigPath, ct);
        files = files.Where(f => !FileResolver.IsExcluded(cfg.Exclusions, f)).ToList();

        // In ScanCommand.RunAsync, before running TSQLLint:
        List<Finding> tsLint;
        try
        {
            tsLint = await TsqlLintRunner.RunAsync(files, tsqllintConfigPath, ct);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Console.WriteLine("[WARN] tsqllint not found on PATH; continuing with ScriptDom rules only.");
            tsLint = new List<Finding>();
        }

        // Run ScriptDom AST rules
        var sdFindings = new List<Finding>();
        var parser = new TSql150Parser(initialQuotedIdentifiers: cfg.Parser.QuotedIdentifiers);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var text = await File.ReadAllTextAsync(file, ct);
            using var sr = new StringReader(text);
            var fragment = parser.Parse(sr, out var parseErrors);
            if (parseErrors?.Count > 0)
            {
                sdFindings.AddRange(parseErrors.Select(e => Finding.Error("PARSE", file, e.Line, e.Column, $"Parse error: {e.Message}")));
                continue;
            }

            var visitors = RuleFactory.BuildVisitors(cfg);
            foreach (var v in visitors) fragment.Accept(v);
            foreach (var v in visitors)
                if (v is IRuleCollector rc) sdFindings.AddRange(rc.ToFindings(file, cfg));
        }

        var all = tsLint.Concat(sdFindings).ToList();
        var sarif = SarifWriter.Build("TsqlLintX", all);
        await File.WriteAllTextAsync(sarifOutPath, sarif, Encoding.UTF8, ct);

        if (postPrSummary && AzurePipelines.IsPr())
        {
            var (e, w) = CountLevels(all);
            var md = $"**T‑SQL Lint Summary**\n- Errors: **{e}**, Warnings: **{w}**\n\nSee **Scans** tab for full results (SARIF).";
            try { await AzurePipelines.PostPrCommentAsync(md, ct); } catch { /* swallow */ }
        }

        if (!string.IsNullOrWhiteSpace(teamsWebhook))
        {
            var (e, w) = CountLevels(all);
            try { await TeamsPoster.PostSummaryCardAsync(teamsWebhook, e, w, ct); } catch { /* swallow */ }
        }

        return all.Any(f => f.Level == "error") ? 1 : 0;
    }

    private static (int errors, int warnings) CountLevels(IEnumerable<Finding> f)
        => (f.Count(x => x.Level == "error"), f.Count(x => x.Level == "warning"));
}

// ----------------------- Model & config -----------------------
public sealed record Finding
{
    public string RuleId { get; init; } = "";
    public string Level { get; init; } = "warning"; // error|warning|note
    public string File { get; init; } = "";
    public int Line { get; init; }
    public int Column { get; init; }
    public string Message { get; init; } = "";

    public static Finding Error(string id, string file, int line, int col, string msg)
        => new() { RuleId = id, Level = "error", File = file, Line = line, Column = col, Message = msg };
    public static Finding Warn(string id, string file, int line, int col, string msg)
        => new() { RuleId = id, Level = "warning", File = file, Line = line, Column = col, Message = msg };
    public static Finding Note(string id, string file, int line, int col, string msg)
        => new() { RuleId = id, Level = "note", File = file, Line = line, Column = col, Message = msg };
}

public interface IRuleCollector
{
    IEnumerable<Finding> ToFindings(string file, ScriptDomConfig cfg);
}

public sealed record RuleConfig(bool Enabled, string Severity);
public sealed record ParserConfig(bool QuotedIdentifiers);

public sealed class ScriptDomConfig
{
    public Dictionary<string, RuleConfig> Rules { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Exclusions { get; init; } = new();
    public ParserConfig Parser { get; init; } = new(true);

    public static async Task<ScriptDomConfig> LoadAsync(string path, CancellationToken ct)
    {
        if (File.Exists(path))
        {
            var json = await File.ReadAllTextAsync(path, ct);
            var obj = JsonSerializer.Deserialize<ScriptDomConfig>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            if (obj != null) return obj;
        }
        // Defaults
        return new ScriptDomConfig
        {
            Rules = new Dictionary<string, RuleConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["TSQL001_SelectStar"] = new(true, "warning"),
                ["TSQL002_NoLock"] = new(true, "error"),
                ["TSQL003_TopNoOrder"] = new(true, "error"),
                ["TSQL004_FunctionPredicate"] = new(true, "warning"),
                ["TSQL005_LeadingWildcardLike"] = new(false, "warning")
            },
            Exclusions = new(),
            Parser = new ParserConfig(true)
        };
    }
}

// ----------------------- Rule factory -----------------------
public static class RuleFactory
{
    public static List<TSqlFragmentVisitor> BuildVisitors(ScriptDomConfig cfg)
    {
        var v = new List<TSqlFragmentVisitor>();
        if (cfg.Rules.TryGetValue("TSQL001_SelectStar", out var r1) && r1.Enabled) v.Add(new TsqlLintX.Rules.SelectStarRule(r1.Severity));
        if (cfg.Rules.TryGetValue("TSQL002_NoLock", out var r2) && r2.Enabled) v.Add(new TsqlLintX.Rules.NoLockRule(r2.Severity));
        if (cfg.Rules.TryGetValue("TSQL003_TopNoOrder", out var r3) && r3.Enabled) v.Add(new TsqlLintX.Rules.TopWithoutOrderByRule(r3.Severity));
        if (cfg.Rules.TryGetValue("TSQL004_FunctionPredicate", out var r4) && r4.Enabled) v.Add(new TsqlLintX.Rules.FunctionInPredicateRule(r4.Severity));
        if (cfg.Rules.TryGetValue("TSQL005_LeadingWildcardLike", out var r5) && r5.Enabled) v.Add(new TsqlLintX.Rules.LeadingWildcardLikeRule(r5.Severity));
        return v;
    }
}

// ----------------------- TSQLLint runner -----------------------
public static class TsqlLintRunner
{
    public static async Task<List<Finding>> RunAsync(List<string> files, string configPath, CancellationToken ct)
    {
        var list = new List<Finding>();
        if (files.Count == 0) return list;

        string args = $"{string.Join(' ', files.Select(Quote))}";
        if (File.Exists(configPath)) args += $" --config \"{configPath}\"";

        var psi = new ProcessStartInfo
        {
            FileName = "tsqllint",
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var p = Process.Start(psi)!;
        var stdout = await p.StandardOutput.ReadToEndAsync(ct);
        var stderr = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);

        // Example line: path\file.sql: line 42, column 10, select-star, error, Avoid SELECT *
        var rx = new Regex(@"^(?<file>[^:]+):\s*line\s*(?<line>\d+),\s*column\s*(?<col>\d+),\s*(?<rule>[^,]+),\s*(?<sev>\w+),\s*(?<msg>.+)$",
                           RegexOptions.IgnoreCase | RegexOptions.Multiline);
        foreach (Match m in rx.Matches(stdout))
        {
            list.Add(new Finding
            {
                RuleId = "TSQLLINT-" + m.Groups["rule"].Value.Trim(),
                Level = MapSeverity(m.Groups["sev"].Value.Trim()),
                File = Path.GetFullPath(m.Groups["file"].Value.Trim()),
                Line = SafeInt(m.Groups["line"].Value),
                Column = SafeInt(m.Groups["col"].Value),
                Message = m.Groups["msg"].Value.Trim()
            });
        }

        // If non-zero and we couldn't parse anything, surface stderr
        if (p.ExitCode != 0 && list.Count == 0 && !string.IsNullOrWhiteSpace(stderr))
            list.Add(Finding.Error("TSQLLINT", "(tool)", 0, 0, stderr.Trim()));

        return list;

        static string Quote(string s) => s.Contains(' ') ? $"\"{s}\"" : s;
        static int SafeInt(string s) => int.TryParse(s, out var v) ? v : 0;
        static string MapSeverity(string s)
            => s.Equals("error", StringComparison.OrdinalIgnoreCase) ? "error"
             : s.Equals("warning", StringComparison.OrdinalIgnoreCase) ? "warning" : "note";
    }
}

// ----------------------- File resolver -----------------------
public static class FileResolver
{
    public static List<string> ResolveSqlFiles(string[] inputs)
    {
        if (inputs == null || inputs.Length == 0)
            return Directory.EnumerateFiles(Directory.GetCurrentDirectory(), "*.sql", SearchOption.AllDirectories).ToList();

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var input in inputs)
        {
            if (string.IsNullOrWhiteSpace(input)) continue;
            var path = input.Trim().Replace("\\", "/");
            var hasGlob = path.Contains('*') || path.Contains('?');

            if (hasGlob)
            {
                foreach (var f in Directory.EnumerateFiles(Directory.GetCurrentDirectory(), "*.*", SearchOption.AllDirectories))
                {
                    var norm = f.Replace("\\", "/");
                    if (Regex.IsMatch(norm, GlobToRegex(path), RegexOptions.IgnoreCase) && norm.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
                        files.Add(Path.GetFullPath(f));
                }
                continue;
            }

            if (Directory.Exists(path))
            {
                foreach (var f in Directory.EnumerateFiles(path, "*.sql", SearchOption.AllDirectories))
                    files.Add(Path.GetFullPath(f));
                continue;
            }

            if (File.Exists(path) && path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
                files.Add(Path.GetFullPath(path));
        }
        return files.ToList();
    }

    public static bool IsExcluded(List<string> patterns, string file)
    {
        if (patterns == null || patterns.Count == 0) return false;
        var normalized = file.Replace('\\', '/');
        return patterns.Any(p => Regex.IsMatch(normalized, GlobToRegex(p), RegexOptions.IgnoreCase));
    }

    private static string GlobToRegex(string glob)
    {
        var g = glob.Replace("\\", "/");
        var sb = new StringBuilder("^");
        for (int i = 0; i < g.Length; i++)
        {
            var c = g[i];
            switch (c)
            {
                case '*':
                    if (i + 1 < g.Length && g[i + 1] == '*') { sb.Append(".*"); i++; }
                    else sb.Append("[^/]*");
                    break;
                case '?': sb.Append('.'); break;
                case '.': sb.Append("\\."); break;
                case '/': sb.Append("/"); break;
                default:
                    if ("+()^$.{}!|[]\\".Contains(c)) sb.Append('\\').Append(c);
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append("$");
        return sb.ToString();
    }
}

// ----------------------- SARIF writer -----------------------
public static class SarifWriter
{
    public static string Minimal()
        => JsonSerializer.Serialize(new
        {
            version = "2.1.0",
            runs = new object[] { new { tool = new { driver = new { name = "TsqlLintX" } }, results = Array.Empty<object>() } }
        }, new JsonSerializerOptions { WriteIndented = true });

    public static string Build(string toolName, IEnumerable<Finding> findings)
    {
        var results = findings.Select(f => new
        {
            ruleId = f.RuleId,
            level = f.Level,
            message = new { text = f.Message },
            locations = new[] {
                new {
                    physicalLocation = new {
                        artifactLocation = new { uri = f.File.Replace('\\','/') },
                        region = new { startLine = f.Line, startColumn = f.Column }
                    }
                }
            }
        });

        var sarif = new
        {
            version = "2.1.0",
            runs = new object[]
            {
                new {
                    tool = new { driver = new { name = toolName } },
                    results = results
                }
            }
        };
        return JsonSerializer.Serialize(sarif, new JsonSerializerOptions { WriteIndented = true });
        // SARIF is the OASIS standard; ADO Scans/Code Scanning recognize it. [5](https://learn.microsoft.com/en-us/dotnet/core/deploying/trimming/trim-self-contained)
    }
}

// ----------------------- Azure DevOps PR comment -----------------------
public static class AzurePipelines
{
    public static bool IsPr()
        => !string.IsNullOrEmpty(Env("SYSTEM_TEAMFOUNDATIONCOLLECTIONURI")) &&
           !string.IsNullOrEmpty(Env("SYSTEM_PULLREQUEST_PULLREQUESTID"));

    public static async Task PostPrCommentAsync(string markdown, CancellationToken ct)
    {
        var org = Env("SYSTEM_TEAMFOUNDATIONCOLLECTIONURI");
        var proj = Env("SYSTEM_TEAMPROJECT");
        var repo = Env("BUILD_REPOSITORY_ID");
        var prId = Env("SYSTEM_PULLREQUEST_PULLREQUESTID");
        var token = Env("SYSTEM_ACCESSTOKEN");
        if (string.IsNullOrEmpty(org) || string.IsNullOrEmpty(prId) || string.IsNullOrEmpty(token))
            throw new InvalidOperationException("Missing Azure Pipelines PR env vars.");

        var body = JsonSerializer.Serialize(new
        {
            comments = new[] { new { parentCommentId = 0, content = markdown, commentType = 1 } },
            status = "Active"
        });

        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var url = $"{org}{proj}/_apis/git/repositories/{repo}/pullRequests/{prId}/threads?api-version=7.1";
        var resp = await http.PostAsync(url, new StringContent(body, Encoding.UTF8, "application/json"), ct);
        resp.EnsureSuccessStatusCode();
        // ADO PR thread comments API. [10](https://docs.azure.cn/en-us/container-apps/jobs)
    }

    private static string Env(string n) => Environment.GetEnvironmentVariable(n) ?? "";
}

// ----------------------- Teams poster -----------------------
public static class TeamsPoster
{
    public static async Task PostSummaryCardAsync(string webhook, int errors, int warnings, CancellationToken ct)
    {
        // Build Adaptive Card using JsonObject/JsonArray so we can set "$schema"
        JsonObject card = new()
        {
            ["type"] = "AdaptiveCard",
            ["version"] = "1.4",
            ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
            ["body"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "TextBlock",
                    ["text"] = "T‑SQL Lint Results",
                    ["size"] = "Large",
                    ["weight"] = "Bolder"
                },
                new JsonObject
                {
                    ["type"] = "FactSet",
                    ["facts"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["title"] = "Build",
                            ["value"] = Environment.GetEnvironmentVariable("BUILD_BUILDNUMBER") ?? ""
                        },
                        new JsonObject
                        {
                            ["title"] = "Branch",
                            ["value"] = Environment.GetEnvironmentVariable("BUILD_SOURCEBRANCH") ?? ""
                        },
                        new JsonObject { ["title"] = "Errors",   ["value"] = errors.ToString()   },
                        new JsonObject { ["title"] = "Warnings", ["value"] = warnings.ToString() }
                    }
                }
            }
        };

        // Serialize and POST
        using var http = new HttpClient();
        var json = card.ToJsonString(new JsonSerializerOptions
        {
            // Relax escaping to avoid over‑escaping in Teams cards (optional)
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false
        });

        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var resp = await http.PostAsync(webhook, content, ct);
        resp.EnsureSuccessStatusCode();
    }
}