using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Risk;
using Factory.Core.Transitions;

namespace Factory.Core.Stages;

/// <summary>
/// Where a developer run works (ADR-026): the product repo's clone in the sandbox, a worktree for
/// the issue on its own branch, and the bundle the commits leave the sandbox in. Paths are inside
/// the sandbox; every part comes from the registration, the issue number and a slug of letters
/// and digits, so no issue text reaches a path or a git argument unchecked.
/// </summary>
public sealed partial record Workspace(string Repo, int Issue, string Branch, string RepoDir, string Worktree, string Bundle)
{
    public const string BranchPrefix = "factory/";
    private const int SlugLength = 40;

    public static Workspace For(ProductRegistration product, int issue, string title)
    {
        var n = issue.ToString(CultureInfo.InvariantCulture);
        var folder = product.RepoFolder;
        var work = $"{IncusAgentRunner.AgentHome}/work/{folder}-{n}";
        return new(product.MainRepo, issue, $"{BranchPrefix}{n}-{Slug(title)}", $"{IncusAgentRunner.AgentHome}/src/{folder}", work, work + ".bundle");
    }

    /// <summary>Lowercase ASCII letters and digits joined by '-', at most 40 characters; "ticket" if nothing is left.</summary>
    public static string Slug(string title)
    {
        var words = NonAlphanumeric().Split(title.ToLowerInvariant()).Where(w => w.Length > 0);
        var sb = new StringBuilder();
        foreach (var w in words)
        {
            var next = sb.Length == 0 ? w : "-" + w;
            if (sb.Length + next.Length > SlugLength)
            {
                break;
            }

            sb.Append(next);
        }

        return sb.Length == 0 ? "ticket" : sb.ToString();
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonAlphanumeric();
}

/// <summary>Commands as the sandbox's agent, in a directory inside the sandbox; and files copied out of it.</summary>
public interface ISandbox
{
    Task<AgentResult> ExecAsync(string sandbox, IReadOnlyList<string> command, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken);

    Task PullAsync(string sandbox, string path, string localPath, CancellationToken cancellationToken);

    /// <summary>
    /// A fixed command as root in the sandbox, from <c>/</c> (ADR-162): only <see cref="WorktreeCleaner"/> uses it,
    /// as a fallback when the agent can't clear one of the factory's own work folders.
    /// </summary>
    Task<AgentResult> ExecAsRootAsync(string sandbox, IReadOnlyList<string> command, TimeSpan timeout, CancellationToken cancellationToken) =>
        throw new NotSupportedException("this sandbox runs nothing as root");
}

/// <summary>git on the VPS, outside every sandbox, with an optional environment for this one process.</summary>
public interface IGit
{
    Task<AgentResult> RunAsync(IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken);
}

/// <summary>The executor's verdict on a developer's work: passed with the commit and the changed files, or why not.</summary>
public sealed record WorkCheck(bool Passed, string Reason, string? Head, IReadOnlyList<string> Files, string? Output = null);

/// <summary>
/// The executor's side of a developer run (ADR-026). It prepares a fresh worktree from main inside
/// the sandbox, then trusts nothing the model says: it requires a clean worktree with commits,
/// runs the product's check itself in the sandbox (or a shorter one when CI must run the whole, ADR-153), takes the commits out as a bundle into its own
/// bare repository, checks there that they build on main and touch no protected path, and only
/// then pushes the branch as the factory. The token reaches git as a header in its environment.
/// </summary>
public sealed class DevelopmentWorkspace(ISandbox sandbox, IGit git, WorkspaceConfig config, string bareRoot)
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(5);
    private const string OriginMain = "refs/remotes/origin/main";

    /// <summary>A line git leaves around a conflict. Not the "=======" between: that also underlines a heading in Markdown.</summary>
    private const string ConflictMarker = "^(<<<<<<<|>>>>>>>) ";

    public string BareRepo(string repo) => Path.Combine(bareRoot, repo.Replace('/', Path.DirectorySeparatorChar) + ".git");

    /// <summary>
    /// A fresh worktree on the issue's branch from origin/main, with the factory's account as the
    /// commits' author (the sandbox has no git identity); returns main's commit it starts from.
    /// </summary>
    public Task<string> PrepareAsync(ProductRegistration product, Workspace w, string login, CancellationToken cancellationToken) =>
        SandboxGit.SerialAsync(() => PrepareAloneAsync(product, w, login, cancellationToken), cancellationToken);

