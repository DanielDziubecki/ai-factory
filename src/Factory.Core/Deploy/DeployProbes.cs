using System.Globalization;
using Factory.Core.Stages;

namespace Factory.Core.Deploy;

/// <summary>
/// The smoke suite in the product's sandbox (ADR-062): the product's code is run there, never on the
/// VPS. A worktree <c>~/work/&lt;repo&gt;-deploy</c> is rebuilt detached at the deployed commit, and the
/// command from deploy.yml runs in it as an argument list with <see cref="DeployConfig.BaseUrlVariable"/>
/// set to staging's URL (from deploy.yml, never from GitHub or Railway text). The sandbox reaches
/// staging only if its host is in the product's allowlist.txt.
/// </summary>
public sealed class SandboxSmokeRunner(ISandbox sandbox, ProductRegistration product, DeployConfig config) : ISmokeRunner
{
    private const string Main = "refs/remotes/origin/main";
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(5);

    public string RepoDir => $"{IncusAgentRunner.AgentHome}/src/{product.RepoFolder}";

    public string Worktree => $"{IncusAgentRunner.AgentHome}/work/{product.RepoFolder}-deploy";

    public static IReadOnlyList<string> Command(DeployConfig config, Uri baseUrl)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(baseUrl);
        return ["env", $"{DeployConfig.BaseUrlVariable}={baseUrl.AbsoluteUri.TrimEnd('/')}", .. config.SmokeCommand];
    }

    public async Task<SmokeResult> RunAsync(string commitSha, Uri baseUrl, CancellationToken cancellationToken)
    {
        if (!PullRequests.IsSha(commitSha))
        {
            throw new ArgumentException("the smoke tests run at a full commit sha");
        }

        await SandboxGit.SerialAsync(() => PrepareAsync(commitSha, cancellationToken), cancellationToken);
        var run = await sandbox.ExecAsync(product.Sandbox, Command(config, baseUrl), Worktree, config.SmokeTimeout, cancellationToken);
        var output = run.Stdout + run.Stderr;
        if (run.TimedOut)
        {
            return new(false, $"the smoke command didn't finish within {config.SmokeTimeout.TotalMinutes.ToString("0", CultureInfo.InvariantCulture)} min\n{output}");
        }

        return new(run.ExitCode == 0, $"`{string.Join(' ', config.SmokeCommand)}` exited {run.ExitCode.ToString(CultureInfo.InvariantCulture)}\n{output}");
    }

    private async Task<bool> PrepareAsync(string sha, CancellationToken cancellationToken)
    {
        var box = product.Sandbox;
        await RequireAsync(box, ["git", "-C", RepoDir, "fetch", "-q", "--no-tags", "origin", $"+refs/heads/main:{Main}"], "git fetch in the sandbox", cancellationToken);
        await RequireAsync(box, ["git", "-C", RepoDir, "merge-base", "--is-ancestor", sha, Main], "the deployed commit isn't on main in the sandbox", cancellationToken);
        await sandbox.ExecAsync(box, ["git", "-C", RepoDir, "worktree", "remove", "--force", Worktree], IncusAgentRunner.AgentHome, GitTimeout, cancellationToken);
        await WorktreeCleaner.ClearAsync(sandbox, box, Worktree, "clearing the old worktree", GitTimeout, cancellationToken);
        await RequireAsync(box, ["git", "-C", RepoDir, "worktree", "prune"], "git worktree prune", cancellationToken);
        await RequireAsync(box, ["mkdir", "-p", "--", $"{IncusAgentRunner.AgentHome}/work"], "making the work folder", cancellationToken);
        await RequireAsync(box, ["git", "-C", RepoDir, "worktree", "add", "-q", "--detach", Worktree, sha], "git worktree add", cancellationToken);
        return true;
    }

    private async Task RequireAsync(string box, IReadOnlyList<string> command, string what, CancellationToken cancellationToken)
    {
        var result = await sandbox.ExecAsync(box, command, IncusAgentRunner.AgentHome, GitTimeout, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"{what} failed: {SecretMasker.Mask(result.Stderr.Trim())}");
        }
    }
}

/// <summary>GET on a health URL from the executor: healthy on a 2xx, anything else (or no answer) is said, cut.</summary>
public sealed class HttpHealthProbe(HttpClient http) : IHealthProbe
{
    public async Task<HealthResult> CheckAsync(Uri url, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var code = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
            return new(response.IsSuccessStatusCode, "HTTP " + code);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new(false, "no answer: " + SecretMasker.Mask(ex.Message));
        }
    }
}
