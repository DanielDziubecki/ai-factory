using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Core.GitHub;

namespace Factory.Core.Stages;

/// <summary>A pull request as GitHub showed it when the review started: all of it untrusted.</summary>
public sealed record PullRequestSnapshot(int Number, string Url, string Title, string Body, string HeadBranch, string HeadSha,
    string Author, bool Open, bool CrossRepository, IReadOnlyList<IssueComment> Comments)
{
    /// <summary>Parses `gh pr view --json` with <see cref="PullRequests.ViewFields"/>.</summary>
    public static PullRequestSnapshot Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new PullRequestSnapshot(
                root.GetProperty("number").GetInt32(),
                root.GetProperty("url").GetString() ?? "",
                root.TryGetProperty("title", out var title) ? title.GetString() ?? "" : "",
                root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
                root.GetProperty("headRefName").GetString() ?? "",
                root.GetProperty("headRefOid").GetString() ?? "",
                PullRequests.Login(root),
                root.GetProperty("state").GetString() == "OPEN",
                root.TryGetProperty("isCrossRepository", out var cross) && cross.ValueKind != JsonValueKind.False,
                root.TryGetProperty("comments", out var comments)
                    ? comments.EnumerateArray().Select(c => new IssueComment(PullRequests.Login(c), c.GetProperty("body").GetString() ?? "",
                        c.TryGetProperty("url", out var url) ? url.GetString() : null)).ToList()
                    : []);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidOperationException("gh pr view returned no pull request", ex);
        }
    }
}

/// <summary>
/// The pull request a reviewer works on (ADR-030): the one open PR the developer stage opened for
/// the issue. It is found by facts the factory controls, never by issue or PR text: the author is
/// the factory's own account, the head is a <c>factory/&lt;N&gt;-&lt;slug&gt;</c> branch in the
/// same repository, and the head commit is a full SHA. Anything else fails closed.
/// </summary>
public static partial class PullRequests
{
    public const string ListFields = "number,headRefName,author,isCrossRepository";
    public const string ViewFields = "number,url,title,body,headRefName,headRefOid,author,state,isCrossRepository,comments";

    /// <summary>The most of the diff a prompt carries; the model reads the rest in the worktree.</summary>
    public const int MaxDiffChars = 80_000;

    /// <summary>The branch the developer stage pushes for this issue: <c>factory/N-slug</c>, letters, digits and dashes only.</summary>
    public static bool IsFactoryBranch(string branch, int issue) =>
        branch.StartsWith($"{Workspace.BranchPrefix}{issue.ToString(CultureInfo.InvariantCulture)}-", StringComparison.Ordinal)
        && FactoryBranch().IsMatch(branch);

    public static bool IsSha(string sha) => sha.Length == 40 && sha.All(char.IsAsciiHexDigitLower);

    /// <summary>The number of the one open PR the factory opened for the issue, from `gh pr list --json ListFields`.</summary>
    public static int ForIssue(string listJson, int issue, string factoryLogin)
    {
        List<int> numbers;
        try
        {
            using var doc = JsonDocument.Parse(listJson);
            numbers = doc.RootElement.EnumerateArray()
                .Where(p => IsFactoryBranch(p.GetProperty("headRefName").GetString() ?? "", issue)
                    && string.Equals(Login(p), factoryLogin, StringComparison.OrdinalIgnoreCase)
                    && !(p.TryGetProperty("isCrossRepository", out var cross) && cross.ValueKind != JsonValueKind.False))
                .Select(p => p.GetProperty("number").GetInt32())
                .ToList();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidOperationException("gh pr list returned no list of pull requests", ex);
        }

        var n = issue.ToString(CultureInfo.InvariantCulture);
        return numbers switch
        {
            [var one] => one,
            [] => throw new InvalidOperationException($"no open PR by {factoryLogin} from a {Workspace.BranchPrefix}{n}- branch: the developer stage opens it"),
            _ => throw new InvalidOperationException($"{numbers.Count.ToString(CultureInfo.InvariantCulture)} open PRs by {factoryLogin} for issue {n}; close all but one"),
        };
    }

