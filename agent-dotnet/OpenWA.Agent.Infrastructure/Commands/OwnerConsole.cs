using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using OpenWA.Agent.Infrastructure.Audit;
using OpenWA.Agent.Infrastructure.Security;

namespace OpenWA.Agent.Infrastructure.Commands;

/// <summary>
/// Runs the owner's fixed commands on the phone (through <see cref="DashboardClient"/>):
/// reads answer at once, start/stop/restart wait for a "sì" within <see cref="ConfirmWindow"/>.
/// Only one action waits at a time; a new one replaces it. Every decision is audited.
/// </summary>
public sealed partial class OwnerConsole
{
    public static readonly TimeSpan ConfirmWindow = TimeSpan.FromMinutes(2);

    /// <summary>Services the owner talks to the bot through: stopping them cuts the conversation.</summary>
    private static readonly HashSet<string> ChannelServices = new(StringComparer.OrdinalIgnoreCase) { "agent", "openwa" };

    /// <summary>Remote access (dashboard, SSH from outside). WhatsApp does not go through it.</summary>
    private const string RemoteAccessService = "tailscale";

    private readonly DashboardClient _dashboard;
    private readonly AuditLog _audit;
    private readonly TimeProvider _clock;
    private readonly ILogger<OwnerConsole> _logger;
    private readonly object _gate = new();
    private Pending? _pending;

    private sealed record Pending(SystemCommand Command, string Label, DateTimeOffset ExpiresAt);

    public OwnerConsole(DashboardClient dashboard, AuditLog audit, TimeProvider clock, ILogger<OwnerConsole> logger)
    {
        _dashboard = dashboard;
        _audit = audit;
        _clock = clock;
        _logger = logger;
    }