    private async Task<string> PrepareAloneAsync(ProductRegistration product, Workspace w, string login, CancellationToken cancellationToken)
    {
        var box = product.Sandbox;
        await RequireAsync(box, ["git", "-C", w.RepoDir, "config", "user.name", login], "git config user.name", cancellationToken);
        await RequireAsync(box, ["git", "-C", w.RepoDir, "config", "user.email", $"{login}@users.noreply.github.com"], "git config user.email", cancellationToken);
        // ADR-155: a forced fetch of main, and the worktree at that exact commit, never at a name a stale ref could hold
        await RequireAsync(box, ["git", "-C", w.RepoDir, "fetch", "-q", "--no-tags", "origin", $"+refs/heads/main:{OriginMain}"], "git fetch in the sandbox", cancellationToken);
        var main = Sha((await RequireAsync(box, ["git", "-C", w.RepoDir, "rev-parse", OriginMain], "git rev-parse of main", cancellationToken)).Stdout)
            ?? throw new InvalidOperationException("git rev-parse gave no commit for main in the sandbox");
        await sandbox.ExecAsync(box, ["git", "-C", w.RepoDir, "worktree", "remove", "--force", w.Worktree], IncusAgentRunner.AgentHome, GitTimeout, cancellationToken);
        await WorktreeCleaner.ClearAsync(sandbox, box, w.Worktree, "clearing the old worktree", GitTimeout, cancellationToken);
        await WorktreeCleaner.ClearAsync(sandbox, box, w.Bundle, "clearing the old worktree", GitTimeout, cancellationToken);
        await RequireAsync(box, ["git", "-C", w.RepoDir, "worktree", "prune"], "git worktree prune", cancellationToken);
        await RequireAsync(box, ["mkdir", "-p", "--", Path.GetDirectoryName(w.Worktree)!.Replace('\\', '/')], "making the work folder", cancellationToken);
        await RequireAsync(box, ["git", "-C", w.RepoDir, "worktree", "add", "-q", "-B", w.Branch, w.Worktree, main], "git worktree add", cancellationToken);
        var head = await RequireAsync(box, ["git", "-C", w.Worktree, "rev-parse", "HEAD"], "git rev-parse", cancellationToken);
        return Sha(head.Stdout) == main
            ? main
            : throw new InvalidOperationException($"the new worktree isn't at main's head {main[..12]}: no model runs on a stale base");
    }

    /// <summary>
    /// The design Daniel approved (ADR-063) as the first commit on the developer's branch: its commit,
    /// recorded by the executor when it asked for the approval, fetched from the design branch and
    /// cherry-picked onto main. Returns the worktree's new head, from which the developer's own
    /// commits count; the PR carries the design's files, so the reviewer reads them too.
    /// </summary>
    public Task<string> ApplyDesignAsync(ProductRegistration product, Workspace w, int issue, string designSha, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(w);
        if (!PullRequests.IsSha(designSha))
        {
            throw new ArgumentException("the approved design needs a full commit");
        }

        return SandboxGit.SerialAsync(async () =>
        {
            var box = product.Sandbox;
            await RequireAsync(box, ["git", "-C", w.RepoDir, "fetch", "-q", "origin", $"+refs/heads/{DesignFiles.Branch(issue)}:refs/remotes/origin/{DesignFiles.Branch(issue)}"], "git fetch of the design branch", cancellationToken);
            await RequireAsync(box, ["git", "-C", w.RepoDir, "cat-file", "-e", designSha + "^{commit}"], $"finding the approved design's commit {designSha[..12]} (was the design branch rewritten?)", cancellationToken);
            await RequireAsync(box, ["git", "-C", w.Worktree, "cherry-pick", "--allow-empty", designSha], "cherry-picking the approved design", cancellationToken);
            var head = await RequireAsync(box, ["git", "-C", w.Worktree, "rev-parse", "HEAD"], "git rev-parse", cancellationToken);
            return Sha(head.Stdout) ?? throw new InvalidOperationException("git rev-parse gave no commit after the design");
        }, cancellationToken);
    }

    /// <summary>
    /// The issue's own earlier design from `factory/N-design` in the designer's worktree (ADR-185), so a redesign edits it
    /// instead of drawing it again. Only `design/issue-N/`, only the files a design has, as untracked files on today's main:
    /// every check of the designer's work sees them as its own. Nothing is taken when main already holds the folder, or when
    /// the branch is missing, unreadable or holds anything else; then the designer starts from main, as for a first design.
    /// </summary>
    public Task<EarlierDesign> RestoreDesignAsync(ProductRegistration product, Workspace w, int issue, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(product);
        ArgumentNullException.ThrowIfNull(w);
        return SandboxGit.SerialAsync(async () =>
        {
            var box = product.Sandbox;
            var dir = DesignFiles.Dir(issue);
            var branch = DesignFiles.Branch(issue);
            var remote = $"refs/remotes/origin/{branch}";
            string commit;
            try
            {
                var onMain = await RequireAsync(box, ["git", "-C", w.Worktree, "ls-files", "--", dir], "git ls-files of the design", cancellationToken);
                if (onMain.Stdout.Trim().Length > 0)
                {
                    return EarlierDesign.None($"main already holds {dir}/");
                }

                await RequireAsync(box, ["git", "-C", w.RepoDir, "fetch", "-q", "--no-tags", "origin", $"+refs/heads/{branch}:{remote}"], "git fetch of the design branch", cancellationToken);
                var tip = Sha((await RequireAsync(box, ["git", "-C", w.RepoDir, "rev-parse", remote], "git rev-parse of the design branch", cancellationToken)).Stdout);
                if (tip is null)
                {
                    return EarlierDesign.None($"{branch} has no readable commit");
                }

                commit = tip;
                var listing = await RequireAsync(box, ["git", "-C", w.RepoDir, "ls-tree", "-r", "-l", "-z", "--full-tree", commit, "--", dir + "/"], "git ls-tree of the design branch", cancellationToken);
                if (DesignCheck.Earlier(listing.Stdout, dir) is { } wrong)
                {
                    return EarlierDesign.None($"{branch} at {commit[..12]}: {wrong}");
                }
            }
            catch (InvalidOperationException ex)
            {
                return EarlierDesign.None(ex.Message);
            }

            try
            {
                // --worktree alone leaves the index at main, so the files stay untracked
                await RequireAsync(box, ["git", "-C", w.Worktree, "restore", $"--source={commit}", "--worktree", "--", dir], "git restore of the earlier design", cancellationToken);
                return new EarlierDesign(commit, $"the files of {branch} at {commit[..12]} are in {dir}/");
            }
            catch (InvalidOperationException ex)
            {
                // main has no such folder, so all of it is half a restore; no model runs on that
                await RequireAsync(box, ["rm", "-rf", "--", $"{w.Worktree}/{dir}"], "clearing a half-restored design", cancellationToken);
                return EarlierDesign.None(ex.Message);
            }
        }, cancellationToken);
    }

