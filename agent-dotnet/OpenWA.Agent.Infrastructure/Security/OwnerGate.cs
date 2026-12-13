using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using OpenWA.Agent.Core;
using OpenWA.Agent.Infrastructure.Audit;
using OpenWA.Agent.Infrastructure.Triage;

namespace OpenWA.Agent.Infrastructure.Security;

public enum GateStep
{
    /// <summary>Not a gate message: go on with the owner commands.</summary>
    Continue,
    /// <summary>The gate answered (auth, logout, session state).</summary>
    Handled,
    /// <summary>The code was right and a protected request was waiting: run it now.</summary>
    Resume,
}

/// <summary>A protected request held until the owner gives the code.</summary>
public sealed record HeldOwnerMessage(WebhookPayload Payload, bool Voice, DateTimeOffset At);

public sealed record GateResult(GateStep Step, HeldOwnerMessage? Held = null);

/// <summary>
/// The owner's MFA, in two levels. Basic commands (answering contacts, issues, reminders, lists) need
/// no code. Anything more (phone commands, Claude) needs an open session: without one the request is
/// held and the owner is asked for the "parola magica"; the right code opens a 4-hour session and the
/// held request runs. "auth 123456" opens a session at any time, "esci" closes it, "sessione" tells its
/// state. Every step is written to the audit.
/// </summary>
public sealed partial class OwnerGate
{
    public static readonly TimeSpan HoldFor = TimeSpan.FromMinutes(10);

    private readonly OwnerAuthService _auth;
    private readonly WhatsAppSender _whatsApp;
    private readonly AuditLog _audit;
    private readonly TimeProvider _clock;
    private readonly ILogger<OwnerGate> _logger;
    /// <summary>Session and chat the owner last wrote from: where the "session expired" notice goes.</summary>
    private (string Session, string Chat)? _lastOwnerChannel;
    /// <summary>Sent after the magic word when nothing was waiting for it: what the owner can ask now.</summary>
    public const string SessionOpenedText =
        "🔓 Sessione aperta. Ora puoi chiedermi, anche a parole tue:\n" +
        "• *GitHub*: «issue aperte», «dettaglio issue 12», «ultimi commit», «pull request»\n" +
        "• *Telefono*: «stato», «telefono», «spazio», «log openwa», «audit»\n" +
        "• *Servizi*: «riavvia openwa», «avvia n8n», «ferma llm» (ti chiedo conferma)\n" +
        "• *Claude*: «claude: …» o una domanda complessa, ci lavora lui\n" +
        "• *n8n*: «flussi», «flusso eco ciao»\n" +
        "• *Contatti*: «aperte», «#12 rispondi: …», «#12 issue», «#12 ignora», «blacklist 333…»\n" +
        "• *Promemoria*: «ricordami domani alle 9 di …»\n" +
        "«esci» chiude la sessione, «aiuto» per l'elenco completo.";

    private HeldOwnerMessage? _held;
    /// <summary>The owner wrote "auth" alone: for a while the bare code is accepted even without a held request.</summary>
    private DateTimeOffset _codeWantedUntil = DateTimeOffset.MinValue;