    [GeneratedRegex(@"^\s*(?:s[iì]|ok|okay|procedi|conferma|confermo|vai)\s*[.!]*\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex YesRx();

    [GeneratedRegex(@"^\s*(?:no|annulla|lascia\s+stare|non\s+farlo)\s*[.!]*\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex NoRx();

    /// <summary>
    /// Handles a confirmation answer or a fixed command written in full. False if the text is neither,
    /// so the caller can try the other commands.
    /// </summary>
    /// <summary>True if <see cref="TryHandleAsync"/> would act on the text: a confirmation answer or a phone command.</summary>
    public async Task<bool> IsCommandAsync(string text, CancellationToken ct)
    {
        if (YesRx().IsMatch(text) || NoRx().IsMatch(text))
        {
            lock (_gate) if (_pending is not null) return true;
            return false;
        }
        IReadOnlyList<string> names;
        try { names = await _dashboard.ServiceNamesAsync(ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { names = []; }
        return SystemCommandParser.Parse(text, names) is not null;
    }

    public async Task<bool> TryHandleAsync(string text, Func<string, Task> say, CancellationToken ct)
    {
        if (YesRx().IsMatch(text) || NoRx().IsMatch(text))
        {
            var yes = YesRx().IsMatch(text);
            Pending? p;
            lock (_gate)
            {
                p = _pending;
                _pending = null;
            }
            if (p is null) return false;
            if (p.ExpiresAt < _clock.GetUtcNow())
            {
                await _audit.LogAsync("owner", "confirm.answer", $"Risposta arrivata tardi: {Describe(p.Command, p.Label)}", new { yes }, "expired");
                await say("⌛ La richiesta di conferma era scaduta: non ho fatto nulla. Ripeti il comando se serve.");
                return true;
            }
            await _audit.LogAsync("owner", "confirm.answer", (yes ? "Confermato: " : "Annullato: ") + Describe(p.Command, p.Label),
                new { yes, verb = p.Command.Verb.ToString(), service = p.Command.Service }, yes ? "ok" : "cancelled");
            if (yes) await ExecuteActionAsync(p.Command, p.Label, say, ct);
            else await say("👍 Annullato, non ho fatto nulla.");
            return true;
        }

        IReadOnlyList<string> names;
        try
        {
            names = await _dashboard.ServiceNamesAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            names = [];
        }
        if (SystemCommandParser.Parse(text, names) is not { } cmd) return false;
        await RunAsync(cmd, "regex", say, ct);
        return true;
    }

    /// <summary>Runs a command: reads at once, actions after a confirmation. source: "regex" or "llm".</summary>
    public async Task RunAsync(SystemCommand cmd, string source, Func<string, Task> say, CancellationToken ct)
    {
        await _audit.LogAsync("agent", "route.decision", $"Comando {cmd.Verb}{(cmd.Service is null ? "" : " " + cmd.Service)} ({source})",
            new { source, verb = cmd.Verb.ToString(), service = cmd.Service, lines = cmd.Lines }, "ok");
        var started = Environment.TickCount64;
        try
        {
            if (cmd.NeedsConfirmation)
            {
                await AskConfirmationAsync(cmd, say, ct);
                return;
            }
            await say(await ReadAsync(cmd, ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _logger.LogWarning("Owner command {Verb} failed: {Error}", cmd.Verb, ex.Message);
            await _audit.LogAsync("agent", "command.run", $"{cmd.Verb} non riuscito: {ex.Message}",
                new { verb = cmd.Verb.ToString(), service = cmd.Service }, "error", Environment.TickCount64 - started);
            await say("⚠️ Non riesco a parlare con la dashboard del telefono: comando non eseguito.");
        }
    }

    /// <summary>A read-only command (status, phone, log, audit, space): the text, for the owner or the assistant.</summary>
    public async Task<string> ReadAsync(SystemCommand cmd, CancellationToken ct)
    {
        if (cmd.NeedsConfirmation) throw new InvalidOperationException("questo comando cambia qualcosa: non è una lettura");
        var started = Environment.TickCount64;
        var reply = cmd.Verb switch
        {
            SystemVerb.Status => await StatusTextAsync(ct),
            SystemVerb.Phone => await PhoneTextAsync(ct),
            SystemVerb.Log => await LogTextAsync(cmd, ct),
            SystemVerb.Audit => await AuditTextAsync(cmd),
            SystemVerb.Space => await SpaceTextAsync(ct),
            _ => "Comando non gestito.",
        };
        await _audit.LogAsync("agent", "command.run", $"{cmd.Verb}{(cmd.Service is null ? "" : " " + cmd.Service)}",
            new { verb = cmd.Verb.ToString(), service = cmd.Service, lines = cmd.Lines }, "ok", Environment.TickCount64 - started);
        return reply;
    }

    /// <summary>
    /// What a start/stop/restart/cleanup would do, checked against the dashboard: (preview, label) or a refusal.
    /// Nothing is done here.
    /// </summary>
    public async Task<(string? Preview, string? Label, string? Refusal)> PreviewAsync(SystemCommand cmd, CancellationToken ct)
    {
        if (!cmd.NeedsConfirmation) return (null, null, "non è un'azione");
        if (cmd.Verb == SystemVerb.Cleanup)
        {
            var info = await _dashboard.StorageAsync(ct);
            if (info.Plan.Count == 0) return (null, null, $"🧹 Non ci sono backup vecchi da cancellare. Spazio libero: {Size(info.Free)}.");
            var sb = new StringBuilder($"🧹 Cancello {info.Plan.Count} backup vecchi e libero {Size(info.PlanTotal)}:\n");
            foreach (var g in info.Plan.GroupBy(i => i.Reason))
                sb.Append($"• {g.Count()} × {g.Key} ({Size(g.Sum(i => i.Size))})\n");
            sb.Append("Tengo sempre la copia più recente di ognuno.");
            return (sb.ToString(), "i backup vecchi", null);
        }
        var (services, _) = await _dashboard.StatusAsync(ct);
        var s = services.FirstOrDefault(x => x.Name.Equals(cmd.Service, StringComparison.OrdinalIgnoreCase));
        if (s is null || s.Protect == "self")
        {
            await _audit.LogAsync("agent", "command.refused", $"{cmd.Verb} {cmd.Service}: non permesso", outcome: "denied");
            return (null, null, $"⛔ {cmd.Service} non si può {Verb(cmd.Verb)} da qui.");
        }
        if (cmd.Verb == SystemVerb.Start && s.Running) return (null, null, $"{s.Label} è già attivo.");
        if (cmd.Verb == SystemVerb.Stop && !s.Running) return (null, null, $"{s.Label} è già fermo.");
        return ($"⚙️ {Capitalize(Verb(cmd.Verb))} {s.Label}.{Warning(cmd, s.Name)}", s.Label, null);
    }

    /// <summary>Runs an action the owner has already confirmed elsewhere (the assistant's "sì").</summary>
    public async Task ExecuteConfirmedAsync(SystemCommand cmd, string label, Func<string, Task> say, CancellationToken ct)
    {
        await _audit.LogAsync("owner", "confirm.answer", "Confermato: " + Describe(cmd, label),
            new { yes = true, verb = cmd.Verb.ToString(), service = cmd.Service, source = "assistant" }, "ok");
        await ExecuteActionAsync(cmd, label, say, ct);
    }

    private static string Warning(SystemCommand cmd, string name)
    {
        var remote = name.Equals(RemoteAccessService, StringComparison.OrdinalIgnoreCase);
        return (cmd.Verb, ChannelServices.Contains(name), remote) switch
        {
            (SystemVerb.Stop, true, _) => "\n⚠️ Attenzione: dopo non potrai più scrivermi finché non lo riaccendi dalla dashboard.",
            (SystemVerb.Restart, true, _) => "\nDurante il riavvio (circa un minuto) non riceverò messaggi.",
            (SystemVerb.Stop, _, true) => "\n⚠️ Attenzione: perdi la dashboard e l'SSH da fuori casa. WhatsApp continua a funzionare: per riaccenderlo scrivimi «avvia tailscale».",
            (SystemVerb.Restart, _, true) => "\nPer qualche secondo la dashboard e l'SSH da fuori non rispondono; WhatsApp continua a funzionare.",
            _ => "",
        };
    }

    private async Task AskConfirmationAsync(SystemCommand cmd, Func<string, Task> say, CancellationToken ct)
    {
        if (cmd.Verb == SystemVerb.Cleanup)
        {
            await AskCleanupAsync(cmd, say, ct);
            return;
        }
        var (services, _) = await _dashboard.StatusAsync(ct);
        var s = services.FirstOrDefault(x => x.Name.Equals(cmd.Service, StringComparison.OrdinalIgnoreCase));
        if (s is null || s.Protect == "self")
        {
            await _audit.LogAsync("agent", "command.refused", $"{cmd.Verb} {cmd.Service}: non permesso", outcome: "denied");
            await say($"⛔ {cmd.Service} non si può {Verb(cmd.Verb)} da qui.");
            return;
        }
        if (cmd.Verb == SystemVerb.Start && s.Running) { await say($"{s.Label} è già attivo."); return; }
        if (cmd.Verb == SystemVerb.Stop && !s.Running) { await say($"{s.Label} è già fermo."); return; }

        var expires = _clock.GetUtcNow() + ConfirmWindow;
        lock (_gate) _pending = new Pending(cmd, s.Label, expires);
        await _audit.LogAsync("agent", "confirm.request", Describe(cmd, s.Label),
            new { verb = cmd.Verb.ToString(), service = cmd.Service, expires_at = OwnerGate.Iso(expires) });

        var remote = s.Name.Equals(RemoteAccessService, StringComparison.OrdinalIgnoreCase);
        var warning = (cmd.Verb, ChannelServices.Contains(s.Name), remote) switch
        {
            (SystemVerb.Stop, true, _) => "\n⚠️ Attenzione: dopo non potrai più scrivermi finché non lo riaccendi dalla dashboard.",
            (SystemVerb.Restart, true, _) => "\nDurante il riavvio (circa un minuto) non riceverò messaggi.",
            (SystemVerb.Stop, _, true) => "\n⚠️ Attenzione: perdi la dashboard e l'SSH da fuori casa. WhatsApp continua a funzionare: per riaccenderlo scrivimi «avvia tailscale».",
            (SystemVerb.Restart, _, true) => "\nPer qualche secondo la dashboard e l'SSH da fuori non rispondono; WhatsApp continua a funzionare.",
            _ => "",
        };
        await say($"Vuoi {Verb(cmd.Verb)} {s.Label}?{warning}\nRispondi «sì» entro 2 minuti, «no» per annullare.");
    }

    private async Task AskCleanupAsync(SystemCommand cmd, Func<string, Task> say, CancellationToken ct)
    {
        var info = await _dashboard.StorageAsync(ct);
        if (info.Plan.Count == 0)
        {
            await say($"🧹 Non ci sono backup vecchi da cancellare. Spazio libero: {Size(info.Free)}.");
            return;
        }
        var expires = _clock.GetUtcNow() + ConfirmWindow;
        lock (_gate) _pending = new Pending(cmd, "i backup vecchi", expires);
        await _audit.LogAsync("agent", "confirm.request", $"pulire i backup vecchi ({Size(info.PlanTotal)})",
            new { verb = cmd.Verb.ToString(), items = info.Plan.Count, bytes = info.PlanTotal, expires_at = OwnerGate.Iso(expires) });
        var sb = new StringBuilder($"🧹 Posso cancellare {info.Plan.Count} backup vecchi e liberare {Size(info.PlanTotal)}:\n");
        foreach (var g in info.Plan.GroupBy(i => i.Reason))
            sb.Append($"• {g.Count()} × {g.Key} ({Size(g.Sum(i => i.Size))})\n");
        sb.Append("Tengo sempre la copia più recente di ognuno.\nRispondi «sì» entro 2 minuti, «no» per annullare.");
        await say(sb.ToString());
    }

    private async Task ExecuteCleanupAsync(Func<string, Task> say, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        try
        {
            var r = await _dashboard.CleanupAsync(ct);
            await _audit.LogAsync("agent", "command.run", $"pulizia backup: liberati {Size(r.Freed)}, {r.Deleted} elementi",
                new { verb = "cleanup", freed = r.Freed, deleted = r.Deleted, errors = r.Errors }, r.Errors.Count == 0 ? "ok" : "error",
                Environment.TickCount64 - started);
            await say($"✅ Liberati {Size(r.Freed)} ({r.Deleted} elementi). Spazio libero ora: {Size(r.Free)}." +
                (r.Errors.Count == 0 ? "" : $"\n⚠️ {r.Errors.Count} non cancellati: {string.Join("; ", r.Errors.Take(3))}"));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            await _audit.LogAsync("agent", "command.run", $"pulizia backup non riuscita: {ex.Message}", new { verb = "cleanup" }, "error",
                Environment.TickCount64 - started);
            await say("❌ La dashboard non ha risposto: pulizia non fatta.");
        }
    }

    private async Task<string> SpaceTextAsync(CancellationToken ct)
    {
        var i = await _dashboard.StorageAsync(ct);
        var text = $"💾 Spazio libero {Size(i.Free)} su {Size(i.Total)} ({i.UsedPct:0}% occupato).\nI backup occupano {Size(i.Backups)}.";
        return text + (i.PlanTotal > 0
            ? $"\nCancellando quelli vecchi liberi {Size(i.PlanTotal)}: scrivi «pulisci backup»."
            : "\nNon ci sono backup vecchi da cancellare.");
    }

    /// <summary>"65,2 GB": Italian decimal comma whatever the system culture (the phone runs invariant).</summary>
    public static string Size(long bytes) => (bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0", CultureInfo.InvariantCulture) + " MB",
        _ => (bytes / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB",
    }).Replace('.', ',');

    private async Task ExecuteActionAsync(SystemCommand cmd, string label, Func<string, Task> say, CancellationToken ct)
    {
        if (cmd.Verb == SystemVerb.Cleanup)
        {
            await ExecuteCleanupAsync(say, ct);
            return;
        }
        var verb = cmd.Verb switch { SystemVerb.Start => "start", SystemVerb.Stop => "stop", _ => "restart" };
        // Restarting the agent or the gateway interrupts this very conversation: answer first.
        if (ChannelServices.Contains(cmd.Service!))
        {
            await say($"⏳ {Capitalize(Gerund(cmd.Verb))} {label}…");
        }
        var started = Environment.TickCount64;
        try
        {
            var (ok, message) = await _dashboard.ActionAsync(cmd.Service!, verb, ct);
            await _audit.LogAsync("agent", "command.run", $"{verb} {cmd.Service}: {message}",
                new { verb, service = cmd.Service }, ok ? "ok" : "error", Environment.TickCount64 - started);
            await say(ok ? $"✅ {label}: {Done(cmd.Verb)}." : $"❌ {label}: non riuscito ({message}).");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            await _audit.LogAsync("agent", "command.run", $"{verb} {cmd.Service} non riuscito: {ex.Message}",
                new { verb, service = cmd.Service }, "error", Environment.TickCount64 - started);
            await say($"❌ {label}: la dashboard non ha risposto, controlla dalla pagina dei servizi.");
        }
    }

    // ------------------------------------------------------------------ replies

    private async Task<string> StatusTextAsync(CancellationToken ct)
    {
        var (services, _) = await _dashboard.StatusAsync(ct);
        var sb = new StringBuilder($"Servizi del telefono ({services.Count(s => s.Running)}/{services.Count} attivi):\n");
        foreach (var s in services)
        {
            sb.Append(s.Running ? "🟢 " : "⚪ ").Append(s.Label);
            sb.Append(s.Running ? (s.UptimeSeconds is { } up ? $" · da {Duration(up)}" : "") : " · fermo");
            if (s.Rss is { } rss) sb.Append($" · {rss / 1_000_000} MB");
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    private async Task<string> PhoneTextAsync(CancellationToken ct)
    {
        var (_, p) = await _dashboard.StatusAsync(ct);
        var parts = new List<string>();
        if (p.Battery is { } b) parts.Add($"🔋 Batteria {b:0}%" + (p.Charging switch { true => " (in carica)", false => " (NON in carica)", _ => "" }));
        if (p.CpuTemp is { } t) parts.Add($"🌡️ CPU {t:0} °C");
        if (p.MemTotal is { } mt && p.MemAvail is { } ma) parts.Add($"🧠 RAM {(mt - ma) / 1e9:0.0} / {mt / 1e9:0.0} GB");
        if (p.DiskFree is { } df) parts.Add($"💾 Disco libero {df / 1e9:0} GB");
        if (p.WifiRssi is { } w) parts.Add($"📶 Wi-Fi {w:0} dBm");
        return parts.Count == 0 ? "Dati del telefono non disponibili." : string.Join("\n", parts);
    }

    private async Task<string> LogTextAsync(SystemCommand cmd, CancellationToken ct)
    {
        var log = AuditLog.Redact(await _dashboard.LogAsync(cmd.Service!, cmd.Lines ?? SystemCommand.DefaultLogLines, ct)).Trim();
        if (log.Length == 0) return $"Il log di {cmd.Service} è vuoto.";
        const int max = 3500;
        if (log.Length > max) log = "…" + log[^max..];
        return $"Ultime {cmd.Lines} righe di {cmd.Service}:\n```\n{log}\n```";
    }

    private async Task<string> AuditTextAsync(SystemCommand cmd)
    {
        var rows = await _audit.RecentAsync(cmd.Lines ?? SystemCommand.DefaultAuditEvents);
        if (rows.Count == 0) return "Nessun evento nell'audit.";
        var sb = new StringBuilder($"Ultimi {rows.Count} eventi (dal più recente):\n");
        foreach (var r in rows)
        {
            var time = DateTimeOffset.TryParse(r.Ts, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts)
                ? OwnerGate.Local(ts) : r.Ts;
            var mark = r.Outcome switch { "ok" or "sent" => "✓", "denied" or "error" or "fail" or "timeout" => "✕", null => "·", _ => "•" };
            var summary = r.Summary.Length > 80 ? r.Summary[..80] + "…" : r.Summary;
            sb.Append($"{time} {mark} {r.Type} — {summary}\n");
        }
        return sb.ToString().TrimEnd();
    }

    // ------------------------------------------------------------------ wording

    private static string Describe(SystemCommand c, string label) => $"{Verb(c.Verb)} {label}";

    private static string Verb(SystemVerb v) => v switch
    {
        SystemVerb.Start => "avviare", SystemVerb.Stop => "fermare", SystemVerb.Restart => "riavviare", SystemVerb.Cleanup => "pulire",
        _ => v.ToString().ToLowerInvariant(),
    };

    private static string Gerund(SystemVerb v) => v switch
    {
        SystemVerb.Start => "avvio", SystemVerb.Stop => "fermo", _ => "riavvio",
    };

    private static string Done(SystemVerb v) => v switch
    {
        SystemVerb.Start => "avviato", SystemVerb.Stop => "fermato", _ => "riavviato",
    };

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    public static string Duration(long seconds) => seconds switch
    {
        >= 86400 => $"{seconds / 86400} g",
        >= 3600 => $"{seconds / 3600} h",
        >= 60 => $"{seconds / 60} min",
        _ => $"{seconds} s",
    };

    public static string HelpText =>
        "Comandi del telefono:\n" +
        "• stato — servizi attivi e fermi\n" +
        "• telefono — batteria, temperatura, memoria, disco\n" +
        "• log <servizio> [righe] — es. log openwa 30\n" +
        "• audit [quanti] — ultimi eventi registrati\n" +
        "• avvia / ferma / riavvia <servizio> — chiedo conferma\n" +
        "• spazio — spazio libero e backup; pulisci backup — chiedo conferma\n" +
        "Sessione: «sessione», «esci».";
}
