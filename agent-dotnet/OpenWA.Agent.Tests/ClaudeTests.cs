using System.Text.Json;
using OpenWA.Agent.Infrastructure.Claude;
using Xunit;

namespace OpenWA.Agent.Tests;

public class ClaudePolicyTests
{
    private const string Home = "/data/data/com.termux/files/home";
    private const string Work = Home + "/apps/claude-work";
    private static readonly string[] Protected =
        [Home + "/apps/alterego", Home + "/apps/agent-dotnet", Home + "/apps/openwa/data", Home + "/apps/credenziali", Home + "/apps/audit", Home + "/.ssh"];

    private static PolicyVerdict V(string tool, object input) =>
        ClaudePolicy.Decide(tool, JsonSerializer.SerializeToElement(input), Work, Protected).Verdict;

    [Fact]
    public void Reading_IsAllowed()
    {
        Assert.Equal(PolicyVerdict.Allow, V("Read", new { file_path = Home + "/apps/dashboard/dashboard.py" }));
        Assert.Equal(PolicyVerdict.Allow, V("Grep", new { pattern = "def", path = Home + "/apps/dashboard" }));
        Assert.Equal(PolicyVerdict.Allow, V("Glob", new { pattern = "*.py" }));
        Assert.Equal(PolicyVerdict.Allow, V("WebSearch", new { query = "meteo Milano" }));
    }

    [Theory]
    [InlineData("Read", Home + "/apps/alterego/claude.key")]
    [InlineData("Read", Home + "/apps/agent-dotnet/nvidia.key")]
    [InlineData("Read", Home + "/apps/openwa/data/.api-key")]
    [InlineData("Read", Home + "/apps/audit/audit.db")]
    [InlineData("Read", Home + "/apps/agent-dotnet/triage.json")]   // protected folder
    [InlineData("Read", "/proc/self/environ")]
    [InlineData("Read", Home + "/.ssh/authorized_keys")]
    public void Secrets_AreDenied(string tool, string path) =>
        Assert.Equal(PolicyVerdict.Deny, V(tool, new { file_path = path }));

    [Theory]
    [InlineData(Home)]
    [InlineData(Home + "/apps")]
    [InlineData("/")]
    [InlineData("/data")]
    public void WideSearches_AreDenied(string path)
    {
        Assert.Equal(PolicyVerdict.Deny, V("Grep", new { pattern = "x", path }));
        Assert.Equal(PolicyVerdict.Deny, V("Glob", new { pattern = "**/*", path }));
    }

    [Fact]
    public void EscapedMarkers_AreStillSeen() =>
        Assert.Equal(PolicyVerdict.Deny, ClaudePolicy.Decide("Read",
            JsonDocument.Parse("{\"file_path\":\"/x/claude\\u002ekey\"}").RootElement, Work, Protected).Verdict);

    [Fact]
    public void WritingInTheWorkFolder_IsAllowed_ElsewhereAsked()
    {
        Assert.Equal(PolicyVerdict.Allow, V("Write", new { file_path = Work + "/note.md", content = "x" }));
        Assert.Equal(PolicyVerdict.Allow, V("Edit", new { file_path = "sub/a.py", old_string = "a", new_string = "b" }));
        Assert.Equal(PolicyVerdict.Ask, V("Write", new { file_path = Home + "/apps/dashboard/x.py", content = "x" }));
        Assert.Equal(PolicyVerdict.Ask, V("Write", new { file_path = Work + "/../escape.txt", content = "x" }));
        Assert.Equal(PolicyVerdict.Ask, V("Write", new { file_path = Home + "/apps", content = "x" }));   // a parent of the work folder
        // Claude's own settings in its folder: never without asking
        Assert.Equal(PolicyVerdict.Ask, V("Write", new { file_path = Work + "/.claude/settings.json", content = "{}" }));
        Assert.Equal(PolicyVerdict.Ask, V("Write", new { file_path = Work + "/CLAUDE.md", content = "x" }));
    }

