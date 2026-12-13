using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenWA.Agent.Core;

namespace OpenWA.Agent.Infrastructure.Claude;

/// <summary>Where Claude works on a project: a local copy of its repository, updated before each request.</summary>
public sealed record Workspace(string Dir, string Branch, string Note);

/// <summary>
/// Keeps a copy of each project's repository in Claude's work folder. The token is given to git only for the
/// download, through the environment, only for https://github.com/, and never written to disk. Every git command
/// ignores hooks, local and global configuration that could run programs, and symlinks: Claude may write in the copy,
/// so nothing it writes there may run with the token.
/// </summary>
public sealed partial class ProjectWorkspace
{
    public const int Depth = 100;
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(4);
    private readonly ClaudeOptions _o;
    private readonly string _tokenFile;
    private readonly ILogger<ProjectWorkspace> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public ProjectWorkspace(IOptions<AgentOptions> options, ILogger<ProjectWorkspace> logger)
    {
        _o = options.Value.Claude;
        _tokenFile = options.Value.GitHubTokenFile;
        _logger = logger;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepoRx();

    [GeneratedRegex(@"^[A-Za-z0-9_./-]{1,100}$")]
    private static partial Regex BranchRx();

    /// <summary>Monthly working branches (e.g. 2026_12_01) are preferred to the default branch: that is where work happens.</summary>
    [GeneratedRegex(@"^\d{4}_\d{2}_01$")]
    private static partial Regex MonthlyRx();

    /// <summary>The folder of a project: letters, digits and dashes only.</summary>
    public static string Slug(string name)
    {
        var s = new string(name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        return s.Length == 0 ? "progetto" : s[..Math.Min(s.Length, 40)];
    }

    /// <summary>
    /// The branch to work on: the one asked if it exists; otherwise the newest monthly branch; otherwise the default one.
    /// lsRemote: output of "git ls-remote --symref url HEAD refs/heads/*".
    /// </summary>
    public static string? PickBranch(string lsRemote, string? wanted)
    {
        var heads = new List<string>();
        string? head = null;
        foreach (var line in lsRemote.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("ref: refs/heads/", StringComparison.Ordinal) && line.EndsWith("HEAD", StringComparison.Ordinal))
                head = line["ref: refs/heads/".Length..].Split('\t', ' ')[0];
            else if (line.Split('\t') is [_, var r] && r.StartsWith("refs/heads/", StringComparison.Ordinal))
                heads.Add(r["refs/heads/".Length..]);
        }
        if (wanted is { Length: > 0 }) return heads.Contains(wanted) ? wanted : null;
        return heads.Where(h => MonthlyRx().IsMatch(h)).OrderByDescending(h => h, StringComparer.Ordinal).FirstOrDefault() ?? head ?? heads.FirstOrDefault();
    }

    public async Task<Workspace> EnsureAsync(string project, string repo, string? branch, CancellationToken ct)
    {
        if (!RepoRx().IsMatch(repo)) throw new InvalidOperationException($"repository non valido: {repo}");
        if (branch is { Length: > 0 } && !BranchRx().IsMatch(branch)) throw new InvalidOperationException($"branch non valido: {branch}");
        if (!File.Exists(_tokenFile)) throw new InvalidOperationException("manca la chiave GitHub sul telefono");
        var root = Path.GetFullPath(_o.WorkDir);
        var dir = Path.Combine(root, Slug(project));
        var url = $"https://github.com/{repo}.git";

        await _lock.WaitAsync(ct);
        try
        {
            var token = (await File.ReadAllTextAsync(_tokenFile, ct)).Trim();
            var (lsCode, ls, lsErr) = await GitAsync(root, token, ct, "ls-remote", "--symref", url, "HEAD", "refs/heads/*");
            if (lsCode != 0) throw new InvalidOperationException(Explain(lsErr, repo));
            var target = PickBranch(ls, branch) ?? throw new InvalidOperationException(
                branch is null ? $"nessun branch trovato su {repo}" : $"il branch «{branch}» non esiste su {repo}");

            if (!Directory.Exists(Path.Combine(dir, ".git")))
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                var (code, _, err) = await GitAsync(root, token, ct, "clone", "--depth", $"{Depth}", "--single-branch", "--branch", target,
                    "--no-tags", url, dir);
                if (code != 0) throw new InvalidOperationException(Explain(err, repo));
                return new(dir, target, $"copia scaricata ora dal branch {target}");
            }

            // Claude's unfinished changes are never thrown away: the copy is updated only when it is clean.
            var (_, status, _) = await GitAsync(dir, null, ct, "status", "--porcelain");
            if (status.Trim().Length > 0)
            {
                var (_, current, _) = await GitAsync(dir, null, ct, "rev-parse", "--abbrev-ref", "HEAD");
                return new(dir, current.Trim(), "ci sono modifiche locali non pubblicate: la copia NON è stata aggiornata");
            }
            var (fc, _, fe) = await GitAsync(dir, token, ct, "fetch", "--depth", $"{Depth}", "--no-tags", url,
                $"+refs/heads/{target}:refs/remotes/origin/{target}");
            if (fc != 0) throw new InvalidOperationException(Explain(fe, repo));
            var (cc, _, ce) = await GitAsync(dir, null, ct, "checkout", "-f", "-B", target, $"refs/remotes/origin/{target}");
            if (cc != 0) throw new InvalidOperationException("aggiornamento della copia non riuscito: " + Last(ce));
            await GitAsync(dir, null, ct, "clean", "-fdx");
            return new(dir, target, $"copia aggiornata al branch {target}");
        }
        finally
        {
            _lock.Release();
        }
    }

