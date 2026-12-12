using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenWA.Agent.Core;
using OpenWA.Agent.Infrastructure.Audit;
using OpenWA.Agent.Infrastructure.Storage;
using OpenWA.Agent.Infrastructure.Triage;

namespace OpenWA.Agent.Infrastructure.N8n;

/// <summary>
/// n8n and the alter ego, both ways.
/// n8n → owner: a flow POSTs /n8n/notify (token in X-N8n-Token) with a text, and optionally a question with the
/// allowed answers and the n8n webhook the answer goes back to; the owner answers «N12 pubblica» or by quoting.
/// owner → n8n: «flussi» lists the flows whose webhook path starts with the prefix, «flusso eco ciao» calls
/// the webhook "alterego-eco" and sends back what the flow answers.
/// </summary>
public sealed partial class N8nBridge
{
    private static readonly TimeSpan QuestionLife = TimeSpan.FromDays(7);

    private readonly N8nOptions _o;
    private readonly WhatsAppSender _whatsApp;
    private readonly TriageSettingsProvider _settings;
    private readonly AgentDb _db;
    private readonly AuditLog _audit;
    private readonly ILogger<N8nBridge> _logger;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(90) };
    private string? _token;

    public N8nBridge(IOptions<AgentOptions> options, WhatsAppSender whatsApp, TriageSettingsProvider settings, AgentDb db, AuditLog audit,
        ILogger<N8nBridge> logger)
    {
        _o = options.Value.N8n;
        _whatsApp = whatsApp;
        _settings = settings;
        _db = db;
        _audit = audit;
        _logger = logger;
    }

    public bool Enabled => !string.IsNullOrEmpty(_o.TokenFile);

    // ------------------------------------------------------------------ token

    /// <summary>The token n8n must send. Created at the first use if the file does not exist (folder 700, file 600).</summary>
    private string? Token()
    {
        if (!Enabled) return null;
        if (_token is not null) return _token;
        if (!File.Exists(_o.TokenFile))
        {
            var dir = Path.GetDirectoryName(_o.TokenFile)!;
            Directory.CreateDirectory(dir);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.WriteAllText(_o.TokenFile, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant() + "\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_o.TokenFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            _logger.LogInformation("n8n: token created at {Path}", _o.TokenFile);
        }
        _token = File.ReadAllText(_o.TokenFile).Trim();
        return _token;
    }

    public void EnsureToken() => Token();

    public bool CheckToken(string? given) =>
        Token() is { Length: > 0 } t && given is { Length: > 0 } &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(t));

    // ------------------------------------------------------------------ n8n → owner

    public sealed record NotifyRequest(string Text, string Source, string? QuestionId, List<string>? Options, string? Callback);

    /// <summary>Checks a notify body; error text for n8n if it is not acceptable.</summary>
    public static (NotifyRequest? Request, string? Error) ParseNotify(JsonElement body, string n8nUrl)
    {
        if (body.ValueKind != JsonValueKind.Object) return (null, "serve un oggetto JSON");
        string? Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;
        var text = Str(body, "text");
        if (string.IsNullOrEmpty(text)) return (null, "manca text");
        if (text.Length > 3000) return (null, "text troppo lungo (massimo 3000 caratteri)");
        var source = Str(body, "source") is { Length: > 0 } s0 ? (s0.Length > 40 ? s0[..40] : s0) : "n8n";

        if (!body.TryGetProperty("question", out var q) || q.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return (new NotifyRequest(text, source, null, null, null), null);
        if (q.ValueKind != JsonValueKind.Object) return (null, "question deve essere un oggetto");
        var callback = Str(q, "callback") ?? Str(body, "callback");
        if (callback is null) return (null, "una domanda vuole question.callback: il webhook di n8n a cui mando la risposta");
        if (!IsN8nWebhook(callback, n8nUrl)) return (null, "callback deve essere un webhook di questo n8n (" + n8nUrl + "/webhook/…)");
        List<string>? options = null;
        if (q.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Array)
        {
            options = o.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString()!.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (options.Count is 0 or > 6 || options.Any(x => x.Length > 40 || x.Contains('\n')))
                return (null, "options: da 1 a 6 risposte, al massimo 40 caratteri ciascuna");
        }
        var qid = Str(q, "id");
        if (qid is { Length: > 200 }) return (null, "question.id troppo lungo");
        return (new NotifyRequest(text, source, qid, options, callback), null);
    }

    /// <summary>Only n8n's own webhooks on this phone: a flow cannot make the agent call anything else.</summary>
    public static bool IsN8nWebhook(string url, string n8nUrl) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && Uri.TryCreate(n8nUrl, UriKind.Absolute, out var n) &&
        u.Scheme == n.Scheme && u.Host == n.Host && u.Port == n.Port && string.IsNullOrEmpty(u.UserInfo) &&
        (u.AbsolutePath.StartsWith("/webhook/", StringComparison.Ordinal) || u.AbsolutePath.StartsWith("/webhook-test/", StringComparison.Ordinal)) &&
        !u.AbsolutePath.Contains("..", StringComparison.Ordinal);

    public async Task<(int Status, object Body)> NotifyAsync(JsonElement body, CancellationToken ct)
    {
        var (req, error) = ParseNotify(body, _o.Url);
        if (req is null) return (400, new { ok = false, error });
        var s = _settings.Get();
        var session = _db.Get("owner_session") is { Length: > 0 } os ? os : _db.LastSession();
        if (string.IsNullOrEmpty(session) || string.IsNullOrWhiteSpace(s.Owner))
            return (503, new { ok = false, error = "il titolare non ha ancora scritto all'alter ego: sessione WhatsApp sconosciuta" });

        _db.ExpireN8nQuestions(QuestionLife);
        long? code = null;
        var sb = new StringBuilder($"📣 n8n · {req.Source}\n{req.Text}");
        if (req.Callback is not null)
        {
            code = _db.AddN8nQuestion(req.Source, req.QuestionId, req.Text, req.Options, req.Callback);
            sb.Append("\n\n");
            sb.Append(req.Options is { } opts
                ? "Rispondi: " + string.Join(" · ", opts.Select(x => $"«N{code} {x}»"))
                : $"Rispondi «N{code} <risposta>»");
            sb.Append(", oppure cita questo messaggio e scrivi la risposta.");
        }
        await _whatsApp.SendAsync(session, OwnerChat(s.Owner), sb.ToString(), s.DryRun, ct);
        await _audit.LogAsync("n8n", code is null ? "n8n.notify" : "n8n.question", $"{req.Source}: {Trim(req.Text, 200)}",
            new { source = req.Source, code, options = req.Options }, "sent");
        return (200, new { ok = true, code });
    }

    [GeneratedRegex(@"^\s*N\s?(\d{1,6})\b[\s:,.-]*(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AnswerRx();

    [GeneratedRegex(@"«N(\d{1,6})\b")]
    private static partial Regex QuotedCodeRx();

    /// <summary>The allowed answer the text means (case and accents of the first letters ignored), or null.</summary>
    public static string? MatchOption(string answer, IReadOnlyList<string>? options, bool exactOnly = false)
    {
        answer = answer.Trim().TrimEnd('.', '!');
        if (options is null) return answer.Length > 0 ? answer : null;
        var a = Fold(answer);
        var exact = options.FirstOrDefault(o => Fold(o) == a);
        if (exact is not null || exactOnly) return exact;
        if (a.Length < 2) return null;
        var prefix = options.Where(o => Fold(o).StartsWith(a, StringComparison.Ordinal)).ToList();
        return prefix.Count == 1 ? prefix[0] : null;
    }

    /// <summary>Lower case without accents: «Sì» = «si».</summary>
    public static string Fold(string s)
    {
        var d = s.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        return new string(d.Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray());
    }

    /// <summary>«N12 pubblica», or the answer written quoting the question. False if the text is not an answer to n8n.</summary>
    public async Task<bool> TryHandleAnswerAsync(string text, string? quoted, Func<string, Task> say, CancellationToken ct)
    {
        long code;
        string answer;
        if (AnswerRx().Match(text) is { Success: true } m)
        {
            code = long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            answer = m.Groups[2].Value.Trim();
        }
        else if (quoted is not null && quoted.StartsWith("📣 n8n", StringComparison.Ordinal) && QuotedCodeRx().Match(quoted) is { Success: true } q)
        {
            code = long.Parse(q.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            answer = text.Trim();
        }
        else if (_db.OpenN8nQuestions() is [var only] && _db.GetN8nQuestion(only) is { Options: { } opts } q1 &&
                 DateTimeOffset.UtcNow - q1.CreatedAt < TimeSpan.FromHours(12) && MatchOption(text, opts, exactOnly: true) is not null)
        {
            // Just «sì» while one question is waiting and «sì» is one of its answers: it is the answer.
            code = only;
            answer = text.Trim();
        }
        else return false;

        var question = _db.GetN8nQuestion(code);
        if (question is null)
        {
            await say($"Non trovo la domanda N{code} di n8n.");
            return true;
        }
        if (question.Status != "open")
        {
            await say(question.Status == "answered" ? $"Alla domanda N{code} hai già risposto." : $"La domanda N{code} è scaduta (più di 7 giorni).");
            return true;
        }
        if (MatchOption(answer, question.Options) is not { } chosen)
        {
            await say(question.Options is { } opts
                ? $"Per N{code} le risposte possibili sono: {string.Join(", ", opts)}. Es. «N{code} {opts[0]}»."
                : $"Cosa rispondo a N{code}? Es. «N{code} va bene».");
            return true;
        }
        if (!_db.AnswerN8nQuestion(code, chosen))
        {
            await say($"Alla domanda N{code} hai già risposto.");
            return true;
        }
        try
        {
            using var res = await _http.PostAsJsonAsync(question.Callback,
                new { code, id = question.Qid, answer = chosen, source = question.Source, at = DateTimeOffset.UtcNow }, ct);
            if (!res.IsSuccessStatusCode) throw new HttpRequestException($"n8n ha risposto {(int)res.StatusCode}");
            await _audit.LogAsync("owner", "n8n.answer", $"N{code} ({question.Source}): {chosen}", new { code, answer = chosen }, "ok");
            await say($"✅ Risposta «{chosen}» inviata a n8n ({question.Source}).");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _db.ReopenN8nQuestion(code);
            await _audit.LogAsync("owner", "n8n.answer", $"N{code}: risposta non consegnata ({ex.Message})", new { code, answer = chosen }, "error");
            await say($"⚠️ n8n non ha ricevuto la risposta ({ex.Message}). È un flusso attivo? Riprova tra poco con «N{code} {chosen}».");
        }
        return true;
    }

    // ------------------------------------------------------------------ owner → n8n

    public enum Command { None, List, Run }

    [GeneratedRegex(@"^\s*(?:flussi|automazioni|n8n)\s*\??\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ListRx();

    [GeneratedRegex(@"^\s*(?:flusso|n8n)\s+([\p{L}\d_-]{1,40})\s*[:,]?\s*(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex RunRx();

    public static (Command Command, string? Name, string? Text) ParseCommand(string text)
    {
        if (ListRx().IsMatch(text)) return (Command.List, null, null);
        if (RunRx().Match(text) is { Success: true } m)
            return (Command.Run, m.Groups[1].Value.ToLowerInvariant(), m.Groups[2].Value.Trim());
        return (Command.None, null, null);
    }

    public sealed record Flow(string Name, string Command, bool Active);

    /// <summary>The flows the owner can start: webhook path with the prefix. Read from n8n's database, read only.</summary>
    public IReadOnlyList<Flow> Flows()
    {
        if (string.IsNullOrEmpty(_o.Database) || !File.Exists(_o.Database)) return [];
        var list = new List<Flow>();
        using var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _o.Database, Mode = SqliteOpenMode.ReadOnly }.ToString());
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT name, active, nodes FROM workflow_entity";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            try
            {
                using var nodes = JsonDocument.Parse(r.GetString(2));
                foreach (var n in nodes.RootElement.EnumerateArray())
                {
                    if (n.TryGetProperty("type", out var t) && t.GetString() == "n8n-nodes-base.webhook" &&
                        n.TryGetProperty("parameters", out var p) && p.TryGetProperty("path", out var path) &&
                        path.GetString() is { } pp && pp.StartsWith(_o.Prefix, StringComparison.Ordinal))
                        list.Add(new Flow(r.GetString(0), pp[_o.Prefix.Length..], r.GetBoolean(1)));
                }
            }
            catch (JsonException) { }
        }
        SqliteConnection.ClearPool(con);
        return list.OrderBy(f => f.Command).ToList();
    }

    public string FlowsText()
    {
        IReadOnlyList<Flow> flows;
        try { flows = Flows(); }
        catch (Exception ex) { return $"⚠️ Non riesco a leggere i flussi di n8n: {ex.Message}"; }
        if (flows.Count == 0)
            return $"Nessun flusso da avviare da qui. In n8n basta un flusso con un nodo Webhook (POST) di percorso «{_o.Prefix}<nome>».";
        return "🔁 Flussi n8n:\n" + string.Join("\n", flows.Select(f => $"• flusso {f.Command} — {f.Name}{(f.Active ? "" : " (spento)")}")) +
               "\nEs. «flusso " + flows[0].Command + " <testo>».";
    }

    public async Task RunAsync(string name, string? text, Func<string, Task> say, CancellationToken ct)
    {
        var url = $"{_o.Url.TrimEnd('/')}/webhook/{_o.Prefix}{name}";
        var started = Environment.TickCount64;
        try
        {
            using var res = await _http.PostAsJsonAsync(url, new { text = text ?? "", from = "owner", at = DateTimeOffset.UtcNow }, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            var ms = Environment.TickCount64 - started;
            if (res.StatusCode == HttpStatusCode.NotFound)
            {
                await _audit.LogAsync("owner", "n8n.run", $"flusso {name}: non trovato", new { name }, "not_found", ms);
                await say($"Non c'è un flusso «{name}» attivo in n8n. Scrivi «flussi» per vedere quelli disponibili.");
                return;
            }
            if (!res.IsSuccessStatusCode)
            {
                await _audit.LogAsync("owner", "n8n.run", $"flusso {name}: errore {(int)res.StatusCode}", new { name }, "error", ms);
                await say($"⚠️ Il flusso «{name}» ha dato errore ({(int)res.StatusCode}): guarda le esecuzioni in n8n.");
                return;
            }
            var reply = ReplyText(body);
            await _audit.LogAsync("owner", "n8n.run", $"flusso {name}: {Trim(reply ?? "avviato", 200)}", new { name }, "ok", ms);
            await say(reply is null ? $"✅ Flusso «{name}» avviato." : $"🔁 {name}: {reply}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            await _audit.LogAsync("owner", "n8n.run", $"flusso {name}: {ex.Message}", new { name }, "error", Environment.TickCount64 - started);
            await say($"⚠️ n8n non risponde ({ex.Message}). È acceso? Scrivi «stato» per vedere i servizi.");
        }
    }

    /// <summary>What the flow answered: a "text", "reply" or "message" field (also in the first item of a list), or short plain text.</summary>
    public static string? ReplyText(string body)
    {
        body = body.Trim();
        if (body.Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var e = doc.RootElement;
            if (e.ValueKind == JsonValueKind.Array && e.GetArrayLength() > 0) e = e[0];
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("json", out var j)) e = j;
            if (e.ValueKind == JsonValueKind.Object)
                foreach (var name in new[] { "text", "reply", "message" })
                    if (e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } t)
                        return Trim(t, 3500);
            return null;   // "Workflow was started" and other JSON: nothing to say
        }
        catch (JsonException)
        {
            return body.Length <= 1000 && !body.StartsWith('<') ? body : null;
        }
    }

    // ------------------------------------------------------------------ helpers

    private static string OwnerChat(string owner)
    {
        var d = OwnerCommandParser.Digits(owner);
        return (d.Length == 10 ? "39" + d : d) + "@c.us";
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