    /// <summary>The PR, if it is still one the reviewer may work on; otherwise why not.</summary>
    public static PullRequestSnapshot Require(PullRequestSnapshot pr, int issue, string factoryLogin)
    {
        var why = !pr.Open ? "it is not open"
            : !string.Equals(pr.Author, factoryLogin, StringComparison.OrdinalIgnoreCase) ? $"its author isn't {factoryLogin}"
            : pr.CrossRepository ? "its head is in another repository"
            : !IsFactoryBranch(pr.HeadBranch, issue) ? $"its head isn't a {Workspace.BranchPrefix}{issue.ToString(CultureInfo.InvariantCulture)}- branch"
            : !IsSha(pr.HeadSha) ? "its head commit isn't a full SHA"
            : null;
        return why is null ? pr : throw new InvalidOperationException($"PR #{pr.Number.ToString(CultureInfo.InvariantCulture)} can't be reviewed: {why}");
    }

    /// <summary>The issue's PR as GitHub shows it now, checked with <see cref="Require"/>.</summary>
    public static async Task<PullRequestSnapshot> FindAsync(IGh gh, string repo, int issue, string factoryLogin, CancellationToken cancellationToken)
    {
        var list = await RequireAsync(gh, repo, ["pr", "list", "--repo", repo, "--state", "open", "--limit", "100", "--json", ListFields], "gh pr list", cancellationToken);
        return await ViewAsync(gh, repo, ForIssue(list, issue, factoryLogin), issue, factoryLogin, cancellationToken);
    }

    public static async Task<PullRequestSnapshot> ViewAsync(IGh gh, string repo, int number, int issue, string factoryLogin, CancellationToken cancellationToken)
    {
        var view = await RequireAsync(gh, repo, ["pr", "view", Number(number), "--repo", repo, "--json", ViewFields], "gh pr view", cancellationToken);
        return Require(PullRequestSnapshot.Parse(view), issue, factoryLogin);
    }

    public static Task<string> DiffAsync(IGh gh, string repo, int number, CancellationToken cancellationToken) =>
        RequireAsync(gh, repo, ["pr", "diff", Number(number), "--repo", repo], "gh pr diff", cancellationToken);

    /// <summary>The diff, cut at a line end before <paramref name="max"/> characters, with a note that says so.</summary>
    public static string CutDiff(string diff, int max = MaxDiffChars)
    {
        if (diff.Length <= max)
        {
            return diff.Length == 0 ? "(the diff is empty)" : diff;
        }

        var end = diff.LastIndexOf('\n', max - 1);
        var kept = end > 0 ? diff[..(end + 1)] : diff[..max];
        return kept + $"(the diff is cut here: {kept.Length.ToString(CultureInfo.InvariantCulture)} of {diff.Length.ToString(CultureInfo.InvariantCulture)} characters; read the rest of the changed files in the worktree)\n";
    }

    /// <summary>
    /// The PR's title and body, its diff and each comment, each as its own block naming its source
    /// and author. Blocks by accounts in <paramref name="trusted"/> skip the injection gate
    /// (ADR-027); the diff is code, and the gate always reads it.
    /// </summary>
    public static IReadOnlyList<StageInput> Inputs(string repo, PullRequestSnapshot pr, string diff, IReadOnlySet<string>? trusted = null)
    {
        bool Trusted(string login) => trusted?.Contains(login) == true;
        var n = Number(pr.Number);
        var inputs = new List<StageInput>
        {
            new($"{repo} PR #{n} (title and body) by {pr.Author}", $"# {pr.Title}\n\n{pr.Body}", Trusted(pr.Author)),
            new($"{repo} PR #{n} diff against main at {pr.HeadSha}", CutDiff(diff)),
        };
        var i = 1;
        foreach (var c in pr.Comments)
        {
            inputs.Add(new($"{repo} PR #{n} comment {i.ToString(CultureInfo.InvariantCulture)} by {c.Author}", c.Body, Trusted(c.Author)));
            i++;
        }

        return inputs;
    }

    /// <summary>An item's author login as GitHub gives it; "ghost" when the account is gone or missing.</summary>
    internal static string Login(JsonElement item) =>
        item.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("login", out var login)
            ? login.GetString() is { Length: > 0 } l ? l : "ghost"
            : "ghost";

    private static async Task<string> RequireAsync(IGh gh, string repo, IReadOnlyList<string> args, string what, CancellationToken cancellationToken)
    {
        var result = await gh.RunAsync(repo, args, null, cancellationToken);
        return result.ExitCode == 0
            ? result.Stdout
            : throw new InvalidOperationException($"{what} failed: {SecretMasker.Mask(result.Stderr.Trim())}");
    }

