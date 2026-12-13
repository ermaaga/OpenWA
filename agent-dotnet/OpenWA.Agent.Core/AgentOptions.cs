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
    /// <summary>
    /// The dashboard's internal key (header X-Dash-Internal): the agent asks the dashboard for actions the owner has
    /// already confirmed with the magic word on WhatsApp. Empty: the dashboard asks for the magic word itself.
    /// </summary>
    public string DashboardSecretFile { get; set; } = string.Empty;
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
    /// <summary>Claude Code for free requests of the owner. Empty Bin or missing key = off.</summary>
    public ClaudeOptions Claude { get; set; } = new();
    /// <summary>n8n on the phone: its flows notify and ask the owner through the agent, the owner starts them from WhatsApp.</summary>
    public N8nOptions N8n { get; set; } = new();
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

public class ClaudeOptions
{
    public string Bin { get; set; } = "claude";
    /// <summary>OAuth token from `claude setup-token` (600). Read at every run, never logged.</summary>
    public string KeyFile { get; set; } = string.Empty;
    /// <summary>Clean HOME for Claude: its settings (the hook) and conversations, nothing of the user's own.</summary>
    public string Home { get; set; } = string.Empty;
    /// <summary>Claude's working folder: files written here need no confirmation.</summary>
    public string WorkDir { get; set; } = string.Empty;
    public string Model { get; set; } = "sonnet";
    /// <summary>The agent's own address, called by the hook for every tool Claude wants to use.</summary>
    public string HookUrl { get; set; } = "http://127.0.0.1:8090/claude/hook";
    public int TaskTimeoutMinutes { get; set; } = 20;
    public int ApprovalMinutes { get; set; } = 10;
    public int MaxTurns { get; set; } = 40;
    /// <summary>Folders and files never readable by Claude, even with the owner's yes (keys, databases, tokens).</summary>
    public List<string> Protected { get; set; } = new();
}

public class N8nOptions
{
    public string Url { get; set; } = "http://127.0.0.1:5678";
    /// <summary>Token n8n sends in X-N8n-Token to /n8n/notify. Created (600) by the agent if missing. Empty = bridge off.</summary>
    public string TokenFile { get; set; } = string.Empty;
    /// <summary>n8n's SQLite database, read only, to list the flows the owner can start. Empty = no list.</summary>
    public string Database { get; set; } = string.Empty;
    /// <summary>Webhook paths of the flows the owner can start begin with this ("alterego-eco" -> «flusso eco»).</summary>
    public string Prefix { get; set; } = "alterego-";
}