    [GeneratedRegex(@"^\s*(?:auth|mfa|login|parola\s+magica)\s*[.!?]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthAloneRx();

    public OwnerGate(OwnerAuthService auth, WhatsAppSender whatsApp, AuditLog audit, TimeProvider clock, ILogger<OwnerGate> logger)
    {
        _auth = auth;
        _whatsApp = whatsApp;
        _audit = audit;
        _clock = clock;
        _logger = logger;
    }

    [GeneratedRegex(@"^\s*(?:auth|mfa|codice|otp)\s*[:=]?\s*(\d{3})\s?(\d{3})\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex AuthRx();

    /// <summary>Just the code: accepted when a request is waiting for the "parola magica".</summary>
    [GeneratedRegex(@"^\s*(\d{3})\s?(\d{3})\s*[.!]?\s*$")]
    private static partial Regex BareCodeRx();

    [GeneratedRegex(@"^\s*(?:esci|logout|(?:chiudi|termina|fine|stop)\s+(?:la\s+)?sessione|sessione\s+(?:finita|chiusa))\s*[.!]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex LogoutRx();

    [GeneratedRegex(@"^\s*(?:sessione|stato\s+sessione)\s*\??\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex StatusRx();

    private HeldOwnerMessage? Held => _held is { } h && _clock.GetUtcNow() - h.At <= HoldFor ? h : null;

    /// <summary>Every owner message passes here first: codes, logout and session state are the gate's.</summary>
    public async Task<GateResult> HandleAsync(string session, string ownerChat, string text, TriageSettings s, CancellationToken ct)
    {
        if (!s.OwnerAuth.Enabled) return new(GateStep.Continue);
        _lastOwnerChannel = (session, ownerChat);
        Task Say(string message) => _whatsApp.SendAsync(session, ownerChat, message, s.DryRun, ct);

        await ReportExpiryAsync(s, ct);

        var held = Held;
        var m = AuthRx().Match(text);
        // Six digits alone are always the magic word: otherwise the assistant would read them as a number to act on.
        if (!m.Success) m = BareCodeRx().Match(text);
        if (!m.Success && AuthAloneRx().IsMatch(text))
        {
            _codeWantedUntil = _clock.GetUtcNow() + TimeSpan.FromMinutes(5);
            await Say("🔐 Dammi la parola magica.");
            return new(GateStep.Handled);
        }
        if (m.Success)
        {
            _codeWantedUntil = DateTimeOffset.MinValue;
            var r = await _auth.AuthenticateAsync(m.Groups[1].Value + m.Groups[2].Value, s.OwnerAuth);
            switch (r.Result)
            {
                case AuthResult.Ok:
                    await _audit.LogAsync("owner", "auth.ok", "Sessione MFA aperta",
                        new { expires_at = Iso(r.ExpiresAt!.Value), hours = s.OwnerAuth.SessionHours, resumed = held is not null }, "ok");
                    _held = null;
                    if (held is not null)
                    {
                        await Say("🔓 Giusta: procedo con la tua richiesta.");
                        return new(GateStep.Resume, held);
                    }
                    await Say(SessionOpenedText);
                    break;
                case AuthResult.WrongCode:
                case AuthResult.Replayed:
                    var replay = r.Result == AuthResult.Replayed;
                    await _audit.LogAsync("owner", "auth.fail", replay ? "Codice MFA già usato" : "Codice MFA sbagliato",
                        new { reason = replay ? "replayed" : "wrong", failures_left = r.FailuresLeft }, "denied");
                    await Say((replay ? "❌ Parola magica già usata: aspetta la prossima." : "❌ Parola magica sbagliata.") +
                              $" Tentativi rimasti: {r.FailuresLeft}.");
                    break;
                case AuthResult.LockedOut:
                    _held = null;
                    await _audit.LogAsync("owner", "auth.lockout", "Accesso MFA bloccato per troppi codici sbagliati",
                        new { locked_until = Iso(r.LockedUntil!.Value) }, "denied");
                    await Say($"⛔ Troppi codici sbagliati: comandi protetti bloccati fino alle {Local(r.LockedUntil!.Value)}.");
                    break;
                case AuthResult.NotConfigured:
                    await _audit.LogAsync("owner", "auth.not_configured", "Codice MFA ricevuto ma MFA non configurato", outcome: "error");
                    await Say("⚠️ MFA non configurato sul telefono: configuralo dalla dashboard (MFA).");
                    break;
            }
            return new(GateStep.Handled);
        }

        if (LogoutRx().IsMatch(text))
        {
            _held = null;
            var was = await _auth.LogoutAsync();
            await _audit.LogAsync("owner", "auth.logout", was ? "Sessione MFA chiusa dal titolare" : "Esci senza sessione aperta", outcome: "ok");
            await Say(was ? "🔒 Sessione chiusa." : "Non c'era una sessione aperta.");
            return new(GateStep.Handled);
        }

        if (StatusRx().IsMatch(text))
        {
            var status = await _auth.StatusAsync();
            await _audit.LogAsync("owner", "auth.status", status.Active ? "Sessione attiva" : "Sessione non attiva", outcome: "ok");
            await Say(status.Active ? $"🔓 Sessione attiva fino alle {Local(status.ExpiresAt!.Value)}."
                : status.LockedUntil is { } lu ? $"⛔ Comandi protetti bloccati fino alle {Local(lu)}."
                : "🔒 Nessuna sessione: i comandi base funzionano, per gli altri ti chiederò la parola magica.");
            return new(GateStep.Handled);
        }

        // Anything but the code drops the held request: a code given later, for another reason, must not run it.
        if (_held is not null)
        {
            _held = null;
            var no = OpenWA.Agent.Infrastructure.Assistant.PendingActions.YesNo(text) == false;
            await _audit.LogAsync("owner", "auth.held_dropped",
                no ? "Richiesta in attesa annullata dal titolare" : "Richiesta in attesa annullata: il titolare ha scritto altro",
                outcome: "cancelled");
            if (no)
            {
                await Say("👍 Annullato, non ho fatto nulla.");
                return new(GateStep.Handled);
            }
        }

        return new(GateStep.Continue);
    }

    /// <summary>
    /// Called before a protected action. True with an open session (or MFA off); otherwise the request is held,
    /// the owner is asked for the code, and false is returned: the caller stops.
    /// </summary>
    public async Task<bool> ElevateAsync(string session, string ownerChat, WebhookPayload payload, bool voice, TriageSettings s,
        CancellationToken ct)
    {
        if (!s.OwnerAuth.Enabled) return true;
        var status = await _auth.StatusAsync();
        if (status.Active) return true;
        Task Say(string message) => _whatsApp.SendAsync(session, ownerChat, message, s.DryRun, ct);

        if (!_auth.IsConfigured)
        {
            await _audit.LogAsync("owner", "auth.not_configured", "Richiesta protetta rifiutata: MFA non configurato", outcome: "denied");
            await Say("⚠️ MFA non configurato sul telefono: configuralo dalla dashboard (MFA).");
            return false;
        }
        if (status.LockedUntil is { } locked)
        {
            await _audit.LogAsync("owner", "auth.required", "Richiesta protetta rifiutata: accesso bloccato", outcome: "denied");
            await Say($"⛔ Comandi protetti bloccati fino alle {Local(locked)} per troppi codici sbagliati.");
            return false;
        }
        _held = new HeldOwnerMessage(payload, voice, _clock.GetUtcNow());
        await _audit.LogAsync("owner", "auth.required", "Richiesta protetta: chiesta la parola magica", outcome: "held");
        await Say("🔐 Dammi la parola magica.");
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
                await _whatsApp.SendAsync(ch.Session, ch.Chat, "🔒 Sessione scaduta: per i comandi protetti ti richiederò la parola magica.", s.DryRun, ct);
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
