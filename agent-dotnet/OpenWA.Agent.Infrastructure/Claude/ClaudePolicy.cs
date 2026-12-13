using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenWA.Agent.Infrastructure.Claude;

public enum PolicyVerdict { Allow, Deny, Ask }

/// <param name="Reason">Allow/Deny: why (audit and Claude). Ask: what to show the owner.</param>
public sealed record PolicyDecision(PolicyVerdict Verdict, string Reason);

/// <summary>
/// "Leggere sì, agire con conferma": what Claude may do on its own, what needs the owner's yes on WhatsApp,
/// and what is never allowed (keys, tokens, the agent's databases), whatever the owner answers.
/// Plain code over the tool call, so no prompt can change it.
/// </summary>
public static partial class ClaudePolicy
{
    private static readonly HashSet<string> ReadOnlyTools = new(StringComparer.Ordinal)
        { "Read", "Glob", "Grep", "LS", "WebSearch", "TodoWrite", "NotebookRead", "Task", "Agent", "ToolSearch" };

    /// <summary>
    /// The phone's own services (dashboard, agent, OpenWA, n8n…) answer on these addresses: Claude never reaches them,
    /// not even after "sì a tutto". From there it could stop services, reset the MFA or read logs.
    /// </summary>
    private static readonly string[] LocalMarkers =
        { "localhost", "0.0.0.0", "[::1]", "::1]", "x-dash", "0x7f", "2130706433" };

    /// <summary>Private IPv4 addresses in a command: loopback, home/office networks, Tailscale (100.64/10).</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![\d.])(?:127\.\d+|10\.\d+|192\.168|172\.(?:1[6-9]|2\d|3[01])|169\.254|100\.(?:6[4-9]|[7-9]\d|1[01]\d|12[0-7]))(?:\.\d+){0,2}(?![\d])")]
    private static partial System.Text.RegularExpressions.Regex PrivateIpRx();

    private static readonly HashSet<string> FileWriteTools = new(StringComparer.Ordinal)
        { "Write", "Edit", "MultiEdit", "NotebookEdit" };

    /// <summary>Text that never appears in an allowed call: secret files and the ways to read the process environment.</summary>
    private static readonly string[] SecretMarkers =
    [
        ".key", "totp", ".api-key", "webhook.secret", "credenziali", "audit.db", "agent.db", "owner-auth-state",
        ".ssh", "id_rsa", "id_ed25519", "claude-home", ".claude.json", "/proc/", "environ", "oauth",
        "triage-state", "agent.env", ".pem", "secret",
    ];

    [GeneratedRegex(@"\bprintenv\b|(?:^|[\s;|&(])env(?:\s|$|[;|&)])|\bset\s*$|\bexport\s+-p|\$\{?\w*(?:TOKEN|KEY|SECRET|CLAUDE|ALTEREGO|Agent__)", RegexOptions.IgnoreCase)]
    private static partial Regex EnvRx();