    private static string Number(int n) => n.ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex("^factory/[0-9]+-[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex FactoryBranch();
}

/// <summary>
/// The reviewer's worktree (ADR-030): the issue's folder in the sandbox (<c>~/work/&lt;repo&gt;-&lt;N&gt;</c>),
/// rebuilt detached at the PR's head commit, so the model reads exactly what was pushed and nothing
/// a developer run left behind. The head is fetched by its branch and must be the commit GitHub
/// gave for the PR.
/// </summary>
public sealed class ReviewWorkspace(ISandbox sandbox)
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(5);

    public Task PrepareAsync(ProductRegistration product, Workspace w, PullRequestSnapshot pr, CancellationToken cancellationToken) =>
        SandboxGit.SerialAsync(() => PrepareAloneAsync(product, w, pr, cancellationToken), cancellationToken);

    private async Task PrepareAloneAsync(ProductRegistration product, Workspace w, PullRequestSnapshot pr, CancellationToken cancellationToken)
    {
        if (!PullRequests.IsFactoryBranch(pr.HeadBranch, w.Issue) || !PullRequests.IsSha(pr.HeadSha))
        {
            throw new InvalidOperationException("the PR's head isn't a factory branch at a full commit");
        }

        var box = product.Sandbox;
        var remote = $"refs/remotes/origin/{pr.HeadBranch}";
        await RequireAsync(box, ["git", "-C", w.RepoDir, "fetch", "-q", "--no-tags", "origin", "+refs/heads/main:refs/remotes/origin/main", $"+refs/heads/{pr.HeadBranch}:{remote}"],
            "git fetch in the sandbox", cancellationToken);
        var fetched = (await RequireAsync(box, ["git", "-C", w.RepoDir, "rev-parse", remote], "git rev-parse", cancellationToken)).Stdout.Trim();
        if (fetched != pr.HeadSha)
        {
            throw new InvalidOperationException($"the PR's branch is at {Short(fetched)} in the sandbox, not at the PR's head {Short(pr.HeadSha)}: it moved, so review again");
        }

        await sandbox.ExecAsync(box, ["git", "-C", w.RepoDir, "worktree", "remove", "--force", w.Worktree], IncusAgentRunner.AgentHome, GitTimeout, cancellationToken);
        await WorktreeCleaner.ClearAsync(sandbox, box, w.Worktree, "clearing the old worktree", GitTimeout, cancellationToken);
        await RequireAsync(box, ["git", "-C", w.RepoDir, "worktree", "prune"], "git worktree prune", cancellationToken);
        await RequireAsync(box, ["mkdir", "-p", "--", Path.GetDirectoryName(w.Worktree)!.Replace('\\', '/')], "making the work folder", cancellationToken);
        await RequireAsync(box, ["git", "-C", w.RepoDir, "worktree", "add", "-q", "--detach", w.Worktree, pr.HeadSha], "git worktree add", cancellationToken);
        var head = (await RequireAsync(box, ["git", "-C", w.Worktree, "rev-parse", "HEAD"], "git rev-parse", cancellationToken)).Stdout.Trim();
        if (head != pr.HeadSha)
        {
            throw new InvalidOperationException("the new worktree isn't at the PR's head");
        }
    }

    private async Task<AgentResult> RequireAsync(string box, IReadOnlyList<string> command, string what, CancellationToken cancellationToken)
    {
        var result = await sandbox.ExecAsync(box, command, IncusAgentRunner.AgentHome, GitTimeout, cancellationToken);
        return result.ExitCode == 0
            ? result
            : throw new InvalidOperationException($"{what} failed: {SecretMasker.Mask(result.Stderr.Trim())}");
    }

    private static string Short(string sha) => sha.Length > 12 ? sha[..12] : sha;
}

/// <summary>What a review run ended in: the move (none on an approval that has none), the comment, and whether it was posted.</summary>
public sealed record ReviewOutcome(IssueDecision Decision, string Comment, bool Posted);

/// <summary>
/// The end of a reviewer run with a valid output (ADR-030). The verdict moves the issue the way
/// transitions.yml says: <c>changes</c> back to in-dev, bounded by <c>review_rounds</c> (the round
/// that reaches it escalates with <c>flag:budget-exceeded</c>), <c>escalate</c> to needs-human. An
/// <c>approve</c> without a row in transitions.yml moves nothing: the issue stays in-review for a
/// human's merge, and the approval is recorded as an event with the PR's number. With <c>post</c>
/// the review goes on the PR, and on the issue with the move, only if neither changed during the run.
/// </summary>
public sealed class ReviewRun(IssueStage stage, IGh gh, EventLog events, string factoryLogin, TimeProvider? clock = null, string? authorProvider = null)
{
    public const string Approve = "approve";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public IssueDecision Decide(string repo, int issue, string from, string role, StageResult result)
    {
        var decision = stage.Decide(repo, issue, from, role, result);
        return decision is { On: Approve, To: null }
            ? decision with { Reason = $"the review approves; transitions.yml has no move for it from {from}, so the issue stays there for a human's merge" }
            : decision;
    }

