using System.Text.Json;

namespace OpenWA.Agent.Infrastructure.Claude;

public abstract record ClaudeEvent
{
    public sealed record Init(string SessionId) : ClaudeEvent;
    public sealed record ToolUse(string Name) : ClaudeEvent;
    public sealed record Said(string Value) : ClaudeEvent;
    public sealed record Result(string? Text, bool IsError, string? Subtype, string? SessionId, int Turns, double CostUsd, long DurationMs) : ClaudeEvent;
}

/// <summary>Reads Claude Code's stream-json output, one JSON object per line. Unknown lines are skipped.</summary>
public static class ClaudeStream
{
    public static IEnumerable<ClaudeEvent> Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line[0] != '{') yield break;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch (JsonException) { yield break; }
        using (doc)
        {
            var d = doc.RootElement;
            var type = Str(d, "type");
            if (type == "system" && Str(d, "subtype") == "init" && Str(d, "session_id") is { } sid)
            {
                yield return new ClaudeEvent.Init(sid);
            }
            else if (type == "assistant" && d.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var content) &&
                     content.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in content.EnumerateArray())
                {
                    if (Str(c, "type") == "tool_use" && Str(c, "name") is { } name) yield return new ClaudeEvent.ToolUse(name);
                    else if (Str(c, "type") == "text" && Str(c, "text") is { Length: > 0 } t) yield return new ClaudeEvent.Said(t);
                }
            }
            else if (type == "result")
            {
                yield return new ClaudeEvent.Result(
                    Str(d, "result"),
                    d.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True,
                    Str(d, "subtype"),
                    Str(d, "session_id"),
                    d.TryGetProperty("num_turns", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : 0,
                    d.TryGetProperty("total_cost_usd", out var cost) && cost.ValueKind == JsonValueKind.Number ? cost.GetDouble() : 0,
                    d.TryGetProperty("duration_ms", out var ms) && ms.ValueKind == JsonValueKind.Number ? ms.GetInt64() : 0);
            }
        }
    }

    /// <summary>Splits a long answer into WhatsApp messages, at paragraph or line ends when possible.</summary>
    public static List<string> Split(string text, int max = 3500)
    {
        var parts = new List<string>();
        var rest = text.Trim();
        while (rest.Length > max)
        {
            var cut = rest.LastIndexOf("\n\n", max, StringComparison.Ordinal);
            if (cut < max / 2) cut = rest.LastIndexOf('\n', max);
            if (cut < max / 2) cut = rest.LastIndexOf(' ', max);
            if (cut < max / 2) cut = max;
            parts.Add(rest[..cut].TrimEnd());
            rest = rest[cut..].TrimStart();
        }
        if (rest.Length > 0) parts.Add(rest);
        return parts;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
