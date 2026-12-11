using OpenWA.Agent.Infrastructure.Reminders;
using OpenWA.Agent.Infrastructure.Security;
using OpenWA.Agent.Infrastructure.Triage;

/// <summary>Every 15 seconds sends the reminders and triage summaries that are due and reports an expired MFA session.</summary>
public sealed class TriageWorker : BackgroundService
{
    private readonly TriageService _triage;
    private readonly OwnerGate _gate;
    private readonly TriageSettingsProvider _settings;
    private readonly ReminderService _reminders;
    private readonly ILogger<TriageWorker> _logger;

    public TriageWorker(TriageService triage, OwnerGate gate, TriageSettingsProvider settings, ReminderService reminders,
        ILogger<TriageWorker> logger)
    {
        _reminders = reminders;
        _triage = triage;
        _gate = gate;
        _settings = settings;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await _reminders.ProcessDueAsync(stoppingToken);
                await _triage.ProcessDueAsync(stoppingToken);
                await _gate.CheckExpiryAsync(_settings.Get(), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Triage worker iteration failed");
            }
        }
    }
}