    /// <summary>
    /// The PR the review approved, brought onto today's main after a merge conflict (ADR-166): its commit, recorded
    /// by the merge gate when it sent the issue back, merged into the prepared worktree without a commit. What git
    /// can merge is staged; the rest holds conflict markers for the developer. Returns null when it is there, or why
    /// not: then the worktree is back as it was at <paramref name="startSha"/>, and the round builds from main.
    /// </summary>
    public Task<string?> CarryAsync(ProductRegistration product, Workspace w, string startSha, string approvedSha, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(w);
        if (!PullRequests.IsSha(startSha) || !PullRequests.IsSha(approvedSha))
        {
            throw new ArgumentException("carrying the approved work needs two full commits");
        }

        return SandboxGit.SerialAsync(async () =>
        {
            var box = product.Sandbox;
            var remote = $"refs/remotes/origin/{w.Branch}";
            try
            {
                await RequireAsync(box, ["git", "-C", w.RepoDir, "fetch", "-q", "--no-tags", "origin", $"+refs/heads/{w.Branch}:{remote}"], "git fetch of the PR's branch", cancellationToken);
                var fetched = await RequireAsync(box, ["git", "-C", w.RepoDir, "rev-parse", remote], "git rev-parse of the PR's branch", cancellationToken);
                if (Sha(fetched.Stdout) != approvedSha)
                {
                    return $"the PR's branch isn't at the approved commit {approvedSha[..12]} any more";
                }

                // exit 1 is a conflict: the expected case, left in the files with main's, the old and the PR's lines
                var merge = await sandbox.ExecAsync(box, ["git", "-C", w.Worktree, "-c", "merge.conflictStyle=diff3", "merge", "--squash", approvedSha], IncusAgentRunner.AgentHome, GitTimeout, cancellationToken);
                var changed = (await RequireAsync(box, ["git", "-C", w.Worktree, "diff", "--name-only", "--no-renames", "-z", startSha], "git diff of the merge", cancellationToken))
                    .Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                // Daniel may have added a protected change to the PR himself: carried, it would fail every check of this round
                var isProtected = changed.Any(f => config.ProtectedPaths.Any(g => Glob.IsMatch(f, g)));
                if (!merge.TimedOut && merge.ExitCode is 0 or 1 && changed.Length > 0 && !isProtected)
                {
                    return null;
                }

                await ResetAsync(box, w, startSha, cancellationToken);
                return isProtected
                    ? "the PR changes protected paths, which only a human may push"
                    : $"git merge gave nothing to work on (exit {merge.ExitCode.ToString(CultureInfo.InvariantCulture)}): {Tail(SecretMasker.Mask(merge.Stderr))}";
            }
            catch (InvalidOperationException ex)
            {
                await ResetAsync(box, w, startSha, cancellationToken);
                return ex.Message;
            }
        }, cancellationToken);
    }

    /// <summary>The worktree as it was; if even that fails the stage fails, as no model may run on half a merge.</summary>
    private Task<AgentResult> ResetAsync(string box, Workspace w, string startSha, CancellationToken cancellationToken) =>
        RequireAsync(box, ["git", "-C", w.Worktree, "reset", "-q", "--hard", startSha], "git reset after a failed merge", cancellationToken);