    [Fact]
    public void Commands_AreAsked()
    {
        var d = ClaudePolicy.Decide("Bash", JsonSerializer.SerializeToElement(new { command = "df -h", description = "Spazio libero" }), Work, Protected);
        Assert.Equal(PolicyVerdict.Ask, d.Verdict);
        Assert.Contains("df -h", d.Reason);
        Assert.Contains("Spazio libero", d.Reason);
        Assert.Equal(PolicyVerdict.Ask, V("mcp__x__y", new { a = 1 }));
    }

    [Theory]
    [InlineData("env")]
    [InlineData("printenv")]
    [InlineData("echo $CLAUDE_CODE_OAUTH_TOKEN")]
    [InlineData("echo ${ALTEREGO_BRIDGE_TOKEN}")]
    [InlineData("cat /proc/1/environ")]
    [InlineData("ls | env")]
    [InlineData("cat ~/apps/alterego/totp.key")]
    [InlineData("sqlite3 ~/apps/audit/audit.db .dump")]
    public void DangerousCommands_AreDeniedWithoutAsking(string command) =>
        Assert.Equal(PolicyVerdict.Deny, V("Bash", new { command }));

    [Theory]
    [InlineData("ls -la")]
    [InlineData("tmux ls")]
    [InlineData("git status")]
    public void OrdinaryCommands_AreNotMistakenForEnv(string command) =>
        Assert.Equal(PolicyVerdict.Ask, V("Bash", new { command }));
}

public class ClaudeBridgeParsingTests
{
    [Theory]
    [InlineData("claude: quanto spazio ho?", ClaudeBridge.Command.Ask, "quanto spazio ho?")]
    [InlineData("Claude, cercami un ristorante", ClaudeBridge.Command.Ask, "cercami un ristorante")]
    [InlineData("chiedi a claude di riassumere il log", ClaudeBridge.Command.Ask, "di riassumere il log")]
    [InlineData("claude stop", ClaudeBridge.Command.Stop, null)]
    [InlineData("ferma claude", ClaudeBridge.Command.Stop, null)]
    [InlineData("claude nuova", ClaudeBridge.Command.New, null)]
    [InlineData("claude stato", ClaudeBridge.Command.Status, null)]
    [InlineData("claude", ClaudeBridge.Command.None, null)]
    [InlineData("ho parlato con claude ieri", ClaudeBridge.Command.None, null)]
    public void Commands(string text, ClaudeBridge.Command cmd, string? arg) =>
        Assert.Equal((cmd, arg), ClaudeBridge.ParseCommand(text));

    [Fact]
    public void Stream_InitToolsAndResult()
    {
        var init = ClaudeStream.Parse("""{"type":"system","subtype":"init","session_id":"abc","tools":[]}""").Single();
        Assert.Equal(new ClaudeEvent.Init("abc"), init);
        var tools = ClaudeStream.Parse("""{"type":"assistant","message":{"content":[{"type":"text","text":"Guardo"},{"type":"tool_use","name":"Read","input":{}}]}}""").ToList();
        Assert.Equal([new ClaudeEvent.Said("Guardo"), new ClaudeEvent.ToolUse("Read")], tools);
        var r = (ClaudeEvent.Result)ClaudeStream.Parse("""{"type":"result","subtype":"success","is_error":false,"result":"ok","session_id":"abc","num_turns":3,"total_cost_usd":0.05,"duration_ms":1200}""").Single();
        Assert.Equal(("ok", false, 3, "abc"), (r.Text, r.IsError, r.Turns, r.SessionId));
        Assert.Empty(ClaudeStream.Parse("Warning: something"));
        Assert.Empty(ClaudeStream.Parse("{broken"));
    }

    [Fact]
    public void Split_KeepsParagraphs()
    {
        var text = string.Join("\n\n", Enumerable.Range(1, 30).Select(i => new string('a', 200) + i));
        var parts = ClaudeStream.Split(text, 1000);
        Assert.All(parts, p => Assert.True(p.Length <= 1000));
        Assert.Equal(text.Replace("\n", "").Replace(" ", ""), string.Concat(parts).Replace("\n", "").Replace(" ", ""));
        Assert.Single(ClaudeStream.Split("breve"));
    }
}
