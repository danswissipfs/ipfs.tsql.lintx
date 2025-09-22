// File: TsqlLintX/Services/AdoGitClient.cs
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace TsqlLintX.Services;

/// <summary>Lightweight Azure DevOps Git REST client.</summary>
public sealed class AdoGitClient
{
    private readonly HttpClient _http = new();
    private readonly string _orgBase;     // https://dev.azure.com/{organization}
    private readonly string _project;
    private readonly string _api = "7.1"; // API version we target

    public AdoGitClient(string orgOrUri, string project, string? bearerToken = null, string? patToken = null)
    {
        // Accept either "imperialpfs" or full "https://dev.azure.com/imperialpfs"
        _orgBase = orgOrUri.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? orgOrUri.TrimEnd('/')
            : $"https://dev.azure.com/{orgOrUri}";
        _project = project;

        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }
        else if (!string.IsNullOrWhiteSpace(patToken))
        {
            var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($":{patToken}"));
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", basic);
        }
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    // ---------- Models ----------
    public sealed record RepoDto(string id, string name, string? defaultBranch);
    public sealed record ItemDto(string path, bool isFolder);

    // ---------- Repositories - List (GET .../git/repositories) ----------
    public async Task<List<RepoDto>> ListRepositoriesAsync()
    {
        var url = $"{_orgBase}/{_project}/_apis/git/repositories?api-version={_api}";
        // Repos List returns 'defaultBranch' we can use when --branch is not provided. [1](https://learn.microsoft.com/en-us/rest/api/azure/devops/git/repositories/list?view=azure-devops-rest-7.1)
        var json = await GetStringAsync(url);
        using var doc = JsonDocument.Parse(json);
        var list = new List<RepoDto>();
        foreach (var v in doc.RootElement.GetProperty("value").EnumerateArray())
        {
            list.Add(new RepoDto(
                v.GetProperty("id").GetString()!,
                v.GetProperty("name").GetString()!,
                v.TryGetProperty("defaultBranch", out var db) ? db.GetString() : null
            ));
        }
        return list;
    }

    // ---------- Items - List (recursion full) ----------
    public async Task<List<ItemDto>> ListSqlItemsAsync(string repoId, string branch)
    {
        // List items recursively and filter client-side to *.sql. [2](https://learn.microsoft.com/en-us/rest/api/azure/devops/git/items/list?view=azure-devops-rest-7.1)
        var url = $"{_orgBase}/{_project}/_apis/git/repositories/{repoId}/items" +
                  $"?recursionLevel=full&includeContentMetadata=true" +
                  $"&versionDescriptor.versionType=branch&versionDescriptor.version={Uri.EscapeDataString(branch)}" +
                  $"&api-version={_api}";
        var json = await GetStringAsync(url);
        using var doc = JsonDocument.Parse(json);

        var items = new List<ItemDto>();
        foreach (var v in doc.RootElement.GetProperty("value").EnumerateArray())
        {
            var isFolder = v.TryGetProperty("isFolder", out var f) && f.GetBoolean();
            var path = v.GetProperty("path").GetString() ?? "";
            if (!isFolder && path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            {
                items.Add(new ItemDto(path, false));
            }
        }
        return items;
    }

    // ---------- Items - Get (includeContent=true) ----------
    public async Task<string> GetItemContentAsync(string repoId, string path, string branch)
    {
        // Request raw content inline by includeContent=true. [3](https://learn.microsoft.com/en-us/rest/api/azure/devops/git/items/get?view=azure-devops-rest-7.1)
        var url = $"{_orgBase}/{_project}/_apis/git/repositories/{repoId}/items" +
                  $"?path={Uri.EscapeDataString(path)}&includeContent=true" +
                  $"&versionDescriptor.versionType=branch&versionDescriptor.version={Uri.EscapeDataString(branch)}" +
                  $"&api-version={_api}";
        var json = await GetStringAsync(url);
        using var doc = JsonDocument.Parse(json);

        // Content returns under 'content' field when includeContent=true
        return doc.RootElement.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
    }

    // ---------- Optional: repo-as-zip fast path ----------
    public async Task<List<string>> DownloadRepoAsZipAndExtractSqlAsync(string repoId, string branch, string targetDir)
    {
        // $format=zip downloads the repo tree as a zip. We'll extract only *.sql. [4](https://stackoverflow.com/questions/73745704/azuredevops-api-get-item-api-with-download-true-return-a-json)
        var url = $"{_orgBase}/{_project}/_apis/git/repositories/{repoId}/items" +
                  $"?$format=zip&versionDescriptor.versionType=branch&versionDescriptor.version={Uri.EscapeDataString(branch)}" +
                  $"&api-version={_api}";

        byte[] zipBytes = await _http.GetByteArrayAsync(url);
        var sqlFiles = new List<string>();

        using var ms = new MemoryStream(zipBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: true);

        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue; // folder
            if (!entry.FullName.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)) continue;

            var localPath = Path.Combine(targetDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
            using var es = entry.Open();
            using var fs = File.Create(localPath);
            await es.CopyToAsync(fs);
            sqlFiles.Add(localPath);
        }

        return sqlFiles;
    }

    private async Task<string> GetStringAsync(string url)
    {
        var resp = await _http.GetAsync(url);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync();
    }
}