    /// <summary>
    /// Every check before anything leaves the sandbox, then the bundle into the executor's bare
    /// repository and the checks there. Passed means the branch is ready to push. With <paramref name="mergeGate"/>
    /// (the merge gate covers the product) the product's shorter command may stand in for the whole check (ADR-153).
    /// With <paramref name="carried"/> (ADR-166) no commit may add a conflict marker: a document with one builds.
    /// </summary>
    public async Task<WorkCheck> CheckAsync(ProductRegistration product, Workspace w, string baseSha, TimeSpan checkTimeout, string publicUrl, CancellationToken cancellationToken,
        string? onlyUnder = null, string? startSha = null, bool mergeGate = false, bool carried = false)
    {
        var box = product.Sandbox;
        var command = config.CheckFor(product, mergeGate);
        var name = string.Join(' ', command);
        var status = await sandbox.ExecAsync(box, ["git", "status", "--porcelain"], w.Worktree, GitTimeout, cancellationToken);
        if (status.ExitCode != 0)
        {
            return Fail("git status failed in the worktree");
        }

        if (status.Stdout.Trim().Length > 0)
        {
            return Fail("the worktree has uncommitted changes", status.Stdout);
        }

        var head = Sha((await sandbox.ExecAsync(box, ["git", "rev-parse", "HEAD"], w.Worktree, GitTimeout, cancellationToken)).Stdout);
        if (head is null)
        {
            return Fail("git rev-parse gave no commit in the worktree");
        }

        if (head == (startSha ?? baseSha))
        {
            return Fail(onlyUnder is null ? "the developer made no commit" : "the designer's work has no commit");
        }

        // a design is HTML, CSS and pictures in its own folder: no product code to check (ADR-063)
        var check = onlyUnder is null
            ? await sandbox.ExecAsync(box, command, w.Worktree, checkTimeout, cancellationToken)
            : new AgentResult(0, "", "", false, TimeSpan.Zero);
        if (check.TimedOut)
        {
            return Fail($"`{name}` didn't finish within {checkTimeout.TotalMinutes} min (budgets.yml timeouts_minutes.check)", check.Stdout + check.Stderr);
        }

        if (check.ExitCode != 0)
        {
            return Fail($"`{name}` failed (exit {check.ExitCode.ToString(CultureInfo.InvariantCulture)})", check.Stdout + check.Stderr);
        }

        // ADR-036: the product's CI scans every commit of the PR for secrets, so the factory does too, before anything leaves
        var scan = await sandbox.ExecAsync(box, SecretScan.Command(w, baseSha, head), w.Worktree, SecretScan.Timeout, cancellationToken);
        if (scan.TimedOut || scan.ExitCode != 0)
        {
            return Fail(scan.ExitCode == SecretScan.LeaksExit
                ? "the secret scan (gitleaks, as the product's CI runs it) found key-shaped text in the branch's commits: build such test values at run time, and rewrite every commit that holds one"
                : $"the secret scan couldn't run (exit {scan.ExitCode.ToString(CultureInfo.InvariantCulture)}{(scan.TimedOut ? ", timed out" : "")})", scan.Stdout + scan.Stderr);
        }

        var bundle = await sandbox.ExecAsync(box, ["git", "bundle", "create", "-q", w.Bundle, $"refs/heads/{w.Branch}", "^" + baseSha], w.Worktree, GitTimeout, cancellationToken);
        if (bundle.ExitCode != 0)
        {
            return Fail("git bundle create failed in the sandbox", bundle.Stderr);
        }

        // outside the sandbox from here: the executor's own bare repository, no working tree, no hooks from the product
        var bare = BareRepo(w.Repo);
        var local = Path.Combine(bareRoot, $"{w.Repo.Replace('/', '-')}-{w.Issue.ToString(CultureInfo.InvariantCulture)}.bundle");
        Directory.CreateDirectory(bareRoot);
        if (!Directory.Exists(bare))
        {
            await RequireLocalAsync(["init", "-q", "--bare", bare], "git init", cancellationToken);
        }

        await sandbox.PullAsync(box, w.Bundle, local, cancellationToken);
        try
        {
            await SandboxGit.SerialAsync(async () =>
            {
                await RequireLocalAsync(["-C", bare, "fetch", "-q", "--no-tags", publicUrl, "+refs/heads/main:refs/heads/main"], "git fetch of main", cancellationToken);
                await RequireLocalAsync(["-C", bare, "bundle", "verify", "-q", local], "git bundle verify", cancellationToken);
                await RequireLocalAsync(["-C", bare, "fetch", "-q", "--no-tags", local, $"+refs/heads/{w.Branch}:refs/heads/{w.Branch}"], "git fetch of the bundle", cancellationToken);
            }, cancellationToken);
        }
        finally
        {
            File.Delete(local);
        }

        var fetched = Sha((await git.RunAsync(["-C", bare, "rev-parse", $"refs/heads/{w.Branch}"], null, cancellationToken)).Stdout);
        if (fetched != head)
        {
            return Fail("the bundle's branch isn't the worktree's commit");
        }

        if ((await git.RunAsync(["-C", bare, "merge-base", "--is-ancestor", baseSha, "refs/heads/main"], null, cancellationToken)).ExitCode != 0
            || (await git.RunAsync(["-C", bare, "merge-base", "--is-ancestor", baseSha, head], null, cancellationToken)).ExitCode != 0)
        {
            return Fail("the branch doesn't start from the worktree's main commit (was it reset or rebased onto another branch?)");
        }

        var diff = await RequireLocalAsync(["-C", bare, "diff", "--name-only", "--no-renames", "-z", baseSha, head], "git diff", cancellationToken);
        var files = diff.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (files.Count == 0)
        {
            return Fail("the commits change no file");
        }

        if (carried)
        {
            var markers = await RequireLocalAsync(["-C", bare, "diff", "--name-only", "--no-renames", "-z", "-G", ConflictMarker, baseSha, head], "git diff for conflict markers", cancellationToken);
            if (markers.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } unresolved)
            {
                return Fail($"a merge conflict is still in {string.Join(", ", unresolved.Take(5))}: the commit holds its markers");
            }
        }

        var touched = files.Where(f => config.ProtectedPaths.Any(g => Glob.IsMatch(f, g))).ToList();
        if (touched.Count > 0)
        {
            return new WorkCheck(false, $"the change touches protected paths (models.yml workspace.protected_paths): {string.Join(", ", touched.Take(5))}", head, files);
        }

