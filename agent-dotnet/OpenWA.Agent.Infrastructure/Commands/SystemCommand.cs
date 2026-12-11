using System.Text.RegularExpressions;

namespace OpenWA.Agent.Infrastructure.Commands;

public enum SystemVerb
{
    /// <summary>State of every service.</summary>
    Status,
    /// <summary>Battery, temperature, memory, disk, Wi-Fi.</summary>
    Phone,
    /// <summary>Last lines of a service log.</summary>
    Log,
    /// <summary>Latest audit events.</summary>
    Audit,
    Start,
    Stop,
    Restart,
    /// <summary>Free space on the phone and what a backup cleanup would free.</summary>
    Space,
    /// <summary>Deletes the old backups (the dashboard keeps the newest of each kind).</summary>
    Cleanup,
}

/// <summary>A command on the phone itself, from a fixed list: the model can pick one but never invent one.</summary>
public sealed record SystemCommand(SystemVerb Verb, string? Service = null, int? Lines = null)
{
    public const int DefaultLogLines = 20;
    public const int MaxLogLines = 60;
    public const int DefaultAuditEvents = 10;
    public const int MaxAuditEvents = 30;

    /// <summary>Start, stop and restart change something: they need the owner's "sì".</summary>
    public bool NeedsConfirmation => Verb is SystemVerb.Start or SystemVerb.Stop or SystemVerb.Restart or SystemVerb.Cleanup;

    public bool NeedsService => Verb is SystemVerb.Log or SystemVerb.Start or SystemVerb.Stop or SystemVerb.Restart;
}

/// <summary>Recognises the fixed commands written in full ("stato", "log n8n 30", "riavvia whatsapp").</summary>
public static partial class SystemCommandParser
{
    /// <summary>Everyday names for the services; the dashboard names are always accepted too.</summary>
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["whatsapp"] = "openwa", ["wa"] = "openwa", ["gateway"] = "openwa",
        ["agente"] = "agent", ["bot"] = "agent", ["agent.net"] = "agent", ["dotnet"] = "agent",
        ["ssh"] = "sshd", ["vpn"] = "tailscale", ["ts"] = "tailscale",
        ["password"] = "credenziali", ["credenziale"] = "credenziali",
        ["metriche"] = "prometheus", ["grafici"] = "grafana", ["modello"] = "llm", ["llama"] = "llm",
        ["terminale"] = "shellyard", ["automazioni"] = "n8n",
    };

    [GeneratedRegex(@"^\s*(?:stato|servizi|stato\s+servizi|come\s+stanno\s+i\s+servizi)\s*\??\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex StatusRx();

    [GeneratedRegex(@"^\s*(?:telefono|batteria|stato\s+telefono)\s*\??\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PhoneRx();

    [GeneratedRegex(@"^\s*(?:spazio|memoria|spazio\s+(?:libero|disco)|quanto\s+spazio(?:\s+(?:c'è|ho|resta))?|disco)\s*\??\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SpaceRx();

    [GeneratedRegex(@"^\s*(?:pulisci|cancella|elimina|togli)\s+(?:i\s+)?backup(?:\s+vecchi)?\s*[.!]?\s*$|^\s*(?:pulizia\s+backup|libera\s+spazio)\s*[.!]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex CleanupRx();

    [GeneratedRegex(@"^\s*(?:log|logs)\s+(?:di\s+|del\s+|dello\s+)?([\w.-]+)(?:\s+(\d{1,3}))?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex LogRx();

    [GeneratedRegex(@"^\s*(?:audit|eventi|ultimi\s+eventi)(?:\s+(\d{1,3}))?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex AuditRx();

    [GeneratedRegex(@"^\s*(avvia|accendi|ferma|spegni|stop|riavvia|restart)\s+(?:il\s+|lo\s+|l'|la\s+)?([\w.-]+)\s*[.!]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ActionRx();

    /// <summary>The command, or null if the text is not one of the fixed commands written in full.</summary>
    public static SystemCommand? Parse(string text, IReadOnlyCollection<string> services)
    {
        if (StatusRx().IsMatch(text)) return new(SystemVerb.Status);
        if (PhoneRx().IsMatch(text)) return new(SystemVerb.Phone);
        if (SpaceRx().IsMatch(text)) return new(SystemVerb.Space);
        if (CleanupRx().IsMatch(text)) return new(SystemVerb.Cleanup);
        if (AuditRx().Match(text) is { Success: true } a)
            return new(SystemVerb.Audit, Lines: ClampEvents(a.Groups[1].Success ? int.Parse(a.Groups[1].Value) : null));
        if (LogRx().Match(text) is { Success: true } l && ResolveService(l.Groups[1].Value, services) is { } logService)
            return new(SystemVerb.Log, logService, ClampLines(l.Groups[2].Success ? int.Parse(l.Groups[2].Value) : null));
        if (ActionRx().Match(text) is { Success: true } m && ResolveService(m.Groups[2].Value, services) is { } service)
        {
            var verb = m.Groups[1].Value.ToLowerInvariant() switch
            {
                "avvia" or "accendi" => SystemVerb.Start,
                "ferma" or "spegni" or "stop" => SystemVerb.Stop,
                _ => SystemVerb.Restart,
            };
            return new(verb, service);
        }
        return null;
    }

    /// <summary>The dashboard name of a service, from its name or an alias; null if there is no such service.</summary>
    public static string? ResolveService(string? word, IReadOnlyCollection<string> services)
    {
        if (string.IsNullOrWhiteSpace(word)) return null;
        var w = word.Trim().Trim('.', '!', '?', '"', '\'');
        var direct = services.FirstOrDefault(s => s.Equals(w, StringComparison.OrdinalIgnoreCase));
        if (direct is not null) return direct;
        return Aliases.TryGetValue(w, out var alias) && services.Contains(alias, StringComparer.OrdinalIgnoreCase) ? alias : null;
    }

    /// <summary>Checks a command proposed by the model: unknown verbs or services are refused, numbers are bounded.</summary>
    public static SystemCommand? Validate(string? verb, string? service, int? lines, IReadOnlyCollection<string> services)
    {
        SystemVerb? v = verb?.Trim().ToLowerInvariant() switch
        {
            "status" or "stato" => SystemVerb.Status,
            "phone" or "telefono" => SystemVerb.Phone,
            "log" => SystemVerb.Log,
            "audit" => SystemVerb.Audit,
            "start" or "avvia" => SystemVerb.Start,
            "stop" or "ferma" => SystemVerb.Stop,
            "restart" or "riavvia" => SystemVerb.Restart,
            "space" or "spazio" => SystemVerb.Space,
            "cleanup" or "pulisci" => SystemVerb.Cleanup,
            _ => null,
        };
        if (v is null) return null;
        var cmd = new SystemCommand(v.Value);
        if (cmd.NeedsService)
        {
            var s = ResolveService(service, services);
            if (s is null) return null;
            cmd = cmd with { Service = s };
        }
        return v switch
        {
            SystemVerb.Log => cmd with { Lines = ClampLines(lines) },
            SystemVerb.Audit => cmd with { Lines = ClampEvents(lines) },
            _ => cmd,
        };
    }

    private static int ClampLines(int? n) => Math.Clamp(n ?? SystemCommand.DefaultLogLines, 1, SystemCommand.MaxLogLines);
    private static int ClampEvents(int? n) => Math.Clamp(n ?? SystemCommand.DefaultAuditEvents, 1, SystemCommand.MaxAuditEvents);
}