    /// <param name="workDir">Claude's working folder: files there are written without asking.</param>
    /// <param name="protectedRoots">Folders holding secrets: no search may start at them or above them.</param>
    public static PolicyDecision Decide(string tool, JsonElement input, string workDir, IReadOnlyList<string> protectedRoots)
    {
        var raw = input.ValueKind == JsonValueKind.Undefined ? "" : input.GetRawText();
        // Unescape the JSON so "\/" or "." cannot hide a marker.
        var text = Unescape(raw);
        foreach (var m in SecretMarkers)
            if (text.Contains(m, StringComparison.OrdinalIgnoreCase))
                return new(PolicyVerdict.Deny, $"bloccato: tocca dati protetti ({m}). Chiavi, token e database dell'agent non sono accessibili.");
        foreach (var root in protectedRoots)
            if (root.Length > 0 && text.Contains(root.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                return new(PolicyVerdict.Deny, "bloccato: cartella protetta (contiene chiavi o dati dell'agent).");

        if (tool == "WebFetch")
        {
            // Opening a page can carry data out in the address (a file or issue could ask for it): the owner sees it first.
            var url = Str(input, "url") ?? "";
            if (IsLocalUrl(url)) return new(PolicyVerdict.Deny, "bloccato: indirizzo interno del telefono o della rete locale.");
            return new(PolicyVerdict.Ask, $"aprire la pagina web:\n{Trim(url, 300)}");
        }

        if (ReadOnlyTools.Contains(tool))
        {
            if (tool is "Grep" or "Glob" && Str(input, "path") is var path)
            {
                var full = Resolve(path ?? workDir, workDir);
                if (protectedRoots.Any(r => r.Length > 0 && (Covers(full, r) || IsInside(full, r))))
                    return new(PolicyVerdict.Deny, $"bloccato: «{full}» è troppo ampia (contiene cartelle protette). Cerca in una sottocartella precisa.");
            }
            return new(PolicyVerdict.Allow, "lettura");
        }

        if (FileWriteTools.Contains(tool))
        {
            var file = Str(input, "file_path") ?? Str(input, "notebook_path") ?? "";
            var full = Resolve(file, workDir);
            var inWork = IsInside(full, workDir) && full != Normalize(workDir) && !full.Contains("/.claude", StringComparison.Ordinal) &&
                         !full.EndsWith("CLAUDE.md", StringComparison.OrdinalIgnoreCase) && !full.EndsWith(".mcp.json", StringComparison.OrdinalIgnoreCase) &&
                         // git's own folder: hooks and config there would run programs when the agent updates the copy
                         !full.Contains("/.git/", StringComparison.Ordinal) && !full.EndsWith("/.git", StringComparison.Ordinal);
            if (inWork) return new(PolicyVerdict.Allow, "file nella cartella di lavoro");
            return new(PolicyVerdict.Ask, (tool == "Write" ? "scrivere il file " : "modificare il file ") + full);
        }

        if (tool == "Bash")
        {
            var cmd = Str(input, "command") ?? "";
            if (EnvRx().IsMatch(cmd)) return new(PolicyVerdict.Deny, "bloccato: legge le variabili d'ambiente (contengono credenziali).");
            var local = LocalMarkers.FirstOrDefault(m => cmd.Contains(m, StringComparison.OrdinalIgnoreCase))
                        ?? (PrivateIpRx().Match(cmd) is { Success: true } ipm ? ipm.Value : null);
            if (local is not null)
                return new(PolicyVerdict.Deny, $"bloccato: i servizi del telefono ({local}) non sono raggiungibili da Claude.");
            var desc = Str(input, "description");
            return new(PolicyVerdict.Ask, $"eseguire il comando:\n```{Trim(cmd, 600)}```" + (string.IsNullOrWhiteSpace(desc) ? "" : $"\n({Trim(desc, 150)})"));
        }

        return new(PolicyVerdict.Ask, $"usare lo strumento {tool}: {Trim(raw, 400)}");
    }

    /// <summary>True for the phone itself, the home/office network and Tailscale: Claude's web pages are on the internet only.</summary>
    public static bool IsLocalUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return true;
        var host = u.IdnHost.Trim('[', ']').ToLowerInvariant();
        if (host is "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || host.EndsWith(".local", StringComparison.Ordinal) ||
            host.EndsWith(".internal", StringComparison.Ordinal) || host.EndsWith(".ts.net", StringComparison.Ordinal) || !host.Contains('.') && !host.Contains(':'))
            return true;
        if (!System.Net.IPAddress.TryParse(host, out var ip)) return false;
        if (System.Net.IPAddress.IsLoopback(ip) || ip.Equals(System.Net.IPAddress.Any) || ip.Equals(System.Net.IPAddress.IPv6Any)) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal;
        var b = ip.GetAddressBytes();
        return b[0] is 10 or 127 or 0 || b[0] == 169 && b[1] == 254 || b[0] == 172 && b[1] is >= 16 and <= 31 ||
               b[0] == 192 && b[1] == 168 || b[0] == 100 && b[1] is >= 64 and <= 127;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Unescape(string raw)
    {
        if (raw.Length == 0) return raw;
        try { return Flatten(JsonSerializer.Deserialize<JsonElement>(raw)); }
        catch (JsonException) { return raw; }
    }

    private static string Flatten(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => string.Join("\n", e.EnumerateObject().Select(p => p.Name + "=" + Flatten(p.Value))),
        JsonValueKind.Array => string.Join("\n", e.EnumerateArray().Select(Flatten)),
        JsonValueKind.String => e.GetString() ?? "",
        _ => e.GetRawText(),
    };

    public static string Resolve(string path, string workDir)
    {
        if (string.IsNullOrWhiteSpace(path)) return Normalize(workDir);
        return Normalize(Path.IsPathRooted(path) ? path : Path.Combine(workDir, path));
    }

    private static string Normalize(string p) => Path.GetFullPath(p).TrimEnd('/') is { Length: > 0 } n ? n : "/";

    /// <summary>path is root or inside it.</summary>
    public static bool IsInside(string path, string root)
    {
        var p = Normalize(path);
        var r = Normalize(root);
        return p == r || p.StartsWith(r == "/" ? "/" : r + "/", StringComparison.Ordinal);
    }

    /// <summary>root is path or inside it: a search starting at path would reach root.</summary>
    public static bool Covers(string path, string root) => IsInside(root, path);

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