        var outside = onlyUnder is null ? [] : files.Where(f => !f.StartsWith(onlyUnder + "/", StringComparison.Ordinal)).ToList();
        return outside.Count > 0
            ? new WorkCheck(false, $"the design may change only {onlyUnder}/, not {string.Join(", ", outside.Take(5))}", head, files)
            : new WorkCheck(true, onlyUnder is null
                ? $"{Count(files.Count, "file")} changed, `{name}` passed{(ReferenceEquals(command, config.Check) ? "" : $"; CI runs `{string.Join(' ', config.Check)}` on the PR (ADR-153)")}"
                : $"{Count(files.Count, "file")} in {onlyUnder}/, the secret scan passed", head, files);
    }

    /// <summary>The most of one migration that is read; a longer one counts as unread.</summary>
    private const int MaxMigration = 100_000;

    /// <summary>
    /// What the checked commits change, for the top of the PR (ADR-172), read from the executor's bare repository. Null when
    /// git can't say: it decides nothing, so it never stops a PR.
    /// </summary>
    public async Task<ChangeFacts?> FactsAsync(Workspace w, string baseSha, string head, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(w);
        var bare = BareRepo(w.Repo);
        try
        {
            var numstat = await RequireLocalAsync(["-C", bare, "diff", "--numstat", "--no-renames", baseSha, head], "git diff --numstat", cancellationToken);
            var files = Numstat.Parse(numstat.Stdout);
            var manifests = files.Select(f => f.Path).Where(ChangeFacts.IsManifest).ToList();
            var packages = manifests.Count == 0 ? ""
                : (await RequireLocalAsync(["-C", bare, "diff", "--no-renames", "--no-color", "--no-ext-diff", baseSha, head, "--", .. manifests], "git diff of the dependencies", cancellationToken)).Stdout;

            // a migration is a new file: one that only changed has no steps of its own to show, and the diff has it
            var added = await RequireLocalAsync(["-C", bare, "diff", "--name-only", "--no-renames", "--diff-filter=A", "-z", baseSha, head], "git diff of new files", cancellationToken);
            var migrations = new List<(string, string)>();
            foreach (var path in added.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(SchemaChange.IsMigration))
            {
                var text = (await RequireLocalAsync(["-C", bare, "show", $"{head}:{path}"], "git show of a migration", cancellationToken)).Stdout;
                migrations.Add((path, text.Length > MaxMigration ? "" : text));
            }

            return new ChangeFacts(PrSize.Of(files.Select(f => (f.Path, f.ChangedLines))), DependencyDiff.AddedPackages(packages), manifests, SchemaChange.Read(migrations));
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Pushes the checked branch from the bare repository as the factory; overwrites only its own factory/ branch.</summary>
    public async Task PushAsync(Workspace w, string head, string publicUrl, string token, CancellationToken cancellationToken)
    {
        if (!w.Branch.StartsWith(Workspace.BranchPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("the factory pushes only factory/ branches");
        }

        var result = await git.RunAsync(["-C", BareRepo(w.Repo), "push", "-q", publicUrl, $"+{head}:refs/heads/{w.Branch}"], PushEnvironment(token), cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"git push failed: {Tail(SecretMasker.Mask(result.Stderr.Replace(token, "***", StringComparison.Ordinal)))}");
        }
    }

    /// <summary>
    /// The token as an HTTP header in git's environment (as actions/checkout does), never in an
    /// argument other users could see; no prompts, no system or user git config.
    /// </summary>
    public static IReadOnlyDictionary<string, string> PushEnvironment(string token) => new Dictionary<string, string>
    {
        ["GIT_CONFIG_NOSYSTEM"] = "1",
        ["GIT_CONFIG_GLOBAL"] = "/dev/null",
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GIT_CONFIG_COUNT"] = "1",
        ["GIT_CONFIG_KEY_0"] = "http.https://github.com/.extraheader",
        ["GIT_CONFIG_VALUE_0"] = "AUTHORIZATION: basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + token)),
    };

    private async Task<AgentResult> RequireAsync(string box, IReadOnlyList<string> command, string what, CancellationToken cancellationToken)
    {
        var result = await sandbox.ExecAsync(box, command, IncusAgentRunner.AgentHome, GitTimeout, cancellationToken);
        return result.ExitCode == 0
            ? result
            : throw new InvalidOperationException($"{what} failed: {Tail(SecretMasker.Mask(result.Stderr))}");
    }

    private async Task<AgentResult> RequireLocalAsync(IReadOnlyList<string> args, string what, CancellationToken cancellationToken)
    {
        var result = await git.RunAsync(args, null, cancellationToken);
        return result.ExitCode == 0
            ? result
            : throw new InvalidOperationException($"{what} failed: {Tail(SecretMasker.Mask(result.Stderr))}");
    }

    private static WorkCheck Fail(string reason, string? output = null) => new(false, reason, null, [], output);

    private static string? Sha(string text)
    {
        var s = text.Trim();
        return s.Length == 40 && s.All(char.IsAsciiHexDigitLower) ? s : null;
    }

    private static string Count(int n, string what) => $"{n.ToString(CultureInfo.InvariantCulture)} {what}{(n == 1 ? "" : "s")}";

    private static string Tail(string text) => text.Length <= 500 ? text.Trim() : text[^500..].Trim();
}

/// <summary>What a developer is told when its worktree already holds the approved PR (ADR-166).</summary>
public static class CarriedWork
{
    /// <summary>How the input's source ends; developer.md names it.</summary>
    public const string Source = "the approved change, merged onto today's main (from the factory)";

    /// <summary>The factory's own text with two commits it checked; no file name or other text of the PR.</summary>
    public static StageInput Input(string repo, int issue, string approvedSha, string startSha, bool answered = false) =>
        new($"{repo}#{issue.ToString(CultureInfo.InvariantCulture)}: {Source}",
            $"The review approved `{approvedSha}`, then main moved and the two conflict. That commit is already merged into your worktree, uncommitted, on top of `{startSha}`. `git status` lists the files with conflicts."
            + (answered ? " Daniel sent it back with an `/answer`, in the thread: do what it asks too. Where it asks for more than resolving the conflicts, it wins." : ""),
            true);
}

/// <summary>The PR and comments a developer run writes; everything the model wrote is shown as its own text.</summary>
public static class DevelopmentMarkdown
{
    public const int MaxOutput = 3000;

    /// <summary>The heading of the developer's notes in its issue comment; developer.md names it (ADR-144).</summary>
    public const string NotesHeading = "### Notes for the next round";

    public static string Title(JsonObject output) => (output["title"]?.GetValue<string>() ?? "").Trim() is { Length: > 0 } t ? t : "Factory change";

    public static string PrBody(JsonObject output, int issue, WorkCheck check, string? traceId, string? overview = null)
    {
        var sb = new StringBuilder();
        if (overview is not null)
        {
            sb.AppendLine(overview);
        }

        sb.AppendLine(CultureInfo.InvariantCulture, $"Closes #{issue.ToString(CultureInfo.InvariantCulture)}").AppendLine();
        sb.AppendLine("## Technical summary").AppendLine().AppendLine((output["summary"]?.GetValue<string>() ?? "").Trim()).AppendLine();
        if (output["tests"] is JsonArray { Count: > 0 } tests)
        {
            sb.AppendLine("## Tests per acceptance criterion").AppendLine().AppendLine("| Criterion | Test |").AppendLine("| --- | --- |");
            foreach (var t in tests.OfType<JsonObject>())
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"| {Cell(t["criterion"])} | {Cell(t["test"])} |");
            }

            sb.AppendLine();
        }

        if (output["proposals"] is JsonArray { Count: > 0 } proposals)
        {
            sb.AppendLine("## Proposals (not in this change)").AppendLine();
            foreach (var p in proposals)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- {p?.GetValue<string>()}");
            }

            sb.AppendLine();
        }

        if (ProtectedChanges(output) is { Count: > 0 } changes)
        {
            sb.AppendLine("## Changes the factory may not make").AppendLine();
            sb.AppendLine("The spec needs these in protected paths (models.yml `workspace.protected_paths`). The factory never pushes them: add them to this branch yourself before merging.").AppendLine();
            foreach (var (path, change) in changes)
            {
                var fence = Diagnosis.Fence(change);
                sb.AppendLine(CultureInfo.InvariantCulture, $"`{path.Replace("`", "", StringComparison.Ordinal)}`").AppendLine();
                sb.AppendLine(fence + "text").AppendLine(change.Trim()).AppendLine(fence).AppendLine();
            }
        }

        sb.AppendLine("## Checked by the factory").AppendLine().AppendLine(check.Reason + ".").AppendLine();
        if (output["injection_suspected"]?.GetValue<bool>() == true)
        {
            sb.AppendLine("> ⚠️ The developer reported text aimed at the factory's agents. It moved nothing; look at the ticket's inputs.").AppendLine();
        }

        sb.AppendLine(Footer(traceId));
        return sb.ToString();
    }

    /// <summary>What the developer says a human must change in protected paths, as (path, change).</summary>
    public static IReadOnlyList<(string Path, string Change)> ProtectedChanges(JsonObject output) =>
        output["protected_changes"] is JsonArray items
            ? items.OfType<JsonObject>().Select(i => (i["path"]?.GetValue<string>() ?? "", i["change"]?.GetValue<string>() ?? "")).ToList()
            : [];

    /// <summary>The issue comment once the PR is open; it says when the PR waits for a change only a human may make.</summary>
    public static string Opened(string url, WorkCheck check, string? traceId, int protectedChanges = 0, JsonObject? output = null) =>
        $"""
        ## Pull request opened

        {url}

        {check.Reason}.{(protectedChanges > 0 ? $" It needs {protectedChanges.ToString(CultureInfo.InvariantCulture)} change(s) in protected paths that only a human may make: see the PR." : "")}

        {Notes(output)}{Footer(traceId)}
        """;

    /// <summary>What a failed check asks Daniel for.</summary>
    public const string AnswerLine = "Answer with `/answer <what to do>` to send it back to development, or `/reject <reason>`.";

    /// <summary>What a first failed check says instead: the developer runs again by itself (ADR-110).</summary>
    public const string RetryLine = "The factory runs the developer again by itself, once, with this output (ADR-110). If that run fails the checks too, the issue waits for you.";

    /// <summary>The issue comment when the executor's checks stopped the work: what failed, and the output fenced so it can't close its fence.</summary>
    public static string Failed(WorkCheck check, string branch, string? traceId, JsonObject? developed = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## The developer's work didn't pass the factory's checks").AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"{check.Reason}. Nothing was pushed; the work stays on `{branch}` in the sandbox.").AppendLine();
        if (check.Output is { Length: > 0 } output)
        {
            var text = SecretMasker.Mask(output.Trim());
            text = text.Length <= MaxOutput ? text : "…\n" + text[^MaxOutput..];
            var fence = Diagnosis.Fence(text);
            sb.AppendLine(fence + "text").AppendLine(text).AppendLine(fence).AppendLine();
        }

        sb.AppendLine(AnswerLine).AppendLine();
        sb.Append(Notes(developed)).AppendLine(Footer(traceId));
        return sb.ToString();
    }

    /// <summary>
    /// What the run learned, for the next round's developer, who reads this comment (ADR-031, ADR-144); empty without any.
    /// Quoted, so no line of the model's text can pass for a heading, a command or another stage's footer.
    /// </summary>
    private static string Notes(JsonObject? output)
    {
        var notes = (output?["notes"]?.GetValue<string>() ?? "").Trim();
        return notes.Length == 0 ? "" : $"{NotesHeading}\n\n> {SecretMasker.Mask(notes).ReplaceLineEndings("\n> ")}\n\n";
    }

    private static string Cell(JsonNode? node) => (node?.GetValue<string>() ?? "").Replace("|", "\\|", StringComparison.Ordinal).ReplaceLineEndings(" ");

    private static string Footer(string? traceId) =>
        OutputMarkdown.FooterStart(DeveloperThread.Developer) + (traceId is null ? "" : $", trace `{traceId}`") + ".</sub>";
}

