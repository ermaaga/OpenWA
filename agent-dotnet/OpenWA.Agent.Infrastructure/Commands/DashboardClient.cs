using System.Net.Http.Json;
using System.Text.Json;

namespace OpenWA.Agent.Infrastructure.Commands;

public sealed record ServiceInfo(string Name, string Label, bool Running, long? UptimeSeconds, long? Rss, string? Protect,
    bool HasLog);

public sealed record StorageItem(string Path, long Size, string Reason);

public sealed record StorageInfo(long Total, long Free, double UsedPct, long Backups, IReadOnlyList<StorageItem> Plan, long PlanTotal);

public sealed record CleanupResult(long Freed, int Deleted, IReadOnlyList<string> Errors, long Free);

public sealed record PhoneInfo(double? Battery, bool? Charging, double? CpuTemp, long? MemTotal, long? MemAvail,
    long? DiskFree, double? WifiRssi);

/// <summary>
/// The phone's dashboard API (127.0.0.1:8000): the only way the agent reads the services and acts on them.
/// The agent never runs shell commands itself; start/stop/restart go through the same checks as the
/// dashboard buttons (e.g. the dashboard cannot stop itself) and are audited there too.
/// </summary>
public sealed class DashboardClient
{
    public const string HttpClientName = "Dashboard";
    private readonly IHttpClientFactory _factory;

    public DashboardClient(IHttpClientFactory factory) => _factory = factory;

    private HttpClient Client => _factory.CreateClient(HttpClientName);

    public async Task<(IReadOnlyList<ServiceInfo> Services, PhoneInfo Phone)> StatusAsync(CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await Client.GetStringAsync("/api/status", ct));
        var services = doc.RootElement.GetProperty("services").EnumerateArray().Select(s => new ServiceInfo(
            s.GetProperty("name").GetString()!,
            Str(s, "label") ?? s.GetProperty("name").GetString()!,
            s.TryGetProperty("running", out var r) && r.ValueKind == JsonValueKind.True,
            Long(s, "uptime"), Long(s, "rss"), Str(s, "protect"),
            s.TryGetProperty("has_log", out var hl) && hl.ValueKind == JsonValueKind.True)).ToList();
        var p = doc.RootElement.TryGetProperty("phone", out var ph) ? ph : default;
        var phone = p.ValueKind == JsonValueKind.Object
            ? new PhoneInfo(Dbl(p, "battery"), p.TryGetProperty("charging", out var c) && c.ValueKind is JsonValueKind.True or JsonValueKind.False ? c.GetBoolean() : null,
                Dbl(p, "cpu_temp"), Long(p, "mem_total"), Long(p, "mem_avail"), Long(p, "disk_free"), Dbl(p, "wifi_rssi"))
            : new PhoneInfo(null, null, null, null, null, null, null);
        return (services, phone);
    }

    /// <summary>Services a command can name: pages shown as cards (Audit, MFA) have no log and no actions.</summary>
    public async Task<IReadOnlyList<string>> ServiceNamesAsync(CancellationToken ct) =>
        (await StatusAsync(ct)).Services.Where(s => !(s.Protect == "self" && !s.HasLog)).Select(s => s.Name).ToList();

    public async Task<StorageInfo> StorageAsync(CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await Client.GetStringAsync("/api/storage", ct));
        var d = doc.RootElement.GetProperty("disk");
        var plan = doc.RootElement.GetProperty("plan");
        var items = plan.GetProperty("items").EnumerateArray()
            .Select(i => new StorageItem(i.GetProperty("path").GetString()!, Long(i, "size") ?? 0, Str(i, "reason") ?? "")).ToList();
        return new StorageInfo(Long(d, "total") ?? 0, Long(d, "free") ?? 0, Dbl(d, "used_pct") ?? 0,
            Long(doc.RootElement, "backups") ?? 0, items, Long(plan, "total") ?? 0);
    }

    public async Task<CleanupResult> CleanupAsync(CancellationToken ct)
    {
        var response = await Client.PostAsync("/api/storage/cleanup", content: null, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var r = doc.RootElement;
        return new CleanupResult(Long(r, "freed") ?? 0, r.GetProperty("deleted").GetArrayLength(),
            r.GetProperty("errors").EnumerateArray().Select(e => e.GetString() ?? "").ToList(),
            Long(r.GetProperty("disk"), "free") ?? 0);
    }

    public async Task<string> LogAsync(string service, int lines, CancellationToken ct)
    {
        var json = await Client.GetFromJsonAsync<JsonElement>($"/api/{Uri.EscapeDataString(service)}/log?lines={lines}", ct);
        return json.TryGetProperty("log", out var l) ? l.GetString() ?? "" : "";
    }

    /// <summary>verb: start, stop or restart. Returns (ok, message from the dashboard).</summary>
    public async Task<(bool Ok, string Message)> ActionAsync(string service, string verb, CancellationToken ct)
    {
        var response = await Client.PostAsync($"/api/{Uri.EscapeDataString(service)}/{verb}", content: null, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        string message;
        try
        {
            using var doc = JsonDocument.Parse(body);
            message = Str(doc.RootElement, "message") ?? Str(doc.RootElement, "error") ?? body;
        }
        catch (JsonException)
        {
            message = body;
        }
        return (response.IsSuccessStatusCode, message);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Long(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? (long)v.GetDouble() : null;

    private static double? Dbl(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}