    public async Task<ReviewOutcome> FinishAsync(StageRequest request, StageResult result, string from, PullRequestSnapshot pr, bool post, CancellationToken cancellationToken)
    {
        var output = result.Output ?? throw new InvalidOperationException("a review run without output has nothing to post");
        var repo = request.Product.MainRepo;
        var decision = Decide(repo, request.Issue, from, request.Role, result);
        if (decision.To is null && decision.On != Approve)
        {
            throw new InvalidOperationException($"transitions.yml has no move for this review: {decision.Reason}");
        }

        var comment = OutputMarkdown.Review(request.Role, output, result.TraceId, pr);
        if (!post)
        {
            return new(decision, comment, false);
        }

        // the run took minutes: a push to the PR or a human command may have come since it started,
        // and a review of an older commit or a stale move must not be posted
        var now = await PullRequests.ViewAsync(gh, repo, pr.Number, request.Issue, factoryLogin, cancellationToken);
        if (now.HeadSha != pr.HeadSha)
        {
            throw new InvalidOperationException($"the PR moved to {now.HeadSha[..12]} while the {request.Role} reviewed {pr.HeadSha[..12]}, so nothing was posted; review again");
        }

        var issue = await stage.ReadAsync(repo, request.Issue, cancellationToken);
        if (!issue.Open || issue.Statuses is not [var current] || current != from)
        {
            throw new InvalidOperationException($"the issue changed while the {request.Role} ran (it is no longer open with only status:{from}), so nothing was posted");
        }

        // a retried review edits its comment on the PR from this turn rather than posting another (ADR-040)
        var marker = PostedComment.Marker(request.Role, request.Issue, PostedComment.Turn(new Notify.EventReader(events.Path).All(), repo, request.Issue));
        await PostedComment.PostAsync(gh, repo, "pr", pr.Number, comment, marker, now.Comments, factoryLogin, cancellationToken);

        if (decision.To is not null)
        {
            // the developer's next round reads the issue, so the review goes there too
            await stage.ApplyAsync(repo, request.Issue, request.Role, from, decision, comment, cancellationToken);
        }

        // ADR-097: an MVP's review loop that ran out with no blocker counts as the reviewer's approval of this head
        if (decision.To is null || (stage.Mvp && decision.On == IssueStage.RoundsOutOutcome && decision.To == "ready-to-merge"))
        {
            events.Append(new StageEvent
            {
                Ts = _clock.GetUtcNow(),
                Repo = repo,
                Issue = request.Issue,
                Pr = pr.Number,
                Stage = request.Role,
                Actor = request.Role,
                Outcome = Approve,
                HeadSha = pr.HeadSha,   // the commit this review read: the merge gate merges only it (ADR-035)
                // ADR-085: reviewed by the author's own model, so it never merges by itself; a fallback of another family (ADR-100)
                // or on another model of the author's (ADR-137) counts
                FallbackFrom = result.FallbackFrom is not null && !result.OnAuthorModel && (authorProvider is null || result.FallbackTo is null || result.FallbackTo == authorProvider) ? result.FallbackFrom : null,
                TraceId = result.TraceId,
                Card = ReviewCard.Of(output),
            });
        }

        return new(decision, comment, true);
    }
}

/// <summary>One earlier review on the issue: its verdict line and the commit it read.</summary>
public sealed record ReviewRound(string Verdict, string Sha);

/// <summary>How the reviewer reads this round (ADR-135).</summary>
public enum ReviewMode
{
    /// <summary>No earlier review read another commit: the whole PR.</summary>
    Initial,

    /// <summary>An earlier review asked for changes on another commit: its findings first, then what changed since.</summary>
    ReReview,

    /// <summary>Changes were asked on two or more commits since the last approval: also the common cause, and whether the approach must change.</summary>
    Convergence,
}