    private static string Explain(string stderr, string repo) =>
        stderr.Contains("403", StringComparison.Ordinal) || stderr.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase) || stderr.Contains("could not read", StringComparison.OrdinalIgnoreCase)
            ? $"non riesco a scaricare il codice di {repo}: la chiave GitHub non ha il permesso «Contents: Read-only» su questo repository"
            : "git: " + Last(stderr);

    private static string Last(string s) =>
        s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "errore sconosciuto";

    /// <summary>
    /// Runs git with a clean environment. The token, when given, travels in GIT_CONFIG_* variables (not in the arguments,
    /// not on disk) as a header for https://github.com/ only.
    /// </summary>
    private async Task<(int Code, string Out, string Err)> GitAsync(string cwd, string? token, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // Command-line settings win over anything written in the copy's .git/config.
        foreach (var c in new[]
                 {
                     "core.hooksPath=/dev/null", "core.fsmonitor=false", "core.symlinks=false", "core.sshCommand=false",
                     "credential.helper=", "http.proxy=", "https.proxy=", "protocol.allow=never", "protocol.https.allow=always", "safe.directory=*",
                 })
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(c);
        }
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment.Clear();
        psi.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin";
        psi.Environment["HOME"] = Path.GetFullPath(_o.WorkDir);
        psi.Environment["LANG"] = "C.UTF-8";
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        psi.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        psi.Environment["GIT_ASKPASS"] = "/bin/false";
        if (token is not null)
        {
            psi.Environment["GIT_CONFIG_COUNT"] = "1";
            psi.Environment["GIT_CONFIG_KEY_0"] = "http.https://github.com/.extraheader";
            psi.Environment["GIT_CONFIG_VALUE_0"] = "AUTHORIZATION: basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + token));
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("git non si avvia");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(GitTimeout);
        var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = process.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            throw new InvalidOperationException("git ci ha messo troppo: operazione interrotta");
        }
        var err = await stderr;
        if (process.ExitCode != 0) _logger.LogWarning("git {Command} exited {Code}: {Error}", args[0], process.ExitCode, Last(err));
        return (process.ExitCode, await stdout, err);
    }
}
