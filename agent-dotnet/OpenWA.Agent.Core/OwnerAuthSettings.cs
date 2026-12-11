using System.Text.Json.Serialization;

namespace OpenWA.Agent.Core;

/// <summary>
/// Second factor for the owner's commands (section "owner_auth" of triage.json): the owner unlocks a
/// session by writing "auth" followed by the 6-digit code of an authenticator app, and the session
/// lasts <see cref="SessionHours"/>. Being the owner's number is not enough on its own.
/// </summary>
public class OwnerAuthSettings
{
    /// <summary>When true, owner commands need an open session; when false they are accepted as before.</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("session_hours")]
    public double SessionHours { get; set; } = 4;

    /// <summary>Wrong codes in a row before the lockout.</summary>
    [JsonPropertyName("max_failures")]
    public int MaxFailures { get; set; } = 5;

    [JsonPropertyName("lockout_minutes")]
    public int LockoutMinutes { get; set; } = 30;
}
