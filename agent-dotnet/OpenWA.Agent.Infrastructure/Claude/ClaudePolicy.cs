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
        { "Read", "Glob", "Grep", "LS", "WebSearch", "WebFetch", "TodoWrite", "NotebookRead", "Task", "Agent", "ToolSearch" };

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
            var desc = Str(input, "description");
            return new(PolicyVerdict.Ask, $"eseguire il comando:\n```{Trim(cmd, 600)}```" + (string.IsNullOrWhiteSpace(desc) ? "" : $"\n({Trim(desc, 150)})"));
        }

        return new(PolicyVerdict.Ask, $"usare lo strumento {tool}: {Trim(raw, 400)}");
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