/// <summary>
/// The reviewer's earlier rounds on an issue (ADR-135), read from the factory's own review comments: the
/// first line `## Review: …` and the line `Reviewed … at `sha`.` that <see cref="OutputMarkdown.Review"/>
/// writes. Only comments by the factory's login with the reviewer's footer count.
/// </summary>
public static partial class ReviewRounds
{
    public const string ChangesRequested = "changes requested";
    public const string Approved = "approved";

    public static IReadOnlyList<ReviewRound> Read(IEnumerable<IssueComment> comments, string factoryLogin)
    {
        ArgumentNullException.ThrowIfNull(comments);
        var rounds = new List<ReviewRound>();
        foreach (var c in comments.Where(c => c.Author == factoryLogin && DeveloperThread.By(c.Body, DeveloperThread.Reviewer)))
        {
            var verdict = VerdictLine().Match(c.Body);
            var sha = ReviewedAt().Match(c.Body);
            if (verdict.Success && sha.Success)
            {
                rounds.Add(new(verdict.Groups["verdict"].Value.Trim(), sha.Groups["sha"].Value));
            }
        }

        return rounds;
    }

    public static ReviewMode Mode(IReadOnlyList<ReviewRound> rounds, string headSha)
    {
        ArgumentNullException.ThrowIfNull(rounds);
        if (Previous(rounds, headSha) is null)
        {
            return ReviewMode.Initial;
        }

        var sinceApproval = rounds.Skip(rounds.ToList().FindLastIndex(r => r.Verdict == Approved) + 1);
        var asked = sinceApproval.Where(r => r.Verdict == ChangesRequested).Select(r => r.Sha).Distinct(StringComparer.Ordinal).Count();
        return asked >= 2 ? ReviewMode.Convergence : ReviewMode.ReReview;
    }

    /// <summary>The last review that asked for changes on a commit other than <paramref name="headSha"/>; null when none did.</summary>
    public static ReviewRound? Previous(IReadOnlyList<ReviewRound> rounds, string headSha)
    {
        ArgumentNullException.ThrowIfNull(rounds);
        return rounds.Count > 0 && rounds[^1] is { Verdict: ChangesRequested } last && last.Sha != headSha && PullRequests.IsSha(last.Sha) ? last : null;
    }

    /// <summary>
    /// The factory's note on this round, and the diff since the commit the last review read when there is one.
    /// The note is the factory's own text; the diff is code, which the injection gate always reads.
    /// </summary>
    public static IReadOnlyList<StageInput> Inputs(string repo, int pr, ReviewMode mode, ReviewRound? previous, string headSha, string? sinceDiff)
    {
        if (mode == ReviewMode.Initial || previous is null)
        {
            return [];
        }

        var n = pr.ToString(CultureInfo.InvariantCulture);
        var note = mode == ReviewMode.Convergence
            ? $"Mode: convergence. Changes were requested on two or more commits since the last approval; the last review read `{previous.Sha}`, this round reads `{headSha}`."
            : $"Mode: re-review. The last review asked for changes on `{previous.Sha}`; this round reads `{headSha}`.";
        if (sinceDiff is null)
        {
            note += " The diff since that commit couldn't be read (the branch may have been rewritten): compare the earlier findings with the code at this head.";
        }

        var inputs = new List<StageInput> { new($"{repo} PR #{n}: review round (from the factory)", note, true) };
        if (sinceDiff is not null)
        {
            inputs.Add(new($"{repo} PR #{n}: changes since the last review, {previous.Sha[..12]}..{headSha[..12]}", PullRequests.CutDiff(sinceDiff)));
        }

        return inputs;
    }

    /// <summary>The diff from the commit the last review read to the head, from GitHub; null when GitHub can't give it.</summary>
    public static async Task<string?> SinceAsync(IGh gh, string repo, string previousSha, string headSha, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gh);
        if (!PullRequests.IsSha(previousSha) || !PullRequests.IsSha(headSha))
        {
            return null;
        }

        var result = await gh.RunAsync(repo, ["api", "-H", "Accept: application/vnd.github.diff", $"repos/{repo}/compare/{previousSha}...{headSha}"], null, cancellationToken);
        return result.ExitCode == 0 ? result.Stdout : null;
    }

    [GeneratedRegex(@"^\s*## Review: (?<verdict>[^\r\n]+)", RegexOptions.CultureInvariant)]
    private static partial Regex VerdictLine();

    [GeneratedRegex(@"^Reviewed \S+ at `(?<sha>[0-9a-f]{40})`\.", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex ReviewedAt();
}
