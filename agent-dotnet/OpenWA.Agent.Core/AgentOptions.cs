namespace OpenWA.Agent.Core;

public class AgentOptions
{
    public string LlmProvider { get; set; } = "OpenAI";
    public string ApiKey { get; set; } = string.Empty;
    public string ModelId { get; set; } = "meta/llama-3.2-11b-vision-instruct";
    public List<McpServerConfig> McpServers { get; set; } = new();
    public string RulesFile { get; set; } = "rules.json";
    public string TriageFile { get; set; } = "triage.json";
    public string TriageStateFile { get; set; } = "triage-state.json";
    public string GitHubTokenFile { get; set; } = "github.key";
    /// <summary>Base32 TOTP secret of the owner's authenticator app (owner_auth in triage.json).</summary>
    public string TotpSecretFile { get; set; } = "totp.key";
    /// <summary>Owner session, failed attempts and lockout, kept across restarts.</summary>
    public string OwnerAuthStateFile { get; set; } = "owner-auth-state.json";
    /// <summary>Shared secret OpenWA signs webhooks with (X-OpenWA-Signature). Empty file path = no check.</summary>
    public string WebhookSecretFile { get; set; } = "webhook.secret";
    /// <summary>SQLite audit database shared with the dashboard. Empty = audit disabled.</summary>
    public string AuditDb { get; set; } = string.Empty;
    /// <summary>The phone's dashboard: status, logs and start/stop/restart of the services.</summary>
    public string DashboardUrl { get; set; } = "http://127.0.0.1:8000";
    /// <summary>The agent's working data (inbox, reminders), separate from the audit.</summary>
    public string AgentDb { get; set; } = "agent.db";
    /// <summary>Voice notes and images. Empty paths switch the feature off.</summary>
    public MediaOptions Media { get; set; } = new();
    public string LlmEndpoint { get; set; } = "https://integrate.api.nvidia.com/v1"; // For NVIDIA or OpenAI compatible
}

public class MediaOptions
{
    public string FfmpegPath { get; set; } = "ffmpeg";
    /// <summary>whisper.cpp command line tool and model: voice notes in. Empty = no transcription.</summary>
    public string WhisperCli { get; set; } = string.Empty;
    public string WhisperModel { get; set; } = string.Empty;
    public int WhisperThreads { get; set; } = 4;
    public string Language { get; set; } = "it";
    /// <summary>Piper binary and voice (.onnx): voice notes out. Empty = answers stay text.</summary>
    public string PiperBin { get; set; } = string.Empty;
    public string PiperVoice { get; set; } = string.Empty;
    /// <summary>Vision model on the same endpoint as the chat model. Empty = images are not looked at.</summary>
    public string VisionModel { get; set; } = string.Empty;
    /// <summary>Longest voice note transcribed, in seconds; longer ones are cut.</summary>
    public int MaxVoiceSeconds { get; set; } = 300;
    /// <summary>Longest answer read aloud, in characters; longer answers are sent as text.</summary>
    public int MaxSpokenChars { get; set; } = 400;
}
