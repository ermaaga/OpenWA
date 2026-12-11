using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using OpenWA.Agent.Core;

namespace OpenWA.Agent.Infrastructure.Storage;

public sealed record InboxItem(long Id, string Session, string ChatId, string? MessageId, bool IsOwner, string Payload, int Attempts,
    string ReceivedAt);

public sealed record Reminder(long Id, string Session, string ChatId, string Text, DateTimeOffset DueAt, string? Repeat, bool Voice,
    string Status, int SentCount, DateTimeOffset? LastSentAt);

/// <summary>
/// The agent's working data in SQLite (agent.db, separate from the append-only audit):
/// the inbox, so no message is lost when the agent restarts, and the owner's reminders.
/// Times are stored as UTC text in the audit format, so they compare correctly as strings.
/// </summary>
public sealed class AgentDb
{
    public const int MaxAttempts = 3;
    private readonly string _path;
    private readonly TimeProvider _clock;
    private readonly object _initLock = new();
    private bool _ready;

    public AgentDb(IOptions<AgentOptions> options, TimeProvider clock) : this(options.Value.AgentDb, clock) { }

    public AgentDb(string path, TimeProvider clock)
    {
        _path = path;
        _clock = clock;
    }

    public static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseIso(string s) =>
        DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private string Now => Iso(_clock.GetUtcNow());

