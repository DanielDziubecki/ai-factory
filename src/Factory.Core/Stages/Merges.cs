using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Transitions;

namespace Factory.Core.Stages;

/// <summary>A merged PR as `gh pr list --state merged --json number,headRefName,isCrossRepository` shows it.</summary>
public sealed record MergedPr(int Number, string Branch, bool FromFork)
{
    public static IReadOnlyList<MergedPr> ParseList(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.EnumerateArray()
                .Select(p => new MergedPr(
                    p.GetProperty("number").GetInt32(),
                    p.GetProperty("headRefName").GetString() ?? "",
                    p.GetProperty("isCrossRepository").GetBoolean()))
                .ToList();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidOperationException("gh pr list returned no PR list", ex);
        }
    }
}

/// <summary>What the tick did, or would do, about one merged PR.</summary>
public sealed record MergeStep(int Pr, int Issue, string? From, string Reason)
{
    public bool Moves => From is not null;
}

/// <summary>
/// The tick's first step (ADR-032): a human merged a PR the developer stage opened, so its issue
/// moves to <c>merged</c> (from any status a factory PR can be in: <c>in-dev</c>, <c>in-review</c>,
/// <c>ready-to-merge</c> or <c>needs-human</c>, by <c>system</c> on <c>pr_merged</c>, as transitions.yml allows;
/// ADR-044, ADR-045). An issue a stage is running on waits for the next round and the scheduler counts it as a met dependency.
/// The issue comes from the branch name the executor gave the PR (<c>factory/N-slug</c>), never
/// from PR text; a PR from a fork is never the factory's. An issue in any other status is left
/// alone: a human moved it, or it is already merged.
/// </summary>
public sealed partial class MergeWatch(IGh gh, TransitionRules rules, EventLog events, TimeProvider? clock = null)
{
    public const string Merged = "merged";
    public const string On = "pr_merged";
    public const string NeedsHumanLabel = IssueStage.AttentionLabel;

    /// <summary>The newest merged PRs it looks at; older ones were seen by earlier ticks.</summary>
    public const int Recent = 50;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The issue a factory branch is for, or null when the branch isn't one.</summary>
    public static int? IssueOf(string branch)
    {
        var m = FactoryBranch().Match(branch);
        return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
    }

    public async Task<IReadOnlyList<MergeStep>> RunAsync(string repo, bool apply, IReadOnlySet<int> busy, CancellationToken cancellationToken)
    {
        var list = await gh.RunAsync(repo,
            ["pr", "list", "--repo", repo, "--state", "merged", "--limit", Num(Recent), "--json", "number,headRefName,isCrossRepository"], null, cancellationToken);
        if (list.ExitCode != 0)
        {
            throw new InvalidOperationException($"gh pr list failed: {SecretMasker.Mask(list.Stderr.Trim())}");
        }

        var steps = new List<MergeStep>();
        foreach (var pr in MergedPr.ParseList(list.Stdout))
        {
            if (pr.FromFork || IssueOf(pr.Branch) is not { } issue || busy.Contains(issue))
            {
                continue;   // not the factory's PR, or a stage runs on its issue: the next round sees it
            }

            var (statuses, attention) = await StatusesAsync(repo, issue, cancellationToken);
            if (statuses is not [var from] || !rules.Check(from, Merged, TransitionRules.SystemActor, On).Allowed)
            {
                continue;   // already merged, moved by a human, or not one status: not the tick's
            }

            if (apply)
            {
                await MoveAsync(repo, issue, pr.Number, from, attention, cancellationToken);
            }

            steps.Add(new(pr.Number, issue, from, $"PR #{Num(pr.Number)} was merged: status:{from} → status:{Merged}"));
        }

        return steps;
    }

    // the issue's statuses, and whether it still asks for Daniel's attention
    private async Task<(IReadOnlyList<string> Statuses, bool Attention)> StatusesAsync(string repo, int issue, CancellationToken cancellationToken)
    {
        var view = await gh.RunAsync(repo, ["issue", "view", Num(issue), "--repo", repo, "--json", "labels"], null, cancellationToken);
        if (view.ExitCode != 0)
        {
            return ([], false);   // no such issue (a branch named by hand): nothing to move
        }

        try
        {
            using var doc = JsonDocument.Parse(view.Stdout);
            var labels = doc.RootElement.GetProperty("labels").EnumerateArray().Select(l => l.GetProperty("name").GetString() ?? "").ToList();
            return (new OpenIssue(issue, labels).Statuses, labels.Contains(NeedsHumanLabel));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException($"gh issue view returned no labels for #{Num(issue)}", ex);
        }
    }

    private async Task MoveAsync(string repo, int issue, int pr, string from, bool attention, CancellationToken cancellationToken)
    {
        List<string> args = ["issue", "edit", Num(issue), "--repo", repo, "--remove-label", "status:" + from, "--add-label", "status:" + Merged];
        if (attention)
        {
            args.AddRange(["--remove-label", NeedsHumanLabel]);   // ADR-125: the merge answered what Daniel was asked
        }

        var edit = await gh.RunAsync(repo, args, null, cancellationToken);
        if (edit.ExitCode != 0)
        {
            throw new InvalidOperationException($"gh issue edit failed for #{Num(issue)}: {SecretMasker.Mask(edit.Stderr.Trim())}");
        }

        events.Append(new StageEvent
        {
            Ts = _clock.GetUtcNow(),
            Repo = repo,
            Issue = issue,
            Pr = pr,
            Stage = "merge",
            Actor = TransitionRules.SystemActor,
            Outcome = On,
            FromStatus = from,
            ToStatus = Merged,
        });
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^factory/([0-9]{1,9})-[a-z0-9-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex FactoryBranch();
}
