using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using OpenWA.Agent.Infrastructure.Audit;
using OpenWA.Agent.Infrastructure.Media;
using OpenWA.Agent.Infrastructure.Storage;
using OpenWA.Agent.Infrastructure.Triage;

namespace OpenWA.Agent.Infrastructure.Reminders;

/// <summary>
/// The owner's reminders, kept in agent.db so they survive restarts. Creating one needs no "sì" (it only
/// sends a message to the owner), but the time understood is always repeated back. A reminder is sent even
/// when the MFA session has expired: it goes only to the owner's number. Everything is audited.
/// </summary>
public sealed partial class ReminderService
{
    /// <summary>A reminder this late is still sent, saying when it was due.</summary>
    private static readonly TimeSpan LateNotice = TimeSpan.FromMinutes(2);
    public const int MaxActive = 100;

    private readonly AgentDb _db;
    private readonly WhatsAppSender _whatsApp;
    private readonly MediaService _media;
    private readonly TriageSettingsProvider _settings;
    private readonly AuditLog _audit;
    private readonly TimeProvider _clock;
    private readonly ILogger<ReminderService> _logger;
    // A reminder that could not be sent waits a little before the next try (WhatsApp may be reconnecting).
    private readonly Dictionary<long, DateTimeOffset> _retryAfter = new();

    public ReminderService(AgentDb db, WhatsAppSender whatsApp, MediaService media, TriageSettingsProvider settings, AuditLog audit,
        TimeProvider clock, ILogger<ReminderService> logger)
    {
        _db = db;
        _whatsApp = whatsApp;
        _media = media;
        _settings = settings;
        _audit = audit;
        _clock = clock;
        _logger = logger;
    }

