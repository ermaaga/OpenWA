using System.Text.Json;
using OpenWA.Agent.Core;
using OpenWA.Agent.Infrastructure.Audit;
using OpenWA.Agent.Infrastructure.Storage;
using OpenWA.Agent.Infrastructure.Triage;

/// <summary>
/// Handles the stored messages one at a time, the owner's first. A message interrupted by a restart is
/// taken up again when the agent starts; one older than <see cref="MaxAge"/> is not run any more (an old
/// command could be out of place) and the owner is told. Handled messages are forgotten after two days.
/// </summary>
public sealed class InboxWorker : BackgroundService
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(1);
    private static readonly TimeSpan PerMessageTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Keep = TimeSpan.FromDays(2);

    private readonly AgentDb _db;
    private readonly InboxSignal _signal;
    private readonly TriageService _triage;
    private readonly WhatsAppSender _whatsApp;
    private readonly TriageSettingsProvider _settings;
    private readonly AuditLog _audit;
    private readonly ILogger<InboxWorker> _logger;

    public InboxWorker(AgentDb db, InboxSignal signal, TriageService triage, WhatsAppSender whatsApp, TriageSettingsProvider settings,
        AuditLog audit, ILogger<InboxWorker> logger)
    {
        _db = db;
        _signal = signal;
        _triage = triage;
        _whatsApp = whatsApp;
        _settings = settings;
        _audit = audit;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverAsync(stoppingToken);
        var lastPurge = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                while (!stoppingToken.IsCancellationRequested && _db.Claim() is { } item)
                    await ProcessAsync(item, stoppingToken);
                if (DateTimeOffset.UtcNow - lastPurge > TimeSpan.FromHours(6))
                {
                    var purged = _db.Purge(Keep);
                    if (purged > 0) _logger.LogInformation("Inbox: {Count} old messages forgotten", purged);
                    lastPurge = DateTimeOffset.UtcNow;
                }
                await _signal.WaitAsync(TimeSpan.FromSeconds(30), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Inbox worker iteration failed");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task RecoverAsync(CancellationToken ct)
    {
        var (requeued, expired, items) = _db.Recover(MaxAge);
        var pending = _db.PendingCount();
        if (requeued > 0 || expired > 0 || pending > 0)
        {
            _logger.LogInformation("Inbox: {Requeued} interrupted messages taken up again, {Expired} too old, {Pending} waiting", requeued, expired, pending);
            await _audit.LogAsync("system", "inbox.recovered", $"Ripresi {requeued} messaggi interrotti, {pending} in coda, {expired} troppo vecchi",
                new { requeued, expired, pending });
        }
        var s = _settings.Get();
        foreach (var item in items.Where(i => i.IsOwner))
        {
            var text = Text(item);
            await _audit.LogAsync("system", "inbox.expired", $"Messaggio non eseguito perché troppo vecchio: {text}", new { id = item.Id }, "expired");
            try
            {
                var at = AgentDb.ParseIso(item.ReceivedAt);
                await _whatsApp.SendAsync(item.Session, item.ChatId,
                    $"⚠️ Mentre ero fermo mi hai scritto «{text}» (alle {OpenWA.Agent.Infrastructure.Security.OwnerGate.Local(at)}). " +
                    "È passata più di un'ora e non l'ho eseguito: ripetilo se ti serve ancora.", s.DryRun, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Inbox: notice about an expired message not sent: {Error}", ex.Message);
            }
        }
    }

    private async Task ProcessAsync(InboxItem item, CancellationToken stoppingToken)
    {
        WebhookPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<WebhookPayload>(item.Payload, JsonSerializerOptions.Web);
        }
        catch (JsonException ex)
        {
            _db.Fail(item.Id, "unreadable payload: " + ex.Message);
            return;
        }
        if (payload is null)
        {
            _db.Complete(item.Id);
            return;
        }
        if (item.Attempts > 1)
            await _audit.LogAsync("system", "inbox.retry", $"Nuovo tentativo ({item.Attempts}) per un messaggio interrotto", new { id = item.Id });

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        cts.CancelAfter(PerMessageTimeout);
        try
        {
            await _triage.HandleIncomingAsync(item.Session, payload, cts.Token);
            _db.Complete(item.Id);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down: left "processing", taken up again at the next start.
            throw;
        }
        catch (Exception ex)
        {
            var timeout = ex is OperationCanceledException;
            var error = timeout ? $"timeout after {PerMessageTimeout.TotalMinutes:0} minutes" : ex.Message;
            _logger.LogError(ex, "Inbox: message {Id} failed (attempt {Attempt})", item.Id, item.Attempts);
            // A timeout is not retried: the message may have been half handled already.
            var gaveUp = timeout ? _db.GiveUp(item.Id, error) : _db.Fail(item.Id, error);
            if (!gaveUp) return;
            await _audit.LogAsync("system", "inbox.failed", $"Messaggio non gestito: {error}", new { id = item.Id, attempts = item.Attempts }, "error");
            if (item.IsOwner)
            {
                try
                {
                    await _whatsApp.SendAsync(item.Session, item.ChatId,
                        $"⚠️ Non sono riuscito a gestire il tuo messaggio «{Text(item)}». Riprova tra poco.", _settings.Get().DryRun, stoppingToken);
                }
                catch (Exception sendError) when (sendError is not OperationCanceledException)
                {
                    _logger.LogWarning("Inbox: failure notice not sent: {Error}", sendError.Message);
                }
            }
        }
    }

    private static string Text(InboxItem item)
    {
        try
        {
            var p = JsonSerializer.Deserialize<WebhookPayload>(item.Payload, JsonSerializerOptions.Web);
            var t = p is null ? "" : TriageService.MessageText(p);
            return t.Length > 80 ? t[..80] + "…" : t;
        }
        catch (JsonException)
        {
            return "…";
        }
    }
}
