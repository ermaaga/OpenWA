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