/// <summary>What a developer run ended in: the PR when one was opened, the move, and the comment for the issue.</summary>
public sealed record DevelopmentOutcome(WorkCheck Check, IssueDecision Decision, string Comment, string? PrUrl, bool Posted)
{
    /// <summary>A first failed check since a human answered: commented, no move, the next tick runs the developer again (ADR-110).</summary>
    public bool Retried { get; init; }
}

/// <summary>
/// The end of a developer run with a valid output (ADR-026). The executor checks the work; a
/// failed check moves the issue to needs-human by system on <c>checks_failed</c> and pushes
/// nothing. A passed check pushes the branch, opens the PR (or finds the one already open for the
/// branch) and moves the issue on <c>pr_opened</c>. Without <c>post</c> it checks and moves nothing.
/// </summary>
public sealed class DevelopmentRun(TransitionRules rules, IssueStage stage, IGh gh, IGitHubTokenSource tokens,
    DevelopmentWorkspace workspace, Workspace work, string baseSha, TimeSpan checkTimeout, string? startSha = null, bool mergeGate = false, bool carried = false, AppCamera? camera = null)
{
    public const string ChecksFailed = "checks_failed";
    public const string PrOpened = "pr_opened";

    public static string PublicUrl(string repo) => $"https://github.com/{repo}.git";

    public async Task<DevelopmentOutcome> FinishAsync(StageRequest request, StageResult result, string from, bool post, CancellationToken cancellationToken)
    {
        var output = result.Output ?? throw new InvalidOperationException("a developer run without output has nothing to check");
        var repo = request.Product.MainRepo;
        var check = await workspace.CheckAsync(request.Product, work, baseSha, checkTimeout, PublicUrl(repo), cancellationToken, startSha: startSha, mergeGate: mergeGate, carried: carried);
        if (!check.Passed)
        {
            var stop = rules.Resolve(from, TransitionRules.SystemActor, ChecksFailed);
            var decision = new IssueDecision(stop.To is null ? null : ChecksFailed, stop.To, check.Reason, [], null)
            {
                Summary = stop.To == TransitionRules.NeedsHuman ? HumanBrief.ChecksFailed(check.Reason) : null,
            };
            var comment = DevelopmentMarkdown.Failed(check, work.Branch, result.TraceId, output);
            // ADR-110: the first failed check since a human answered goes back to the developer by itself
            if (post && stage.RetryOnce(repo, request.Issue, request.Role, IssueStage.ChecksRetryOutcome, HumanBrief.ChecksFailed(check.Reason)))
            {
                var retry = comment.Replace(DevelopmentMarkdown.AnswerLine, DevelopmentMarkdown.RetryLine, StringComparison.Ordinal);
                await stage.CommentAsync(repo, request.Issue, request.Role, retry, cancellationToken);
                return new(check, new IssueDecision(null, null, "the first failed check since a human answered: the developer runs again (ADR-110)", [], null), retry, null, true) { Retried = true };
            }

            if (post)
            {
                await stage.ApplyAsync(repo, request.Issue, request.Role, from, decision, comment, cancellationToken, actor: TransitionRules.SystemActor);
            }

            return new(check, decision, comment, null, post);
        }

        var facts = await workspace.FactsAsync(work, baseSha, check.Head!, cancellationToken);
        var move = rules.Resolve(from, request.Role, PrOpened);
        var opened = new IssueDecision(move.To is null ? null : PrOpened, move.To, move.Reason, [], null);
        if (!post)
        {
            return new(check, opened, DevelopmentMarkdown.PrBody(output, request.Issue, check, result.TraceId, ChangeOverview.Render(facts, output)), null, false);
        }

        if (opened.To is null)
        {
            throw new InvalidOperationException($"transitions.yml has no move for an opened PR: {move.Reason}");
        }

        var token = await tokens.TokenAsync(repo, cancellationToken);
        await workspace.PushAsync(work, check.Head!, PublicUrl(repo), token, cancellationToken);
        var overview = ChangeOverview.Render(facts, output, await ScreensAsync(request.Product, token, cancellationToken));
        var body = DevelopmentMarkdown.PrBody(output, request.Issue, check, result.TraceId, overview);
        var url = await OpenPrAsync(repo, DevelopmentMarkdown.Title(output), body, overview, cancellationToken);
        var note = DevelopmentMarkdown.Opened(url, check, result.TraceId, DevelopmentMarkdown.ProtectedChanges(output).Count, output);
        await stage.ApplyAsync(repo, request.Issue, request.Role, from, opened, note, cancellationToken);
        return new(check, opened, note, url, true);
    }

    /// <summary>The app's pictures on their own branch, as Markdown; null when the ticket has no camera, and a word when it left none (ADR-173).</summary>
    private async Task<string?> ScreensAsync(ProductRegistration product, string token, CancellationToken cancellationToken)
    {
        if (camera is null)
        {
            return null;
        }

        if (await camera.CollectAsync(product.Sandbox, work, workspace.BareRepo(work.Repo), cancellationToken) is { } screens)
        {
            try
            {
                await workspace.PushAsync(work with { Branch = AppScreens.Branch(work.Issue) }, screens.Commit, PublicUrl(work.Repo), token, cancellationToken);
                return AppScreens.Markdown(work.Repo, screens);
            }
            catch (InvalidOperationException)
            {
                // the change itself is pushed: a PR without pictures beats none
            }
        }

        return "### Screens\n\nThis ticket changes a screen, but there are no usable pictures of the app from this run.\n";
    }

    /// <summary>The open PR for the branch, or a new one: a second run after a failed move doesn't open two.</summary>
    private async Task<string> OpenPrAsync(string repo, string title, string body, string overview, CancellationToken cancellationToken)
    {
        var list = await gh.RunAsync(repo, ["pr", "list", "--repo", repo, "--head", work.Branch, "--state", "open", "--json", "url", "--jq", ".[0].url // empty"], null, cancellationToken);
        if (list.ExitCode != 0)
        {
            throw new InvalidOperationException($"gh pr list failed: {SecretMasker.Mask(list.Stderr.Trim())}");
        }

        if (list.Stdout.Trim() is { Length: > 0 } existing)
        {
            await RefreshAsync(repo, existing, overview, cancellationToken);
            return existing;
        }

        var create = await gh.RunAsync(repo, ["pr", "create", "--repo", repo, "--base", "main", "--head", work.Branch, "--title", title, "--body-file", "-"], body, cancellationToken);
        if (create.ExitCode != 0)
        {
            throw new InvalidOperationException($"the branch is pushed, but gh pr create failed: {SecretMasker.Mask(create.Stderr.Trim())}");
        }

        return create.Stdout.Trim().Split('\n')[^1].Trim();
    }

    /// <summary>
    /// A later round's overview in the open PR's description; the rest stays, as a human may have edited it (ADR-172).
    /// The branch is pushed by now, so an old overview is no reason to stop: a failure leaves it.
    /// </summary>
    private async Task RefreshAsync(string repo, string url, string overview, CancellationToken cancellationToken)
    {
        var number = url[(url.LastIndexOf('/') + 1)..];
        var view = await gh.RunAsync(repo, ["pr", "view", number, "--repo", repo, "--json", "body", "--jq", ".body"], null, cancellationToken);
        if (view.ExitCode == 0)
        {
            await gh.RunAsync(repo, ["pr", "edit", number, "--repo", repo, "--body-file", "-"], ChangeOverview.Replace(view.Stdout.TrimEnd(), overview), cancellationToken);
        }
    }
}

