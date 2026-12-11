using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenWA.Agent.Core;

namespace OpenWA.Agent.Infrastructure.Security;

public enum AuthResult
{
    /// <summary>Code valid: a session is open until ExpiresAt.</summary>
    Ok,
    WrongCode,
    /// <summary>Too many wrong codes: every attempt is refused until LockedUntil.</summary>
    LockedOut,
    /// <summary>The code was valid but already used (or older than the last one used).</summary>
    Replayed,
    /// <summary>No TOTP secret on disk: nobody can open a session.</summary>
    NotConfigured,
}

public sealed record AuthOutcome(AuthResult Result, DateTimeOffset? ExpiresAt = null, int FailuresLeft = 0,
    DateTimeOffset? LockedUntil = null);

public sealed record SessionStatus(bool Active, DateTimeOffset? ExpiresAt, DateTimeOffset? LockedUntil);

/// <summary>
/// The owner's second factor: TOTP codes open a session of <see cref="OwnerAuthSettings.SessionHours"/>.
/// Wrong or replayed codes count as failures; after <see cref="OwnerAuthSettings.MaxFailures"/> in a row
/// every attempt is refused for <see cref="OwnerAuthSettings.LockoutMinutes"/>.
/// The secret is re-read at every attempt (it can be rotated without a restart); the state lives in
/// a JSON file so a restart neither ends the session nor resets the lockout.
/// </summary>
public sealed class OwnerAuthService
{
    private readonly string _secretFile;
    private readonly string _stateFile;
    private readonly TimeProvider _clock;
    private readonly ILogger<OwnerAuthService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public OwnerAuthService(IOptions<AgentOptions> options, TimeProvider clock, ILogger<OwnerAuthService> logger)
        : this(options.Value.TotpSecretFile, options.Value.OwnerAuthStateFile, clock, logger) { }

    public OwnerAuthService(string secretFile, string stateFile, TimeProvider clock, ILogger<OwnerAuthService> logger)
    {
        _secretFile = secretFile;
        _stateFile = stateFile;
        _clock = clock;
        _logger = logger;
    }

    public bool IsConfigured => File.Exists(_secretFile);

    public async Task<AuthOutcome> AuthenticateAsync(string code, OwnerAuthSettings settings)
    {
        await _gate.WaitAsync();
        try
        {
            var now = _clock.GetUtcNow();
            var state = Load();
            if (state.LockedUntil > now) return new(AuthResult.LockedOut, LockedUntil: state.LockedUntil);

            byte[] secret;
            try
            {
                secret = Totp.DecodeBase32(File.ReadAllText(_secretFile));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                _logger.LogWarning("Owner auth: TOTP secret not readable at {Path}: {Error}", _secretFile, ex.Message);
                return new(AuthResult.NotConfigured);
            }
            if (secret.Length < 10) return new(AuthResult.NotConfigured);

            var step = Totp.Verify(secret, code.Trim(), now);
            var result = step is null ? AuthResult.WrongCode
                : step <= state.LastStep ? AuthResult.Replayed
                : AuthResult.Ok;

            if (result == AuthResult.Ok)
            {
                state.LastStep = step!.Value;
                state.Failures = 0;
                state.SessionStartedAt = now;
                state.SessionExpiresAt = now.AddHours(settings.SessionHours);
                state.ExpiryHandled = false;
                Save(state);
                return new(AuthResult.Ok, ExpiresAt: state.SessionExpiresAt);
            }

            state.Failures++;
            if (state.Failures >= settings.MaxFailures)
            {
                state.Failures = 0;
                state.LockedUntil = now.AddMinutes(settings.LockoutMinutes);
                // A lockout also closes any open session: someone is guessing.
                state.SessionExpiresAt = null;
                Save(state);
                return new(AuthResult.LockedOut, LockedUntil: state.LockedUntil);
            }
            Save(state);
            return new(result, FailuresLeft: settings.MaxFailures - state.Failures);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SessionStatus> StatusAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var now = _clock.GetUtcNow();
            var s = Load();
            var active = s.SessionExpiresAt > now;
            return new(active, active ? s.SessionExpiresAt : null, s.LockedUntil > now ? s.LockedUntil : null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Closes the session. Returns false if none was open.</summary>
    public async Task<bool> LogoutAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var s = Load();
            var wasActive = s.SessionExpiresAt > _clock.GetUtcNow();
            s.SessionExpiresAt = null;
            s.ExpiryHandled = true;
            Save(s);
            return wasActive;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// True exactly once after a session has run out (not after a logout), so the caller can tell
    /// the owner and write it to the audit.
    /// </summary>
    public async Task<DateTimeOffset?> TakeExpiredSessionAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var s = Load();
            if (s.ExpiryHandled || s.SessionExpiresAt is not { } exp || exp > _clock.GetUtcNow()) return null;
            s.ExpiryHandled = true;
            s.SessionExpiresAt = null;
            Save(s);
            return exp;
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed class State
    {
        [JsonPropertyName("session_started_at")] public DateTimeOffset? SessionStartedAt { get; set; }
        [JsonPropertyName("session_expires_at")] public DateTimeOffset? SessionExpiresAt { get; set; }
        [JsonPropertyName("expiry_handled")] public bool ExpiryHandled { get; set; } = true;
        [JsonPropertyName("failures")] public int Failures { get; set; }
        [JsonPropertyName("locked_until")] public DateTimeOffset? LockedUntil { get; set; }
        [JsonPropertyName("last_step")] public long LastStep { get; set; }
    }

    private State Load()
    {
        try
        {
            return File.Exists(_stateFile) ? JsonSerializer.Deserialize<State>(File.ReadAllText(_stateFile)) ?? new State() : new State();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // An unreadable state must not unlock anything: start from "no session", keep going.
            _logger.LogWarning("Owner auth: state file {Path} not readable ({Error}), starting without a session", _stateFile, ex.Message);
            return new State();
        }
    }

    private void Save(State state)
    {
        var tmp = _stateFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, _stateFile, overwrite: true);
    }
}
