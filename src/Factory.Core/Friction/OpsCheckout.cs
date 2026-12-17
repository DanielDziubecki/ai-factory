using Factory.Core.Stages;

namespace Factory.Core.Friction;

/// <summary>
/// factory-ops' own clone of the factory's repo on the VPS (ADR-057), outside every sandbox and
/// apart from the checkout the factory runs from: the proposal's edits are applied here, by code,
/// to a branch made fresh from origin/main, committed as the factory's account and pushed with its
/// token in git's environment (as the developer's push, ADR-026). git runs with no system or user
/// config and never through a shell.
/// </summary>
public sealed class OpsCheckout(IGit git, string dir, string repo)
{
    public const string Main = "refs/remotes/origin/main";

    public string Dir { get; } = dir;

    /// <summary>The clone at a new branch from origin/main as just fetched, with nothing else in it; returns main's commit.</summary>
    public async Task<string> PrepareAsync(string branch, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Path.Combine(Dir, ".git")))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(Dir))!);
            await RequireAsync(["clone", "-q", "--no-tags", PublicUrl(repo), Dir], "git clone", cancellationToken);
        }

        await RequireAsync(["-C", Dir, "fetch", "-q", "--no-tags", "origin", $"+refs/heads/main:{Main}"], "git fetch", cancellationToken);
        await RequireAsync(["-C", Dir, "checkout", "-q", "-f", "-B", branch, Main], "git checkout", cancellationToken);
        await RequireAsync(["-C", Dir, "clean", "-q", "-fdx"], "git clean", cancellationToken);
        var head = (await RequireAsync(["-C", Dir, "rev-parse", "HEAD"], "git rev-parse", cancellationToken)).Stdout.Trim();
        return PullRequests.IsSha(head) ? head : throw new InvalidOperationException("git rev-parse gave no commit for main");
    }

    /// <summary>Stages every change; the paths that differ from main, renames counted on both sides.</summary>
    public async Task<IReadOnlyList<string>> StageAsync(CancellationToken cancellationToken)
    {
        await RequireAsync(["-C", Dir, "add", "-A"], "git add", cancellationToken);
        var names = await RequireAsync(["-C", Dir, "diff", "--cached", "--no-renames", "--name-only", Main], "git diff", cancellationToken);
        return [.. names.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    /// <summary>Puts a file back as it is on main.</summary>
    public Task RestoreAsync(string path, CancellationToken cancellationToken) =>
        RequireAsync(["-C", Dir, "checkout", "-q", Main, "--", path], "git checkout of " + path, cancellationToken);

    public async Task<string> DiffStatAsync(CancellationToken cancellationToken) =>
        (await RequireAsync(["-C", Dir, "diff", "--cached", "--stat", Main], "git diff --stat", cancellationToken)).Stdout;

    public async Task<string> CommitAsync(string login, string title, string body, CancellationToken cancellationToken)
    {
        await RequireAsync(["-C", Dir, "-c", $"user.name={login}", "-c", $"user.email={login}@users.noreply.github.com",
            "commit", "-q", "--no-verify", "-m", title, "-m", body], "git commit", cancellationToken);
        return (await RequireAsync(["-C", Dir, "rev-parse", "HEAD"], "git rev-parse", cancellationToken)).Stdout.Trim();
    }

    /// <summary>Pushes the commit to <paramref name="headRepo"/>'s branch, the token in git's environment only.</summary>
    public async Task PushAsync(string headRepo, string commit, string branch, string token, CancellationToken cancellationToken)
    {
        var result = await git.RunAsync(["-C", Dir, "push", "-q", PublicUrl(headRepo), $"+{commit}:refs/heads/{branch}"], DevelopmentWorkspace.PushEnvironment(token), cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"git push failed: {SecretMasker.Mask(result.Stderr.Replace(token, "***", StringComparison.Ordinal).Trim())}");
        }
    }

    public static string PublicUrl(string repo) => $"https://github.com/{repo}.git";

    private async Task<AgentResult> RequireAsync(IReadOnlyList<string> args, string what, CancellationToken cancellationToken)
    {
        var result = await git.RunAsync(args, null, cancellationToken);
        return result.ExitCode == 0 ? result : throw new InvalidOperationException($"{what} failed: {SecretMasker.Mask(result.Stderr.Trim())}");
    }
}
