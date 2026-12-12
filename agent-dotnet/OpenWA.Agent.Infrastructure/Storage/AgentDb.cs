using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using OpenWA.Agent.Core;

namespace OpenWA.Agent.Infrastructure.Storage;

public sealed record InboxItem(long Id, string Session, string ChatId, string? MessageId, bool IsOwner, string Payload, int Attempts,
    string ReceivedAt);

/// <param name="Ours">False for software the owner said is not one of his projects (asked once).</param>
public sealed record Project(long Id, string Name, bool Ours, string? Repo);

public sealed record N8nQuestion(long Code, DateTimeOffset CreatedAt, string Source, string? Qid, string Text, List<string>? Options,
    string Callback, string Status);

public sealed record BlacklistEntry(string Number, DateTimeOffset AddedAt, string Source, string? Reason, string? Sample);

public sealed record Reminder(long Id, string Session, string ChatId, string Text, DateTimeOffset DueAt, string? Repeat, bool Voice,
    string Status, int SentCount, DateTimeOffset? LastSentAt);

/// <summary>
/// The agent's working data in SQLite (agent.db, separate from the append-only audit):
/// the inbox, so no message is lost when the agent restarts, the owner's reminders, the projects and which
/// contacts ask about them.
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
                if (version < 2)
                {
                    Exec(con, """
                        CREATE TABLE IF NOT EXISTS projects (
                          id INTEGER PRIMARY KEY AUTOINCREMENT,
                          name TEXT NOT NULL UNIQUE COLLATE NOCASE,
                          ours INTEGER NOT NULL DEFAULT 1,          -- 0 = software of others (asked once, not ours)
                          repo TEXT,                                -- owner/repo on GitHub
                          created_at TEXT NOT NULL,
                          source TEXT                               -- settings, owner, ...
                        );
                        CREATE TABLE IF NOT EXISTS contact_projects (
                          chat_id TEXT NOT NULL,
                          project_id INTEGER NOT NULL REFERENCES projects(id),
                          created_at TEXT NOT NULL,
                          source TEXT,
                          PRIMARY KEY (chat_id, project_id)
                        );
                        CREATE TABLE IF NOT EXISTS kv (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                        PRAGMA user_version = 2;
                        """);
                }
                if (version < 3)
                {
                    Exec(con, """
                        CREATE TABLE IF NOT EXISTS blacklist (
                          number TEXT PRIMARY KEY,                  -- digits only, e.g. 393331234567
                          chat_id TEXT,
                          added_at TEXT NOT NULL,
                          source TEXT NOT NULL,                     -- auto-spam | owner | dashboard
                          reason TEXT,
                          sample TEXT                               -- the message that caused it, shortened
                        );
                        PRAGMA user_version = 3;
                        """);
                }
                if (version < 4)
                {
                    Exec(con, """
                        CREATE TABLE IF NOT EXISTS n8n_questions (
                          code INTEGER PRIMARY KEY AUTOINCREMENT,
                          created_at TEXT NOT NULL,
                          source TEXT NOT NULL,                     -- the flow, as it calls itself
                          qid TEXT,                                 -- the flow's own id, sent back with the answer
                          text TEXT NOT NULL,
                          options TEXT,                             -- JSON array, null = free answer
                          callback TEXT NOT NULL,                   -- n8n webhook the answer goes to
                          status TEXT NOT NULL DEFAULT 'open',      -- open | answered | expired
                          answer TEXT,
                          answered_at TEXT
                        );
                        PRAGMA user_version = 4;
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

    // ------------------------------------------------------------------ projects

    private static Project ReadProject(SqliteDataReader r) =>
        new(r.GetInt64(0), r.GetString(1), r.GetInt64(2) == 1, r.IsDBNull(3) ? null : r.GetString(3));

    public IReadOnlyList<Project> Projects()
    {
        using var con = Open();
        using var cmd = Cmd(con, "SELECT id, name, ours, repo FROM projects ORDER BY ours DESC, name");
        using var r = cmd.ExecuteReader();
        var list = new List<Project>();
        while (r.Read()) list.Add(ReadProject(r));
        return list;
    }

    public Project? FindProject(string name)
    {
        using var con = Open();
        using var cmd = Cmd(con, "SELECT id, name, ours, repo FROM projects WHERE name = $n COLLATE NOCASE", ("$n", name.Trim()));
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadProject(r) : null;
    }

    /// <summary>Adds a project, or updates whether it is ours if it exists. Returns it.</summary>
    public Project UpsertProject(string name, bool ours, string? repo, string source)
    {
        using (var con = Open())
        using (var cmd = Cmd(con, """
            INSERT INTO projects (name, ours, repo, created_at, source) VALUES ($n, $o, $r, $t, $s)
            ON CONFLICT(name) DO UPDATE SET ours = excluded.ours, repo = COALESCE(excluded.repo, projects.repo)
            """, ("$n", name.Trim()), ("$o", ours ? 1 : 0), ("$r", repo), ("$t", Now), ("$s", source)))
        {
            cmd.ExecuteNonQuery();
        }
        return FindProject(name)!;
    }

    public bool SetProjectRepo(string name, string repo)
    {
        using var con = Open();
        using var cmd = Cmd(con, "UPDATE projects SET repo = $r WHERE name = $n COLLATE NOCASE", ("$r", repo), ("$n", name.Trim()));
        return cmd.ExecuteNonQuery() == 1;
    }

    /// <summary>Our projects this contact has asked about before.</summary>
    public IReadOnlyList<Project> ContactProjects(string chatId)
    {
        using var con = Open();
        using var cmd = Cmd(con, """
            SELECT p.id, p.name, p.ours, p.repo FROM contact_projects c JOIN projects p ON p.id = c.project_id
            WHERE c.chat_id = $c AND p.ours = 1 ORDER BY c.created_at DESC
            """, ("$c", chatId));
        using var r = cmd.ExecuteReader();
        var list = new List<Project>();
        while (r.Read()) list.Add(ReadProject(r));
        return list;
    }

    public void LinkContact(string chatId, long projectId, string source)
    {
        using var con = Open();
        using var cmd = Cmd(con, "INSERT INTO contact_projects (chat_id, project_id, created_at, source) VALUES ($c, $p, $t, $s) ON CONFLICT DO NOTHING",
            ("$c", chatId), ("$p", projectId), ("$t", Now), ("$s", source));
        cmd.ExecuteNonQuery();
    }

    public int ContactCount(long projectId)
    {
        using var con = Open();
        using var cmd = Cmd(con, "SELECT COUNT(*) FROM contact_projects WHERE project_id = $p", ("$p", projectId));
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // ------------------------------------------------------------------ blacklist

    public bool IsBlacklisted(string number)
    {
        if (number.Length == 0) return false;
        using var con = Open();
        using var cmd = Cmd(con, "SELECT 1 FROM blacklist WHERE number = $n", ("$n", number));
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>Adds the number; false if it was already there.</summary>
    public bool Blacklist(string number, string? chatId, string source, string? reason, string? sample)
    {
        using var con = Open();
        using var cmd = Cmd(con, """
            INSERT INTO blacklist (number, chat_id, added_at, source, reason, sample) VALUES ($n, $c, $t, $s, $r, $m)
            ON CONFLICT(number) DO NOTHING
            """, ("$n", number), ("$c", chatId), ("$t", Now), ("$s", source), ("$r", reason),
            ("$m", sample is null ? null : sample.Length > 200 ? sample[..200] + "…" : sample));
        return cmd.ExecuteNonQuery() == 1;
    }

    public bool Unblacklist(string number)
    {
        using var con = Open();
        using var cmd = Cmd(con, "DELETE FROM blacklist WHERE number = $n", ("$n", number));
        return cmd.ExecuteNonQuery() == 1;
    }

    public IReadOnlyList<BlacklistEntry> BlacklistEntries(DateTimeOffset? since = null)
    {
        using var con = Open();
        using var cmd = Cmd(con, "SELECT number, added_at, source, reason, sample FROM blacklist WHERE added_at >= $s ORDER BY added_at DESC",
            ("$s", since is { } x ? Iso(x) : ""));
        using var r = cmd.ExecuteReader();
        var list = new List<BlacklistEntry>();
        while (r.Read())
            list.Add(new(r.GetString(0), ParseIso(r.GetString(1)), r.GetString(2),
                r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
        return list;
    }

    /// <summary>The WhatsApp session of the owner's latest message: where proactive messages go if nothing better is known.</summary>
    public string? LastSession()
    {
        using var con = Open();
        using var cmd = Cmd(con, "SELECT session FROM inbox WHERE is_owner = 1 ORDER BY id DESC LIMIT 1");
        return cmd.ExecuteScalar() as string;
    }

    // ------------------------------------------------------------------ n8n questions

    public long AddN8nQuestion(string source, string? qid, string text, IReadOnlyList<string>? options, string callback)
    {
        using var con = Open();
        using var cmd = Cmd(con, """
            INSERT INTO n8n_questions (created_at, source, qid, text, options, callback) VALUES ($t, $s, $q, $x, $o, $c);
            SELECT last_insert_rowid();
            """, ("$t", Now), ("$s", source), ("$q", qid), ("$x", text),
            ("$o", options is null ? null : System.Text.Json.JsonSerializer.Serialize(options)), ("$c", callback));
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public N8nQuestion? GetN8nQuestion(long code)
    {
        using var con = Open();
        using var cmd = Cmd(con, "SELECT code, created_at, source, qid, text, options, callback, status FROM n8n_questions WHERE code = $c", ("$c", code));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new(r.GetInt64(0), ParseIso(r.GetString(1)), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4),
            r.IsDBNull(5) ? null : System.Text.Json.JsonSerializer.Deserialize<List<string>>(r.GetString(5)), r.GetString(6), r.GetString(7));
    }

    public IReadOnlyList<long> OpenN8nQuestions()
    {
        using var con = Open();
        using var cmd = Cmd(con, "SELECT code FROM n8n_questions WHERE status = 'open' ORDER BY code DESC");
        using var r = cmd.ExecuteReader();
        var list = new List<long>();
        while (r.Read()) list.Add(r.GetInt64(0));
        return list;
    }

    /// <summary>Marks an open question answered; false if it was not open any more.</summary>
    public bool AnswerN8nQuestion(long code, string answer)
    {
        using var con = Open();
        using var cmd = Cmd(con, "UPDATE n8n_questions SET status = 'answered', answer = $a, answered_at = $t WHERE code = $c AND status = 'open'",
            ("$a", answer), ("$t", Now), ("$c", code));
        return cmd.ExecuteNonQuery() == 1;
    }

    public void ReopenN8nQuestion(long code)
    {
        using var con = Open();
        using var cmd = Cmd(con, "UPDATE n8n_questions SET status = 'open', answer = NULL, answered_at = NULL WHERE code = $c", ("$c", code));
        cmd.ExecuteNonQuery();
    }

    public int ExpireN8nQuestions(TimeSpan maxAge)
    {
        using var con = Open();
        using var cmd = Cmd(con, "UPDATE n8n_questions SET status = 'expired' WHERE status = 'open' AND created_at < $t",
            ("$t", Iso(_clock.GetUtcNow() - maxAge)));
        return cmd.ExecuteNonQuery();
    }

    // ------------------------------------------------------------------ settings kept across restarts

    public string? Get(string key)
    {
        using var con = Open();
        using var cmd = Cmd(con, "SELECT value FROM kv WHERE key = $k", ("$k", key));
        return cmd.ExecuteScalar() as string;
    }

    public void Set(string key, string value)
    {
        using var con = Open();
        using var cmd = Cmd(con, "INSERT INTO kv (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            ("$k", key), ("$v", value));
        cmd.ExecuteNonQuery();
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
