using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenWA.Agent.Core;

namespace OpenWA.Agent.Infrastructure.Audit;

/// <summary>
/// Writes audit events to the SQLite database shared with the phone's dashboard (Agent:AuditDb),
/// the same table and hash chain as ~/apps/audit/auditlog.py:
/// hash = sha256(prev_hash, ts, cid, actor, type, summary, payload, outcome, duration_ms joined by \x1f).
/// Secrets are redacted before writing. Writing never throws: a failing audit must not stop the agent.
/// </summary>
public sealed partial class AuditLog
{
    public const string Genesis = "0000000000000000000000000000000000000000000000000000000000000000";
    private const int MaxSummary = 500;
    private const int MaxPayload = 64 * 1024;

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS events (
            id          INTEGER PRIMARY KEY AUTOINCREMENT,
            ts          TEXT    NOT NULL,
            cid         TEXT,
            actor       TEXT    NOT NULL,
            type        TEXT    NOT NULL,
            summary     TEXT    NOT NULL DEFAULT '',
            payload     TEXT,
            outcome     TEXT,
            duration_ms INTEGER,
            prev_hash   TEXT    NOT NULL,
            hash        TEXT    NOT NULL
        );
        CREATE INDEX IF NOT EXISTS events_ts    ON events(ts);
        CREATE INDEX IF NOT EXISTS events_type  ON events(type);
        CREATE INDEX IF NOT EXISTS events_actor ON events(actor);
        CREATE INDEX IF NOT EXISTS events_cid   ON events(cid);
        CREATE TRIGGER IF NOT EXISTS events_no_update BEFORE UPDATE ON events
            BEGIN SELECT RAISE(ABORT, 'audit: solo aggiunta, modifica vietata'); END;
        CREATE TRIGGER IF NOT EXISTS events_no_delete BEFORE DELETE ON events
            BEGIN SELECT RAISE(ABORT, 'audit: solo aggiunta, cancellazione vietata'); END;
        """;

    /// <summary>Correlation id of the request being handled: every event written meanwhile carries it.</summary>
    private static readonly AsyncLocal<string?> CurrentCid = new();

    private readonly string _path;
    private readonly ILogger<AuditLog> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _schemaReady;

    public AuditLog(IOptions<AgentOptions> options, ILogger<AuditLog> logger) : this(options.Value.AuditDb, logger) { }

    public AuditLog(string path, ILogger<AuditLog> logger)
    {
        _path = path;
        _logger = logger;
    }

    public bool Enabled => !string.IsNullOrWhiteSpace(_path);

    /// <summary>Starts a request: events written in this async flow share a new correlation id.</summary>
    public static string BeginRequest()
    {
        var cid = Guid.NewGuid().ToString("N")[..12];
        CurrentCid.Value = cid;
        return cid;
    }

    public static string? Cid => CurrentCid.Value;

    public async Task LogAsync(string actor, string type, string summary, object? payload = null, string? outcome = null,
        long? durationMs = null)
    {
        if (!Enabled) return;
        try
        {
            var payloadText = payload switch
            {
                null => null,
                string s => s,
                _ => JsonSerializer.Serialize(payload),
            };
            var sum = Redact(summary);
            if (sum.Length > MaxSummary) sum = sum[..MaxSummary];
            payloadText = payloadText is null ? null : Redact(payloadText);
            if (payloadText is { Length: > MaxPayload }) payloadText = payloadText[..MaxPayload] + "…[troncato]";
            var ts = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            var cid = CurrentCid.Value;

            await _gate.WaitAsync();
            try
            {
                await using var con = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = _path, Mode = SqliteOpenMode.ReadWriteCreate, DefaultTimeout = 10, Pooling = false,
                }.ToString());
                await con.OpenAsync();
                if (!_schemaReady)
                {
                    await using var init = con.CreateCommand();
                    init.CommandText = "PRAGMA journal_mode=WAL;" + Schema;
                    await init.ExecuteNonQueryAsync();
                    _schemaReady = true;
                }
                // IMMEDIATE: takes the write lock now, so reading the last hash and inserting are one step.
                await using var tx = con.BeginTransaction(deferred: false);
                await using var last = con.CreateCommand();
                last.Transaction = tx;
                last.CommandText = "SELECT hash FROM events ORDER BY id DESC LIMIT 1";
                var prev = await last.ExecuteScalarAsync() as string ?? Genesis;
                var hash = Hash(prev, ts, cid, actor, type, sum, payloadText, outcome, durationMs);

                await using var ins = con.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO events (ts, cid, actor, type, summary, payload, outcome, duration_ms, prev_hash, hash)" +
                                  " VALUES ($ts, $cid, $actor, $type, $summary, $payload, $outcome, $duration, $prev, $hash)";
                ins.Parameters.AddWithValue("$ts", ts);
                ins.Parameters.AddWithValue("$cid", (object?)cid ?? DBNull.Value);
                ins.Parameters.AddWithValue("$actor", actor);
                ins.Parameters.AddWithValue("$type", type);
                ins.Parameters.AddWithValue("$summary", sum);
                ins.Parameters.AddWithValue("$payload", (object?)payloadText ?? DBNull.Value);
                ins.Parameters.AddWithValue("$outcome", (object?)outcome ?? DBNull.Value);
                ins.Parameters.AddWithValue("$duration", (object?)durationMs ?? DBNull.Value);
                ins.Parameters.AddWithValue("$prev", prev);
                ins.Parameters.AddWithValue("$hash", hash);
                await ins.ExecuteNonQueryAsync();
                await tx.CommitAsync();
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Audit: event {Type} not written: {Error}", type, ex.Message);
        }
    }

    /// <summary>The latest events, newest first, for the owner's "audit" command (read-only).</summary>
    public async Task<IReadOnlyList<(string Ts, string Actor, string Type, string? Outcome, string Summary)>> RecentAsync(int count)
    {
        var rows = new List<(string, string, string, string?, string)>();
        if (!Enabled || !File.Exists(_path)) return rows;
        await using var con = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = SqliteOpenMode.ReadOnly, DefaultTimeout = 10, Pooling = false,
        }.ToString());
        await con.OpenAsync();
        await using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT ts, actor, type, outcome, summary FROM events ORDER BY id DESC LIMIT $n";
        cmd.Parameters.AddWithValue("$n", count);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            rows.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4)));
        }
        return rows;
    }

    /// <summary>The latest messages in and out of one chat since a time, oldest first: the model's short memory.</summary>
    public async Task<IReadOnlyList<(string Ts, bool FromOwner, string Text)>> ConversationAsync(string chatId, DateTimeOffset since, int count)
    {
        var rows = new List<(string, bool, string)>();
        if (!Enabled || !File.Exists(_path)) return rows;
        await using var con = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = SqliteOpenMode.ReadOnly, DefaultTimeout = 10, Pooling = false,
        }.ToString());
        await con.OpenAsync();
        await using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT ts, type, summary FROM events
            WHERE type IN ('message.in', 'message.out') AND json_extract(payload, '$.chat') = $c AND ts >= $s
            ORDER BY id DESC LIMIT $n
            """;
        cmd.Parameters.AddWithValue("$c", chatId);
        cmd.Parameters.AddWithValue("$s", since.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$n", count);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) rows.Add((r.GetString(0), r.GetString(1) == "message.in", r.GetString(2)));
        rows.Reverse();
        return rows;
    }

