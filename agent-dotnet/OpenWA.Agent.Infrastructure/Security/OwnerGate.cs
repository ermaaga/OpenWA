using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using OpenWA.Agent.Core;
using OpenWA.Agent.Infrastructure.Audit;
using OpenWA.Agent.Infrastructure.Triage;

namespace OpenWA.Agent.Infrastructure.Security;

/// <summary>
/// Stands between the owner's messages and the commands. With owner_auth enabled:
/// "auth 123456" opens a session, "esci" closes it, "sessione" tells its state; any other message
/// goes through only while a session is open. Every step is written to the audit.
/// </summary>
public sealed partial class OwnerGate
{
    private readonly OwnerAuthService _auth;
    private readonly WhatsAppSender _whatsApp;
    private readonly AuditLog _audit;
    private readonly ILogger<OwnerGate> _logger;
    /// <summary>Session and chat the owner last wrote from: where the "session expired" notice goes.</summary>
    private (string Session, string Chat)? _lastOwnerChannel;

    public OwnerGate(OwnerAuthService auth, WhatsAppSender whatsApp, AuditLog audit, ILogger<OwnerGate> logger)
    {
        _auth = auth;
        _whatsApp = whatsApp;
        _audit = audit;
        _logger = logger;
    }

    [GeneratedRegex(@"^\s*(?:auth|mfa|codice)\s*[:=]?\s*(\d{6})\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthRx();

    [GeneratedRegex(@"^\s*(?:esci|logout|chiudi\s+(?:la\s+)?sessione)\s*[.!]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex LogoutRx();

    [GeneratedRegex(@"^\s*(?:sessione|stato\s+sessione)\s*\??\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex StatusRx();

    /// <summary>True if the message may go on to the owner commands; otherwise the gate has already answered.</summary>
    public async Task<bool> AllowAsync(string session, string ownerChat, string text, TriageSettings s, CancellationToken ct)
    {
        if (!s.OwnerAuth.Enabled) return true;
        _lastOwnerChannel = (session, ownerChat);
        Task Say(string message) => _whatsApp.SendAsync(session, ownerChat, message, s.DryRun, ct);

        await ReportExpiryAsync(s, ct);

        if (AuthRx().Match(text) is { Success: true } m)
        {
            var r = await _auth.AuthenticateAsync(m.Groups[1].Value, s.OwnerAuth);
            switch (r.Result)
            {
                case AuthResult.Ok:
                    await _audit.LogAsync("owner", "auth.ok", "Sessione MFA aperta",
                        new { expires_at = Iso(r.ExpiresAt!.Value), hours = s.OwnerAuth.SessionHours }, "ok");
                    await Say($"🔓 Sessione aperta fino alle {Local(r.ExpiresAt!.Value)}. Scrivi «esci» per chiuderla prima.");
                    break;
                case AuthResult.WrongCode:
                case AuthResult.Replayed:
                    var replay = r.Result == AuthResult.Replayed;
                    await _audit.LogAsync("owner", "auth.fail", replay ? "Codice MFA già usato" : "Codice MFA sbagliato",
                        new { reason = replay ? "replayed" : "wrong", failures_left = r.FailuresLeft }, "denied");
                    await Say((replay ? "❌ Codice già usato: aspetta il prossimo di Authy." : "❌ Codice non valido.") +
                              $" Tentativi rimasti: {r.FailuresLeft}.");
                    break;
                case AuthResult.LockedOut:
                    await _audit.LogAsync("owner", "auth.lockout", "Accesso MFA bloccato per troppi codici sbagliati",
                        new { locked_until = Iso(r.LockedUntil!.Value) }, "denied");
                    await Say($"⛔ Troppi codici sbagliati: accesso bloccato fino alle {Local(r.LockedUntil!.Value)}.");
                    break;
                case AuthResult.NotConfigured:
                    await _audit.LogAsync("owner", "auth.not_configured", "Codice MFA ricevuto ma MFA non configurato", outcome: "error");
                    await Say("⚠️ MFA non configurato sul telefono: nessun comando viene accettato.");
                    break;
            }
            return false;
        }

        if (LogoutRx().IsMatch(text))
        {
            var was = await _auth.LogoutAsync();
            await _audit.LogAsync("owner", "auth.logout", was ? "Sessione MFA chiusa dal titolare" : "Esci senza sessione aperta", outcome: "ok");
            await Say(was ? "🔒 Sessione chiusa." : "Non c'era una sessione aperta.");
            return false;
        }

        var status = await _auth.StatusAsync();
        if (StatusRx().IsMatch(text))
        {
            await _audit.LogAsync("owner", "auth.status", status.Active ? "Sessione attiva" : "Sessione non attiva", outcome: "ok");
            await Say(status.Active ? $"🔓 Sessione attiva fino alle {Local(status.ExpiresAt!.Value)}."
                : status.LockedUntil is { } lu ? $"⛔ Accesso bloccato fino alle {Local(lu)}."
                : "🔒 Nessuna sessione attiva. Scrivi «auth» seguito dal codice di Authy.");
            return false;
        }

        if (status.Active) return true;

        if (!_auth.IsConfigured)
        {
            await _audit.LogAsync("owner", "auth.not_configured", "Comando rifiutato: MFA non configurato", outcome: "denied");
            await Say("⚠️ MFA non configurato sul telefono: nessun comando viene accettato.");
            return false;
        }
        await _audit.LogAsync("owner", "auth.required", "Comando rifiutato: nessuna sessione MFA", outcome: "denied");
        await Say(status.LockedUntil is { } locked
            ? $"⛔ Accesso bloccato fino alle {Local(locked)} per troppi codici sbagliati."
            : "🔒 Sessione chiusa. Scrivi «auth» seguito dal codice di Authy, es. auth 123456.");
        return false;
    }

    /// <summary>Called periodically: when a session runs out, writes it to the audit and tells the owner.</summary>
    public async Task CheckExpiryAsync(TriageSettings s, CancellationToken ct) => await ReportExpiryAsync(s, ct);

    private async Task ReportExpiryAsync(TriageSettings s, CancellationToken ct)
    {
        if (!s.OwnerAuth.Enabled) return;
        if (await _auth.TakeExpiredSessionAsync() is not { } expired) return;
        await _audit.LogAsync("system", "auth.expired", "Sessione MFA scaduta", new { expired_at = Iso(expired) }, "ok");
        if (_lastOwnerChannel is { } ch)
        {
            try
            {
                await _whatsApp.SendAsync(ch.Session, ch.Chat, "🔒 Sessione scaduta. Per altri comandi scrivi «auth» con il codice di Authy.", s.DryRun, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Owner gate: expiry notice not sent: {Error}", ex.Message);
            }
        }
    }

    /// <summary>UTC timestamp in the same format as the audit (comparable as text).</summary>
    public static string Iso(DateTimeOffset t) =>
        t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static readonly TimeZoneInfo Rome = FindRome();

    private static TimeZoneInfo FindRome()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Europe/Rome"); }
        catch (Exception) { return TimeZoneInfo.Local; }
    }

    public static string Local(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, Rome).ToString("HH:mm", CultureInfo.InvariantCulture);
}
