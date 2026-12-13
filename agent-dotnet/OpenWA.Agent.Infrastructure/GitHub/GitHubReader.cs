using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using OpenWA.Agent.Core;
using OpenWA.Agent.Infrastructure.Storage;

namespace OpenWA.Agent.Infrastructure.GitHub;

/// <summary>
/// Reads issues, pull requests and commits of our projects' repositories with the token in github.key.
/// Only repositories listed in the projects table: never an arbitrary one. The token never leaves this class.
/// </summary>
public sealed partial class GitHubReader
{
    public const int MaxItems = 20;
    private readonly IHttpClientFactory _factory;
    private readonly string _tokenFile;

    public GitHubReader(IHttpClientFactory factory, IOptions<AgentOptions> options)
    {
        _factory = factory;
        _tokenFile = options.Value.GitHubTokenFile;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepoRx();

    /// <summary>
    /// The project the owner means: by name, by repository name, or "auxilia digitale" for AuxiliaDigitale.
    /// Only projects with a repository count. Error: a message listing what exists.
    /// </summary>
    public static (Project? Project, string? Error) Resolve(string? name, IReadOnlyList<Project> projects)
    {
        var withRepo = projects.Where(p => p.Ours && p.Repo is { } r && RepoRx().IsMatch(r)).ToList();
        if (withRepo.Count == 0) return (null, "Nessun progetto ha un repository GitHub configurato.");
        var list = "Progetti con repository: " + string.Join(", ", withRepo.Select(p => $"{p.Name} ({p.Repo})")) + ".";
        var key = Fold(name);
        if (key.Length == 0)
            return withRepo.Count == 1 ? (withRepo[0], null) : (null, "Quale progetto? " + list);
        var exact = withRepo.Where(p => Fold(p.Name) == key || Fold(p.Repo!) == key || Fold(p.Repo!.Split('/')[1]) == key).ToList();
        if (exact.Count == 1) return (exact[0], null);
        var partial = withRepo.Where(p =>
        {
            var n = Fold(p.Name);
            var r = Fold(p.Repo!.Split('/')[1]);
            return n.Length >= 3 && (key.Contains(n) || n.Contains(key)) || r.Length >= 3 && (key.Contains(r) || r.Contains(key));
        }).ToList();
        return partial.Count == 1 ? (partial[0], null) : (null, $"Non so quale progetto sia «{name}». " + list);
    }

    /// <summary>Lower case, letters and digits only: "Auxilia Digitale" = "auxiliadigitale".</summary>
    public static string Fold(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var d = s.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        return new string(d.Where(char.IsLetterOrDigit).ToArray());
    }

    public Task<string> IssuesAsync(string repo, string? state, string? query, CancellationToken ct) =>
        SearchAsync(repo, "issue", state, query, ct);

    public Task<string> PullsAsync(string repo, string? state, CancellationToken ct) => SearchAsync(repo, "pr", state, null, ct);

    private async Task<string> SearchAsync(string repo, string type, string? state, string? query, CancellationToken ct)
    {
        state = state is "closed" or "all" ? state : "open";
        var words = string.Join(' ', (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string(w.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray())).Where(w => w.Length > 0).Take(6));
        var q = $"repo:{repo} is:{type}" + (state == "all" ? "" : $" is:{state}") + (words.Length > 0 ? " " + words : "");
        using var doc = await GetAsync($"search/issues?q={Uri.EscapeDataString(q)}&sort=updated&order=desc&per_page={MaxItems}", ct);
        return FormatSearch(repo, type, state, words, doc.RootElement);
    }

    public static string FormatSearch(string repo, string type, string state, string words, JsonElement root)
    {
        var total = root.GetProperty("total_count").GetInt32();
        var what = type == "pr" ? "pull request" : "issue";
        var stateText = state switch { "closed" => " chiuse", "all" => "", _ => " aperte" };
        var sb = new StringBuilder($"GitHub {repo}: {total} {what}{stateText}{(words.Length > 0 ? $" con «{words}»" : "")}");
        var items = root.GetProperty("items").EnumerateArray().ToList();
        if (total > items.Count) sb.Append($" (le {items.Count} aggiornate più di recente)");
        sb.Append(total == 0 ? "." : ":");
        foreach (var i in items)
        {
            var labels = i.TryGetProperty("labels", out var ls) ? string.Join(", ", ls.EnumerateArray().Select(l => l.GetProperty("name").GetString())) : "";
            var updated = i.TryGetProperty("updated_at", out var u) ? Date(u.GetString()) : "";
            var comments = i.TryGetProperty("comments", out var c) ? c.GetInt32() : 0;
            sb.Append($"\n#{i.GetProperty("number").GetInt32()} {i.GetProperty("title").GetString()}");
            if (state == "all") sb.Append($" [{i.GetProperty("state").GetString()}]");
            if (labels.Length > 0) sb.Append($" · {labels}");
            sb.Append($" · aggiornata {updated}");
            if (comments > 0) sb.Append($" · {comments} commenti");
        }
        return sb.ToString();
    }

    public async Task<string> IssueAsync(string repo, int number, CancellationToken ct)
    {
        using var issue = await GetAsync($"repos/{repo}/issues/{number}", ct);
        using var comments = await GetAsync($"repos/{repo}/issues/{number}/comments?per_page=100", ct);
        return FormatIssue(repo, issue.RootElement, comments.RootElement);
    }

    public static string FormatIssue(string repo, JsonElement i, JsonElement comments)
    {
        var kind = i.TryGetProperty("pull_request", out _) ? "Pull request" : "Issue";
        var sb = new StringBuilder($"{kind} {repo}#{i.GetProperty("number").GetInt32()}: {i.GetProperty("title").GetString()}\n");
        sb.Append($"Stato: {i.GetProperty("state").GetString()} · aperta da {i.GetProperty("user").GetProperty("login").GetString()} il {Date(i.GetProperty("created_at").GetString())}");
        if (i.TryGetProperty("assignees", out var a) && a.GetArrayLength() > 0)
            sb.Append(" · assegnata a " + string.Join(", ", a.EnumerateArray().Select(x => x.GetProperty("login").GetString())));
        if (i.TryGetProperty("labels", out var ls) && ls.GetArrayLength() > 0)
            sb.Append(" · etichette: " + string.Join(", ", ls.EnumerateArray().Select(l => l.GetProperty("name").GetString())));
        var body = i.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString()!.Trim() : "";
        sb.Append("\n\n").Append(body.Length == 0 ? "(nessuna descrizione)" : Cut(body, 1500));
        var all = comments.EnumerateArray().ToList();
        if (all.Count > 0)
        {
            sb.Append($"\n\nCommenti: {all.Count}{(all.Count > 5 ? " (gli ultimi 5)" : "")}");
            foreach (var c in all.TakeLast(5))
                sb.Append($"\n— {c.GetProperty("user").GetProperty("login").GetString()} il {Date(c.GetProperty("created_at").GetString())}: {Cut(c.GetProperty("body").GetString() ?? "", 400)}");
        }
        return sb.ToString();
    }

    public async Task<string> CommitsAsync(string repo, string? branch, int count, CancellationToken ct)
    {
        count = Math.Clamp(count, 1, MaxItems);
        var b = branch is { Length: > 0 } && Regex.IsMatch(branch, @"^[A-Za-z0-9_./-]{1,100}$") ? $"&sha={Uri.EscapeDataString(branch)}" : "";
        using var doc = await GetAsync($"repos/{repo}/commits?per_page={count}{b}", ct);
        return FormatCommits(repo, branch, doc.RootElement);
    }

    public static string FormatCommits(string repo, string? branch, JsonElement root)
    {
        var sb = new StringBuilder($"Ultimi commit di {repo}{(string.IsNullOrEmpty(branch) ? "" : $" ({branch})")}:");
        foreach (var c in root.EnumerateArray())
        {
            var commit = c.GetProperty("commit");
            var msg = (commit.GetProperty("message").GetString() ?? "").Split('\n')[0];
            var author = commit.GetProperty("author");
            sb.Append($"\n{c.GetProperty("sha").GetString()![..7]} {Date(author.GetProperty("date").GetString())} {author.GetProperty("name").GetString()}: {Cut(msg, 120)}");
        }
        return sb.ToString();
    }

    private async Task<JsonDocument> GetAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(_tokenFile)) throw new InvalidOperationException("chiave GitHub non configurata sul telefono");
        var token = (await File.ReadAllTextAsync(_tokenFile, ct)).Trim();
        var client = _factory.CreateClient("GitHub");
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/" + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await client.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            throw new InvalidOperationException((int)res.StatusCode switch
            {
                401 => "GitHub: chiave non valida o scaduta",
                403 when text.Contains("not accessible by personal access token", StringComparison.OrdinalIgnoreCase) =>
                    $"GitHub: la chiave non ha il permesso per questo ({Permission(path)}): va aggiunto nelle impostazioni del token su GitHub",
                403 or 429 => "GitHub: permesso negato o troppe richieste, riprova tra poco",
                404 => "GitHub: non trovato (o la chiave non vede questo repository)",
                422 => "GitHub: ricerca non valida",
                var code => $"GitHub: errore {code}",
            });
        }
        return JsonDocument.Parse(text);
    }

    /// <summary>The fine-grained token permission a path needs.</summary>
    public static string Permission(string path) =>
        path.Contains("/commits", StringComparison.Ordinal) || path.Contains("/contents", StringComparison.Ordinal) || path.Contains("/branches", StringComparison.Ordinal)
            ? "«Contents: Read-only»"
            : path.Contains("/pulls", StringComparison.Ordinal) || path.Contains("is%3Apr", StringComparison.Ordinal) ? "«Pull requests: Read-only»"
            : "«Issues: Read-only»";

    private static string Date(string? iso) =>
        DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
            ? TimeZoneInfo.ConvertTime(d, Reminders.ReminderParser.Rome).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)
            : "?";

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
