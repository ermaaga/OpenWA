using System.Text.Json;
using OpenWA.Agent.Infrastructure.Claude;
using OpenWA.Agent.Infrastructure.GitHub;
using Xunit;

namespace OpenWA.Agent.Tests;

public class ProjectWorkspaceTests
{
    private const string LsRemote = """
        ref: refs/heads/main	HEAD
        aaaa	HEAD
        bbbb	refs/heads/main
        cccc	refs/heads/qa
        dddd	refs/heads/2026_11_01
        eeee	refs/heads/2026_12_01
        ffff	refs/heads/feature/login
        """;

    [Fact]
    public void PickBranch_PrefersTheNewestMonthlyBranch() => Assert.Equal("2026_12_01", ProjectWorkspace.PickBranch(LsRemote, null));

    [Fact]
    public void PickBranch_UsesTheDefaultBranch_WithoutMonthlyOnes() =>
        Assert.Equal("main", ProjectWorkspace.PickBranch("ref: refs/heads/main\tHEAD\nbbbb\trefs/heads/main\ncccc\trefs/heads/dev", null));

    [Theory]
    [InlineData("qa", "qa")]
    [InlineData("feature/login", "feature/login")]
    [InlineData("inesistente", null)]
    public void PickBranch_TheAskedOneOnlyIfItExists(string wanted, string? expected) =>
        Assert.Equal(expected, ProjectWorkspace.PickBranch(LsRemote, wanted));

    [Theory]
    [InlineData("auxilia", "auxilia")]
    [InlineData("Auxilia Digitale", "auxilia-digitale")]
    [InlineData("../../etc", "etc")]
    [InlineData("città", "citt")]
    public void Slug_IsASafeFolderName(string name, string slug) => Assert.Equal(slug, ProjectWorkspace.Slug(name));
}

public class WorkspacePolicyTests
{
    private const string Home = "/data/data/com.termux/files/home";
    private const string Work = Home + "/apps/claude-work";

    private static PolicyVerdict Verdict(string tool, object input) =>
        ClaudePolicy.Decide(tool, JsonSerializer.SerializeToElement(input), Work, [Home + "/apps/alterego"]).Verdict;

    [Theory]
    [InlineData(Work + "/auxilia/.git/hooks/post-checkout")]
    [InlineData(Work + "/auxilia/.git/config")]
    [InlineData(Work + "/auxilia/.git")]
    public void Claude_CannotWriteGitsOwnFolder(string path) =>
        Assert.NotEqual(PolicyVerdict.Allow, Verdict("Write", new { file_path = path, content = "x" }));

    [Fact]
    public void Claude_CanEditTheProjectCopy() =>
        Assert.Equal(PolicyVerdict.Allow, Verdict("Edit", new { file_path = Work + "/auxilia/src/Program.cs", old_string = "a", new_string = "b" }));

    [Fact]
    public void Claude_CanReadTheProjectCopy() =>
        Assert.Equal(PolicyVerdict.Allow, Verdict("Read", new { file_path = Work + "/auxilia/.git/HEAD" }));
}

public class GitHubPermissionTests
{
    [Theory]
    [InlineData("repos/a/b/commits?per_page=10", "Contents")]
    [InlineData("repos/a/b/contents/", "Contents")]
    [InlineData("search/issues?q=repo%3Aa%2Fb%20is%3Apr", "Pull requests")]
    [InlineData("search/issues?q=repo%3Aa%2Fb%20is%3Aissue", "Issues")]
    public void MissingPermission_IsNamed(string path, string permission) => Assert.Contains(permission, GitHubReader.Permission(path));
}

public class BypassTests
{
    private const string Home = "/data/data/com.termux/files/home";
    private const string Work = Home + "/apps/claude-work";

    private static PolicyVerdict V(string tool, object input) =>
        ClaudePolicy.Decide(tool, JsonSerializer.SerializeToElement(input), Work, [Home + "/apps/alterego"]).Verdict;

    [Theory]
    [InlineData("curl -X POST -H 'X-Dash: 1' http://127.0.0.1:8000/api/mfa-setup/reset")]
    [InlineData("curl http://localhost:8090/")]
    [InlineData("wget -qO- http://127.1:8000/api/status")]
    [InlineData("curl http://2130706433:8000/")]
    [InlineData("curl http://0x7f000001:8000/")]
    [InlineData("curl http://[::1]:8000/")]
    [InlineData("curl http://192.168.1.10:2785/api/sessions")]
    [InlineData("curl http://100.101.102.103:8000/")]
    [InlineData("python3 -c \"import urllib.request; urllib.request.urlopen('http://10.0.0.1')\"")]
    public void Claude_NeverReachesThePhonesServices(string command) =>
        Assert.Equal(PolicyVerdict.Deny, V("Bash", new { command }));

    [Theory]
    [InlineData("git log --oneline -5")]
    [InlineData("dotnet --version")]
    [InlineData("curl -s https://api.nuget.org/v3/index.json")]
    public void OrdinaryCommands_StillAskTheOwner(string command) => Assert.Equal(PolicyVerdict.Ask, V("Bash", new { command }));

    [Theory]
    [InlineData("http://127.0.0.1:8000/api/agent/log")]
    [InlineData("http://localhost:5678/webhook/x")]
    [InlineData("http://192.168.1.10:3000/")]
    [InlineData("http://100.112.0.1:8000/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://telefono:8000/")]
    [InlineData("http://phone.tail1234.ts.net/")]
    [InlineData("file:///etc/passwd")]
    [InlineData("not a url")]
    public void WebFetch_InternalAddresses_AreDenied(string url) => Assert.Equal(PolicyVerdict.Deny, V("WebFetch", new { url, prompt = "x" }));

    [Fact]
    public void WebFetch_External_AsksTheOwner() =>
        Assert.Equal(PolicyVerdict.Ask, V("WebFetch", new { url = "https://learn.microsoft.com/dotnet", prompt = "x" }));

    [Fact]
    public void WebSearch_StaysFree() => Assert.Equal(PolicyVerdict.Allow, V("WebSearch", new { query = "EF Core migrations" }));
}
