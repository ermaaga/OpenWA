using OpenWA.Agent.Infrastructure.Audit;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenWA.Agent.Core;

namespace OpenWA.Agent.Infrastructure.Triage;

/// <summary>Reads triage.json, re-reading it only when the file changes.</summary>
public sealed class TriageSettingsProvider
{
    private readonly string _path;
    private readonly ILogger<TriageSettingsProvider> _logger;
    private readonly object _gate = new();
    private DateTime _stamp = DateTime.MinValue;
    private TriageSettings _cached = new();

    public TriageSettingsProvider(IOptions<AgentOptions> options, ILogger<TriageSettingsProvider> logger)
    {
        _path = options.Value.TriageFile;
        _logger = logger;
    }

    public TriageSettings Get()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path)) return _cached = new TriageSettings();
                var stamp = File.GetLastWriteTimeUtc(_path);
                if (stamp != _stamp)
                {
                    _cached = JsonSerializer.Deserialize<TriageSettings>(File.ReadAllText(_path)) ?? new TriageSettings();
                    _stamp = stamp;
                    _logger.LogInformation("Triage settings loaded from {Path}: enabled={Enabled}, dry_run={DryRun}", _path, _cached.Enabled, _cached.DryRun);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                _logger.LogWarning(ex, "Cannot read {Path}: keeping the previous triage settings", _path);
            }
            return _cached;
        }
    }
}

/// <summary>Sends WhatsApp text messages through the OpenWA API.</summary>
public sealed class WhatsAppSender
{
    private readonly IHttpClientFactory _factory;
    private readonly AuditLog _audit;
    private readonly ILogger<WhatsAppSender> _logger;

    public WhatsAppSender(IHttpClientFactory factory, AuditLog audit, ILogger<WhatsAppSender> logger)
    {
        _factory = factory;
        _audit = audit;
        _logger = logger;
    }

    public async Task SendAsync(string session, string chatId, string text, bool dryRun, CancellationToken ct = default)
    {
        if (dryRun)
        {
            _logger.LogInformation("[DRY RUN] WhatsApp to {ChatId}: {Text}", chatId, text);
            await _audit.LogAsync("agent", "message.out", text, new { chat = chatId, dry_run = true }, "dry_run");
            return;
        }
        var started = Environment.TickCount64;
        var client = _factory.CreateClient("McpClient_OpenWA");
        var response = await client.PostAsJsonAsync($"/api/sessions/{Uri.EscapeDataString(session)}/messages/send-text", new { chatId, text }, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            await _audit.LogAsync("agent", "message.out", text, new { chat = chatId, status = (int)response.StatusCode },
                "error", Environment.TickCount64 - started);
            throw new InvalidOperationException($"OpenWA send-text failed ({(int)response.StatusCode}): {body[..Math.Min(body.Length, 200)]}");
        }
        _logger.LogInformation("WhatsApp message sent to {ChatId} ({Length} chars)", chatId, text.Length);
        await _audit.LogAsync("agent", "message.out", text, new { chat = chatId }, "sent", Environment.TickCount64 - started);
    }

    /// <summary>Sends an Ogg/Opus voice note (mic bubble). spokenText is what it says, for the audit.</summary>
    public async Task SendVoiceAsync(string session, string chatId, byte[] ogg, string spokenText, bool dryRun, CancellationToken ct = default)
    {
        if (dryRun)
        {
            _logger.LogInformation("[DRY RUN] WhatsApp voice to {ChatId}: {Text}", chatId, spokenText);
            await _audit.LogAsync("agent", "message.out", "🔊 " + spokenText, new { chat = chatId, voice = true, dry_run = true }, "dry_run");
            return;
        }
        var started = Environment.TickCount64;
        var client = _factory.CreateClient("McpClient_OpenWA");
        var response = await client.PostAsJsonAsync($"/api/sessions/{Uri.EscapeDataString(session)}/messages/send-audio",
            new { chatId, base64 = Convert.ToBase64String(ogg), mimetype = "audio/ogg; codecs=opus", ptt = true }, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            await _audit.LogAsync("agent", "message.out", "🔊 " + spokenText, new { chat = chatId, voice = true, status = (int)response.StatusCode },
                "error", Environment.TickCount64 - started);
            throw new InvalidOperationException($"OpenWA send-audio failed ({(int)response.StatusCode}): {body[..Math.Min(body.Length, 200)]}");
        }
        _logger.LogInformation("WhatsApp voice note sent to {ChatId} ({Bytes} bytes)", chatId, ogg.Length);
        await _audit.LogAsync("agent", "message.out", "🔊 " + spokenText, new { chat = chatId, voice = true, bytes = ogg.Length },
            "sent", Environment.TickCount64 - started);
    }
}