    [GeneratedRegex(@"^\s*(?:i\s+miei\s+)?promemoria\s*\??\s*$|^\s*(?:che\s+)?promemoria\s+(?:ho|ci\s+sono)\s*\??\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ListRx();

    [GeneratedRegex(@"^\s*(?:cancella|elimina|togli|annulla)\s+(?:il\s+)?promemoria\s+#?(\d{1,6})\s*[.!]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex CancelRx();

    [GeneratedRegex(@"^\s*(?:rimanda|posticipa|rimandalo|ricordamelo)(?:\s+(?:di|tra|fra))?(?:\s+(\d{1,4})\s*(minuti|minuto|min|ore|ora))?\s*[.!]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SnoozeRx();

    /// <summary>
    /// List, cancel, snooze, or a reminder request whose time the parser understands. False if the text is
    /// none of these, so the caller can try the model (which may still recognise a reminder).
    /// </summary>
    public async Task<bool> TryHandleAsync(string session, string chatId, string text, bool voice, Func<string, Task> say)
    {
        var now = _clock.GetUtcNow();
        if (ListRx().IsMatch(text))
        {
            await say(ListText(chatId, now));
            return true;
        }
        if (CancelRx().Match(text) is { Success: true } c)
        {
            var id = long.Parse(c.Groups[1].Value, CultureInfo.InvariantCulture);
            var r = _db.GetReminder(id);
            var ok = r is not null && _db.Cancel(id, chatId);
            await _audit.LogAsync("owner", "reminder.cancel", ok ? $"Cancellato #{id}: {r!.Text}" : $"Promemoria #{id} non trovato",
                new { id }, ok ? "ok" : "not_found");
            await say(ok ? $"🗑️ Cancellato il promemoria #{id} «{r!.Text}»." : $"Non ho nessun promemoria #{id} attivo. Scrivi «promemoria» per vederli.");
            return true;
        }
        if (SnoozeRx().Match(text) is { Success: true } sn && _db.LastSent(chatId, TimeSpan.FromHours(2)) is { } last)
        {
            var amount = sn.Groups[1].Success ? int.Parse(sn.Groups[1].Value, CultureInfo.InvariantCulture) : 10;
            var span = sn.Groups[2].Value.StartsWith("or", StringComparison.OrdinalIgnoreCase) ? TimeSpan.FromHours(amount) : TimeSpan.FromMinutes(amount);
            if (span <= TimeSpan.Zero || span > TimeSpan.FromDays(7)) span = TimeSpan.FromMinutes(10);
            var at = now + span;
            var id = _db.Snooze(last, at);
            await _audit.LogAsync("owner", "reminder.snooze", $"Rimandato «{last.Text}» a {ReminderParser.Describe(at, null, now)}",
                new { id, from = last.Id, due = AgentDb.Iso(at) }, "ok");
            await say($"⏰ Ok, te lo ricordo di nuovo {ReminderParser.Describe(at, null, now)}: «{last.Text}».");
            return true;
        }
        if (ReminderParser.Parse(text, now) is { } request)
        {
            await CreateAsync(session, chatId, request, voice, "regex", say);
            return true;
        }
        return false;
    }

    public async Task CreateAsync(string session, string chatId, ReminderRequest request, bool voice, string source, Func<string, Task> say)
    {
        var now = _clock.GetUtcNow();
        if (_db.ActiveReminders(chatId).Count >= MaxActive)
        {
            await say($"Hai già {MaxActive} promemoria attivi: cancellane qualcuno prima (scrivi «promemoria»).");
            return;
        }
        var id = _db.AddReminder(session, chatId, request.Text, request.DueAt, request.Repeat, voice);
        var when = ReminderParser.Describe(request.DueAt, request.Repeat, now);
        await _audit.LogAsync("owner", "reminder.create", $"#{id} {when}: {request.Text}",
            new { id, due = AgentDb.Iso(request.DueAt), repeat = request.Repeat, voice, source }, "ok");
        await say($"⏰ Fatto: ti ricordo «{request.Text}» {when}. (promemoria #{id}, «cancella promemoria {id}» per toglierlo)");
    }

    private string ListText(string chatId, DateTimeOffset now)
    {
        var list = _db.ActiveReminders(chatId);
        if (list.Count == 0) return "Non hai promemoria attivi. Esempio: «ricordami tra 20 minuti di chiamare Marco».";
        var sb = new StringBuilder($"⏰ I tuoi promemoria ({list.Count}):\n");
        foreach (var r in list)
            sb.Append($"#{r.Id} {ReminderParser.Describe(r.DueAt, r.Repeat, now)} — {r.Text}\n");
        sb.Append("Per toglierne uno: «cancella promemoria N».");
        return sb.ToString();
    }

    /// <summary>Sends the reminders that are due (also those missed while the agent was off).</summary>
    public async Task ProcessDueAsync(CancellationToken ct)
    {
        var due = _db.DueReminders();
        if (due.Count == 0) return;
        var dryRun = _settings.Get().DryRun;
        foreach (var r in due)
        {
            ct.ThrowIfCancellationRequested();
            var now = _clock.GetUtcNow();
            if (_retryAfter.TryGetValue(r.Id, out var wait) && wait > now) continue;
            var late = now - r.DueAt;
            var message = $"⏰ Promemoria: {r.Text}" + (late > LateNotice ? $"\n(era per {ReminderParser.Describe(r.DueAt, null, now)}, l'agent era fermo)" : "");
            AuditLog.BeginRequest();
            try
            {
                var sentAsVoice = false;
                if (r.Voice && _media.CanSpeak)
                {
                    try
                    {
                        if (await _media.SpeakAsync("Promemoria: " + r.Text, ct) is { } ogg)
                        {
                            await _whatsApp.SendVoiceAsync(r.Session, r.ChatId, ogg, "Promemoria: " + r.Text, dryRun, ct);
                            sentAsVoice = true;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning("Reminder voice note failed, sending text: {Error}", ex.Message);
                    }
                }
                // Always also as text when late, so the delay is visible; otherwise text only if the voice note failed.
                if (!sentAsVoice || late > LateNotice) await _whatsApp.SendAsync(r.Session, r.ChatId, message, dryRun, ct);

                DateTimeOffset? next = r.Repeat is null ? null : ReminderParser.NextAfterSent(r.Repeat, r.DueAt, now);
                _db.MarkSent(r.Id, next);
                _retryAfter.Remove(r.Id);
                await _audit.LogAsync("agent", "reminder.sent", $"#{r.Id}: {r.Text}",
                    new { id = r.Id, due = AgentDb.Iso(r.DueAt), late_s = (int)Math.Max(0, late.TotalSeconds), voice = sentAsVoice,
                        next = next is null ? null : AgentDb.Iso(next.Value) }, "sent");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Left due: retried after 2 minutes, e.g. while WhatsApp reconnects.
                _logger.LogWarning("Reminder #{Id} not sent: {Error}", r.Id, ex.Message);
                _retryAfter[r.Id] = now + TimeSpan.FromMinutes(2);
                await _audit.LogAsync("agent", "reminder.sent", $"#{r.Id} non inviato: {ex.Message}", new { id = r.Id }, "error");
            }
        }
    }

    public static string HelpText =>
        "Promemoria:\n" +
        "• ricordami tra 20 minuti di …  /  domani alle 9 …  /  ogni lunedì alle 8 …\n" +
        "• promemoria — elenco\n" +
        "• cancella promemoria N\n" +
        "• rimanda [di 15 minuti] — dopo che ti è arrivato";
}