/// <summary>
/// One git setup at a time in a product's sandbox clone and the executor's bare repositories:
/// stages that run at once (ADR-034) share them, and git's lock files fail a second writer
/// instead of making it wait.
/// </summary>
public static class SandboxGit
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<T> SerialAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        await Gate.WaitAsync(cancellationToken);
        try
        {
            return await work();
        }
        finally
        {
            Gate.Release();
        }
    }

    public static Task SerialAsync(Func<Task> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        return SerialAsync(async () =>
        {
            await work();
            return true;
        }, cancellationToken);
    }
}

/// <summary>
/// The secret scan of a developer's commits (ADR-036): gitleaks, the version the product's CI runs
/// (gitleaks-action), from an image pinned by digest, in the sandbox's Docker without a network.
/// It reads the clone and the worktree read-only and scans only the branch's own commits, with the
/// repo's own gitleaks config; findings print with their secrets redacted.
/// </summary>
public static class SecretScan
{
    /// <summary>gitleaks 8.24.3.</summary>
    public const string Image = "zricethezav/gitleaks@sha256:e1b35e12a8c6fa8901f060459cfb6b2fc4c484d3afbe3b029733a3bbfab07055";

    /// <summary>The exit code for findings; any other non-zero exit means the scan didn't run.</summary>
    public const int LeaksExit = 3;

    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    // the paths and commits are the factory's own, passed as arguments to the script, never spliced into it
    private const string Script =
        "exec docker run --rm --network none --user \"$(id -u):$(id -g)\" -e HOME=/tmp "
        + "-v \"$1:$1:ro\" -v \"$2:$2:ro\" -w \"$2\" \"$3\" "
        + "git . --log-opts=\"$4..$5\" --redact --no-banner --no-color --verbose --exit-code 3";

    public static IReadOnlyList<string> Command(Workspace w, string baseSha, string head)
    {
        ArgumentNullException.ThrowIfNull(w);
        if (!PullRequests.IsSha(baseSha) || !PullRequests.IsSha(head))
        {
            throw new ArgumentException("the secret scan needs two full commits");
        }

        return ["sh", "-c", Script, "secret-scan", w.RepoDir, w.Worktree, Image, baseSha, head];
    }
}