/// <summary>Creates GitHub issues with the token stored in github.key.</summary>
public sealed partial class GitHubIssues
{
    private readonly IHttpClientFactory _factory;
    private readonly string _tokenFile;
    private readonly ILogger<GitHubIssues> _logger;

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepoRx();

    public GitHubIssues(IHttpClientFactory factory, IOptions<AgentOptions> options, ILogger<GitHubIssues> logger)
    {
        _factory = factory;
        _tokenFile = options.Value.GitHubTokenFile;
        _logger = logger;
    }

    public bool HasToken => File.Exists(_tokenFile) && new FileInfo(_tokenFile).Length > 0;

    /// <summary>Adds a comment to an issue or pull request; returns its link.</summary>
    public async Task<string> CommentAsync(string repo, int number, string body, bool dryRun, CancellationToken ct = default)
    {
        if (!RepoRx().IsMatch(repo) || number <= 0) throw new ArgumentException($"Issue non valida: {repo}#{number}");
        if (dryRun)
        {
            _logger.LogInformation("[DRY RUN] GitHub comment on {Repo}#{Number}:\n{Body}", repo, number, body);
            return $"https://github.com/{repo}/issues/{number}#(dry-run)";
        }
        var token = (await File.ReadAllTextAsync(_tokenFile, ct)).Trim();
        var client = _factory.CreateClient("GitHub");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.github.com/repos/{repo}/issues/{number}/comments")
        {
            Content = JsonContent.Create(new { body }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await client.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"GitHub {(int)response.StatusCode}: " + ((int)response.StatusCode switch
            {
                401 => "token non valido o scaduto",
                403 => "il token non può commentare su questo repository",
                404 => "issue non trovata o non accessibile con questo token",
                _ => text[..Math.Min(text.Length, 200)],
            }));
        return JsonDocument.Parse(text).RootElement.GetProperty("html_url").GetString()!;
    }

    public async Task<string> CreateAsync(string repo, string title, string body, bool dryRun, CancellationToken ct = default)
    {
        if (!RepoRx().IsMatch(repo)) throw new ArgumentException($"Repository non valido: {repo}");
        if (dryRun)
        {
            _logger.LogInformation("[DRY RUN] GitHub issue on {Repo}: {Title}\n{Body}", repo, title, body);
            return $"https://github.com/{repo}/issues/(dry-run)";
        }
        var token = (await File.ReadAllTextAsync(_tokenFile, ct)).Trim();
        var client = _factory.CreateClient("GitHub");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.github.com/repos/{repo}/issues")
        {
            Content = JsonContent.Create(new { title, body }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await client.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            var hint = (int)response.StatusCode switch
            {
                401 => "token non valido o scaduto",
                403 => "il token non ha il permesso Issues: Read and write su questo repository",
                404 => "repository non trovato o non accessibile con questo token",
                410 => "le issue sono disattivate su questo repository",
                _ => text[..Math.Min(text.Length, 200)],
            };
            throw new InvalidOperationException($"GitHub {(int)response.StatusCode}: {hint}");
        }
        var url = JsonDocument.Parse(text).RootElement.GetProperty("html_url").GetString()!;
        _logger.LogInformation("GitHub issue created: {Url}", url);
        return url;
    }
}
