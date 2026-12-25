namespace Factory.Core.Stages;

/// <summary>
/// Where an issue stage with read-only tools reads the product's code (ADR-042): the issue's
/// worktree in the sandbox, rebuilt detached at origin/main as just fetched. Rebuilt, not reused,
/// so the model reads main as it is now and nothing an earlier run left. The model's tools only
/// read (models.yml checks it), so nothing leaves the worktree and nothing is checked afterwards.
/// One git setup at a time with the other stages (<see cref="SandboxGit"/>).
/// </summary>
public sealed class MainCheckoutWorkspace(ISandbox sandbox)
{
    private const string Main = "refs/remotes/origin/main";
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Rebuilds the worktree at main's head; returns that commit.</summary>
    public Task<string> PrepareAsync(ProductRegistration product, Workspace w, CancellationToken cancellationToken) =>
        SandboxGit.SerialAsync(() => PrepareAloneAsync(product, w, cancellationToken), cancellationToken);

    private async Task<string> PrepareAloneAsync(ProductRegistration product, Workspace w, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(product);
        ArgumentNullException.ThrowIfNull(w);
        var box = product.Sandbox;
        await RequireAsync(box, ["git", "-C", w.RepoDir, "fetch", "-q", "--no-tags", "origin", $"+refs/heads/main:{Main}"], "git fetch in the sandbox", cancellationToken);
        var main = (await RequireAsync(box, ["git", "-C", w.RepoDir, "rev-parse", Main], "git rev-parse", cancellationToken)).Stdout.Trim();
        if (!PullRequests.IsSha(main))
        {
            throw new InvalidOperationException("git rev-parse gave no commit for main in the sandbox");
        }

        await sandbox.ExecAsync(box, ["git", "-C", w.RepoDir, "worktree", "remove", "--force", w.Worktree], IncusAgentRunner.AgentHome, GitTimeout, cancellationToken);
        await WorktreeCleaner.ClearAsync(sandbox, box, w.Worktree, "clearing the old worktree", GitTimeout, cancellationToken);
        await RequireAsync(box, ["git", "-C", w.RepoDir, "worktree", "prune"], "git worktree prune", cancellationToken);
        await RequireAsync(box, ["mkdir", "-p", "--", Path.GetDirectoryName(w.Worktree)!.Replace('\\', '/')], "making the work folder", cancellationToken);
        await RequireAsync(box, ["git", "-C", w.RepoDir, "worktree", "add", "-q", "--detach", w.Worktree, main], "git worktree add", cancellationToken);
        var head = (await RequireAsync(box, ["git", "-C", w.Worktree, "rev-parse", "HEAD"], "git rev-parse", cancellationToken)).Stdout.Trim();
        return head == main ? main : throw new InvalidOperationException("the new worktree isn't at main's head");
    }

    private async Task<AgentResult> RequireAsync(string box, IReadOnlyList<string> command, string what, CancellationToken cancellationToken)
    {
        var result = await sandbox.ExecAsync(box, command, IncusAgentRunner.AgentHome, GitTimeout, cancellationToken);
        return result.ExitCode == 0
            ? result
            : throw new InvalidOperationException($"{what} failed: {SecretMasker.Mask(result.Stderr.Trim())}");
    }
}