    private SqliteConnection Open()
    {
        var con = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, DefaultTimeout = 10, Pooling = false }.ToString());
        con.Open();
        EnsureSchema(con);
        return con;
    }

    private void EnsureSchema(SqliteConnection con)
    {
        if (_ready) return;
        lock (_initLock)
        {
            if (_ready) return;
            Exec(con, "PRAGMA journal_mode=WAL;");
            using (var cmd = con.CreateCommand())
            {
                cmd.CommandText = "PRAGMA user_version;";
                var version = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                if (version < 1)
                {
                    Exec(con, """
                        CREATE TABLE IF NOT EXISTS inbox (
                          id INTEGER PRIMARY KEY AUTOINCREMENT,
                          received_at TEXT NOT NULL,
                          session TEXT NOT NULL,
                          chat_id TEXT NOT NULL,
                          message_id TEXT,
                          is_owner INTEGER NOT NULL DEFAULT 0,
                          payload TEXT NOT NULL,
                          status TEXT NOT NULL DEFAULT 'pending',   -- pending, processing, done, failed, expired
                          attempts INTEGER NOT NULL DEFAULT 0,
                          started_at TEXT,
                          finished_at TEXT,
                          error TEXT
                        );
                        CREATE UNIQUE INDEX IF NOT EXISTS inbox_message ON inbox(session, message_id) WHERE message_id IS NOT NULL;
                        CREATE INDEX IF NOT EXISTS inbox_status ON inbox(status, is_owner, id);
                        CREATE TABLE IF NOT EXISTS reminders (
                          id INTEGER PRIMARY KEY AUTOINCREMENT,
                          created_at TEXT NOT NULL,
                          session TEXT NOT NULL,
                          chat_id TEXT NOT NULL,
                          text TEXT NOT NULL,
                          due_at TEXT NOT NULL,
                          repeat TEXT,                              -- null, daily, weekly:<0-6 Sunday=0>
                          voice INTEGER NOT NULL DEFAULT 0,
                          status TEXT NOT NULL DEFAULT 'active',    -- active, done, cancelled
                          sent_count INTEGER NOT NULL DEFAULT 0,
                          last_sent_at TEXT,
                          cancelled_at TEXT
                        );
                        CREATE INDEX IF NOT EXISTS reminders_due ON reminders(status, due_at);
                        PRAGMA user_version = 1;
                        """);
                }
            }
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch (IOException) { }
            }
            _ready = true;
        }
    }

    private static void Exec(SqliteConnection con, string sql)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static SqliteCommand Cmd(SqliteConnection con, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    // ------------------------------------------------------------------ inbox

    /// <summary>Stores an incoming message. False if the same message was already stored (OpenWA retry).</summary>
    public bool Enqueue(string session, string chatId, string? messageId, bool isOwner, string payload)
    {
        using var con = Open();
        using var cmd = Cmd(con, """
            INSERT INTO inbox (received_at, session, chat_id, message_id, is_owner, payload)
            VALUES ($t, $s, $c, $m, $o, $p) ON CONFLICT DO NOTHING
            """, ("$t", Now), ("$s", session), ("$c", chatId), ("$m", string.IsNullOrEmpty(messageId) ? null : messageId),
            ("$o", isOwner ? 1 : 0), ("$p", payload));
        return cmd.ExecuteNonQuery() == 1;
    }

    /// <summary>Takes the next message to handle, the owner's first, and marks it as being processed.</summary>
    public InboxItem? Claim()
    {
        using var con = Open();
        using var tx = con.BeginTransaction(deferred: false);
        InboxItem? item = null;
        using (var cmd = Cmd(con, """
            SELECT id, session, chat_id, message_id, is_owner, payload, attempts, received_at FROM inbox
            WHERE status = 'pending' ORDER BY is_owner DESC, id LIMIT 1
            """))
        {
            cmd.Transaction = tx;
            using var r = cmd.ExecuteReader();
            if (r.Read())
                item = new InboxItem(r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    r.GetInt64(4) == 1, r.GetString(5), r.GetInt32(6) + 1, r.GetString(7));
        }
        if (item is null) return null;
        using (var upd = Cmd(con, "UPDATE inbox SET status = 'processing', attempts = attempts + 1, started_at = $t WHERE id = $id",
            ("$t", Now), ("$id", item.Id)))
        {
            upd.Transaction = tx;
            upd.ExecuteNonQuery();
        }
        tx.Commit();
        return item;
    }

    public void Complete(long id)
    {
        using var con = Open();
        using var cmd = Cmd(con, "UPDATE inbox SET status = 'done', finished_at = $t, error = NULL WHERE id = $id", ("$t", Now), ("$id", id));
        cmd.ExecuteNonQuery();
    }

    /// <summary>A failed attempt: back in the queue, or given up after <see cref="MaxAttempts"/>. True if given up.</summary>
    public bool Fail(long id, string error)
    {
        using var con = Open();
        using var cmd = Cmd(con, """
            UPDATE inbox SET status = CASE WHEN attempts >= $max THEN 'failed' ELSE 'pending' END,
                             finished_at = $t, error = $e WHERE id = $id
            RETURNING status
            """, ("$max", MaxAttempts), ("$t", Now), ("$e", error.Length > 500 ? error[..500] : error), ("$id", id));
        return (cmd.ExecuteScalar() as string) == "failed";
    }

    /// <summary>Marks a message as failed without retrying it. Always true.</summary>
    public bool GiveUp(long id, string error)
    {
        using var con = Open();
        using var cmd = Cmd(con, "UPDATE inbox SET status = 'failed', finished_at = $t, error = $e WHERE id = $id",
            ("$t", Now), ("$e", error), ("$id", id));
        cmd.ExecuteNonQuery();
        return true;
    }

    /// <summary>
    /// At start-up: messages interrupted by a restart go back in the queue; messages older than maxAge
    /// are not handled any more (an old command could be out of place). Returns (requeued, expired).
    /// </summary>
    public (int Requeued, int Expired, IReadOnlyList<InboxItem> ExpiredItems) Recover(TimeSpan maxAge)
    {
        using var con = Open();
        int requeued;
        using (var cmd = Cmd(con, """
            UPDATE inbox SET status = CASE WHEN attempts >= $max THEN 'failed' ELSE 'pending' END,
                             error = 'interrupted by a restart' WHERE status = 'processing'
            """, ("$max", MaxAttempts)))
        {
            requeued = cmd.ExecuteNonQuery();
        }
        var limit = Iso(_clock.GetUtcNow() - maxAge);
        var expired = new List<InboxItem>();
        using (var cmd = Cmd(con, """
            UPDATE inbox SET status = 'expired', finished_at = $t WHERE status = 'pending' AND received_at < $limit
            RETURNING id, session, chat_id, message_id, is_owner, payload, attempts, received_at
            """, ("$t", Now), ("$limit", limit)))
        {
            using var r = cmd.ExecuteReader();
            while (r.Read())
                expired.Add(new InboxItem(r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    r.GetInt64(4) == 1, r.GetString(5), r.GetInt32(6), r.GetString(7)));
        }
        return (requeued, expired.Count, expired);
    }

    /// <summary>Forgets handled messages after a while: they hold message text and media.</summary>
    public int Purge(TimeSpan keep)
    {
        using var con = Open();
        using var cmd = Cmd(con, "DELETE FROM inbox WHERE status IN ('done', 'failed', 'expired') AND received_at < $limit",
            ("$limit", Iso(_clock.GetUtcNow() - keep)));
        return cmd.ExecuteNonQuery();
    }

    public int PendingCount()
    {
        using var con = Open();
        using var cmd = Cmd(con, "SELECT COUNT(*) FROM inbox WHERE status IN ('pending', 'processing')");
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // ------------------------------------------------------------------ reminders

    public long AddReminder(string session, string chatId, string text, DateTimeOffset dueAt, string? repeat, bool voice)
    {
        using var con = Open();
        using var cmd = Cmd(con, """
            INSERT INTO reminders (created_at, session, chat_id, text, due_at, repeat, voice)
            VALUES ($t, $s, $c, $x, $d, $r, $v) RETURNING id
            """, ("$t", Now), ("$s", session), ("$c", chatId), ("$x", text), ("$d", Iso(dueAt)), ("$r", repeat), ("$v", voice ? 1 : 0));
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private const string ReminderColumns = "id, session, chat_id, text, due_at, repeat, voice, status, sent_count, last_sent_at";

    private static Reminder ReadReminder(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3),
        ParseIso(r.GetString(4)), r.IsDBNull(5) ? null : r.GetString(5), r.GetInt64(6) == 1, r.GetString(7), r.GetInt32(8),
        r.IsDBNull(9) ? null : ParseIso(r.GetString(9)));

    private List<Reminder> QueryReminders(string where, params (string, object?)[] args)
    {
        using var con = Open();
        using var cmd = Cmd(con, $"SELECT {ReminderColumns} FROM reminders WHERE {where}", args);
        using var r = cmd.ExecuteReader();
        var list = new List<Reminder>();
        while (r.Read()) list.Add(ReadReminder(r));
        return list;
    }

    public IReadOnlyList<Reminder> ActiveReminders(string chatId) =>
        QueryReminders("status = 'active' AND chat_id = $c ORDER BY due_at", ("$c", chatId));

    public IReadOnlyList<Reminder> DueReminders() =>
        QueryReminders("status = 'active' AND due_at <= $now ORDER BY due_at", ("$now", Now));

    public Reminder? GetReminder(long id) => QueryReminders("id = $id", ("$id", id)).FirstOrDefault();

    /// <summary>The reminder sent most recently to the chat, for "rimanda".</summary>
    public Reminder? LastSent(string chatId, TimeSpan within) =>
        QueryReminders("chat_id = $c AND last_sent_at >= $since ORDER BY last_sent_at DESC LIMIT 1",
            ("$c", chatId), ("$since", Iso(_clock.GetUtcNow() - within))).FirstOrDefault();

    /// <summary>After sending: a repeating reminder moves to its next time, a single one is done.</summary>
    public void MarkSent(long id, DateTimeOffset? next)
    {
        using var con = Open();
        using var cmd = Cmd(con, """
            UPDATE reminders SET sent_count = sent_count + 1, last_sent_at = $t,
                   status = CASE WHEN $next IS NULL THEN 'done' ELSE 'active' END,
                   due_at = COALESCE($next, due_at)
            WHERE id = $id
            """, ("$t", Now), ("$next", next is null ? null : Iso(next.Value)), ("$id", id));
        cmd.ExecuteNonQuery();
    }

    public bool Cancel(long id, string chatId)
    {
        using var con = Open();
        using var cmd = Cmd(con, "UPDATE reminders SET status = 'cancelled', cancelled_at = $t WHERE id = $id AND chat_id = $c AND status = 'active'",
            ("$t", Now), ("$id", id), ("$c", chatId));
        return cmd.ExecuteNonQuery() == 1;
    }

    /// <summary>Snooze: a single reminder becomes active again at the new time; a repeating one gets a one-off copy.</summary>
    public long Snooze(Reminder r, DateTimeOffset at)
    {
        if (r.Repeat is null)
        {
            using var con = Open();
            using var cmd = Cmd(con, "UPDATE reminders SET status = 'active', due_at = $d WHERE id = $id", ("$d", Iso(at)), ("$id", r.Id));
            cmd.ExecuteNonQuery();
            return r.Id;
        }
        return AddReminder(r.Session, r.ChatId, r.Text, at, null, r.Voice);
    }
}