    public static string Hash(string prev, string ts, string? cid, string actor, string type, string summary,
        string? payload, string? outcome, long? durationMs)
    {
        var text = string.Join('\x1f', prev, ts, cid ?? "", actor, type, summary, payload ?? "", outcome ?? "",
            durationMs?.ToString(CultureInfo.InvariantCulture) ?? "");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    // Same patterns, in the same order, as SECRET_PATTERNS in auditlog.py.
    [GeneratedRegex(@"sk-ant-[A-Za-z0-9_-]{8,}")] private static partial Regex AnthropicRx();
    [GeneratedRegex(@"nvapi-[A-Za-z0-9_-]{8,}")] private static partial Regex NvidiaRx();
    [GeneratedRegex(@"github_pat_[A-Za-z0-9_]{8,}")] private static partial Regex GitHubPatRx();
    [GeneratedRegex(@"\bgh[pousr]_[A-Za-z0-9]{8,}")] private static partial Regex GitHubTokenRx();
    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.IgnoreCase)] private static partial Regex BearerRx();
    [GeneratedRegex(@"\b(auth|mfa|otp|codice)(\s*[:=]?\s*)\d{6}\b", RegexOptions.IgnoreCase)] private static partial Regex CodeRx();
    [GeneratedRegex("""(["']?(?:password|passwd|pwd|token|secret|api[_-]?key|x-api-key)["']?\s*[:=]\s*["']?)[^"'\s,}]{4,}""", RegexOptions.IgnoreCase)]
    private static partial Regex KeyValueRx();

    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        text = AnthropicRx().Replace(text, "sk-ant-***");
        text = NvidiaRx().Replace(text, "nvapi-***");
        text = GitHubPatRx().Replace(text, "github_pat_***");
        text = GitHubTokenRx().Replace(text, "gh*_***");
        text = BearerRx().Replace(text, "Bearer ***");
        text = CodeRx().Replace(text, "$1$2******");
        text = KeyValueRx().Replace(text, "$1***");
        return text;
    }
}
