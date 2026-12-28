using System.Globalization;
using System.Text;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Risk;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Core.Attention;

/// <summary>What the gate did, or would do, about one issue.</summary>
public sealed record MergeGateStep(int Issue, int? Pr, GateKind Kind, string Reason, string? From = null, string? To = null, bool Failed = false)
{
    /// <summary>Whether it changed a status label (the board then has something to show).</summary>
    public bool Moves => To is not null;
}

/// <summary>
/// The merge gate on one product's open issues (ADR-035), after the review stage: an approved
/// issue in <c>in-review</c> moves to <c>ready-to-merge</c> when every check passed, and an issue
/// in <c>ready-to-merge</c> is merged by the factory only when every deterministic brake holds and
/// Jev finds nothing that needs Daniel (ADR-055). Otherwise it waits there for Daniel, with
/// <c>attention:needs-human</c>, a comment that says why and a push. An issue carrying that label
/// is Daniel's: the gate leaves it alone until he removes the label. Merging uses
/// <c>--match-head-commit</c>, so a push after the gate read the PR makes the merge fail instead
/// of merging unread code. Without <c>apply</c> it decides, asks Jev, and changes nothing.
/// </summary>
public sealed class MergeGateRun(IGh gh, IJev jev, AttentionConfig attention, RiskRules risk, TransitionRules rules, EventLog events,
    INotifier? notifier, string factoryLogin, int dailyCap, TextWriter log, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>A product in its MVP (ADR-109): a PR high by size alone may merge like a medium one.</summary>
    public bool SizeExempt { get; init; }

    /// <summary>Every open issue of the product, when the gate runs on only some of them: a PR may have to let another merge first (ADR-170).</summary>
    public IReadOnlyList<OpenIssue>? AllIssues { get; init; }

    public async Task<IReadOnlyList<MergeGateStep>> RunAsync(string repo, IReadOnlyList<OpenIssue> issues, bool apply, CancellationToken cancellationToken)
    {
        var steps = new List<MergeGateStep>();
        foreach (var issue in issues)
        {
            if (issue.Statuses is not [var status and (MergeGate.InReview or MergeGate.ReadyToMerge)])
            {
                continue;
            }

            if (issue.Labels.Contains(attention.Labels.NeedsHuman, StringComparer.Ordinal))
            {
                if (status == MergeGate.ReadyToMerge)
                {
                    steps.Add(new(issue.Number, null, GateKind.Skip, $"it carries {attention.Labels.NeedsHuman}: Daniel's to merge (remove the label to have the gate ask again)"));
                }

                continue;
            }

            var approval = MergeGate.ApprovalOf(new EventReader(events.Path).All(), repo, issue.Number);
            if (status == MergeGate.InReview && approval is null)
            {
                continue;   // the reviewer's turn, not the gate's
            }

            try
            {
                steps.AddRange(await DecideAsync(repo, issue.Number, status, approval, AllIssues ?? issues, apply, cancellationToken));
            }
            catch (InvalidOperationException ex)
            {
                // one issue's failure doesn't stop the others; the next tick tries it again
                steps.Add(new(issue.Number, null, GateKind.Wait, $"the gate couldn't decide: {ex.Message}", Failed: true));
            }
        }

        return steps;
    }

    private async Task<IReadOnlyList<MergeGateStep>> DecideAsync(string repo, int issue, string status, ReviewApproval? approval, IReadOnlyList<OpenIssue> open, bool apply, CancellationToken cancellationToken)
    {
        var snapshot = await Stages.PullRequests.FindAsync(gh, repo, issue, factoryLogin, cancellationToken);
        var pr = await FactsAsync(repo, snapshot, cancellationToken);
        var steps = new List<MergeGateStep>();
        var rebuilds = new EventReader(events.Path).OutcomesSinceHuman(repo, issue, MergeGate.EventStage, MergeGate.OnConflict);
        if (MergeGate.Rebuild(status, pr, approval, rebuilds) is { } rebuild)
        {
            if (apply)
            {
                await MoveAsync(repo, issue, pr, status, MergeGate.InDev, rebuild, null, null, cancellationToken);
            }

            steps.Add(new(issue, pr.Number, GateKind.Rebuild, rebuild.Reason, status, MergeGate.InDev));
            return steps;
        }

        GateDecision? advance = null;
        if (status == MergeGate.InReview)
        {
            var sendBacks = new EventReader(events.Path).OutcomesSinceHuman(repo, issue, MergeGate.EventStage, MergeGate.OnCiFailed);
            if (MergeGate.SendBack(pr, approval, sendBacks) is { } back)
            {
                // the failed runs with their logs; a failed status that is no check run has none, and goes on to Daniel below
                var failed = Stages.PullRequestChecks.Failed(await Stages.PullRequestChecks.ReadAsync(gh, repo, pr.HeadSha, cancellationToken));
                if (failed.Count > 0)
                {
                    if (apply)
                    {
                        await SendBackAsync(repo, issue, pr, snapshot, back, failed, cancellationToken);
                    }

                    steps.Add(new(issue, pr.Number, GateKind.SendBack, back.Reason, status, MergeGate.InDev));
                    return steps;
                }
            }

            var review = MergeGate.FromReview(pr, approval, attention.Jev);
            switch (review.Kind)
            {
                case GateKind.Skip:
                    return steps;
                case GateKind.Wait:
                    steps.Add(new(issue, pr.Number, GateKind.Wait, review.Reason));
                    return steps;
                case GateKind.Escalate:
                    if (apply)
                    {
                        await MoveAsync(repo, issue, pr, MergeGate.InReview, TransitionRules.NeedsHuman, review, null, null, cancellationToken);
                        await NotifyAsync(repo, issue, snapshot.Url, $"#{Num(issue)} needs new work before it can merge", review.Reason, cancellationToken);
                    }

                    steps.Add(new(issue, pr.Number, GateKind.Escalate, review.Reason, MergeGate.InReview, TransitionRules.NeedsHuman));
                    return steps;
            }

            advance = review;
        }

        // ADR-170: before the advance, so neither the factory nor Daniel is offered a merge that would undo the other's round
        if (pr.Mergeable != Mergeability.Conflict && await FirstAsync(repo, issue, pr, open, cancellationToken) is { } first)
        {
            steps.Add(new(issue, pr.Number, GateKind.Wait, first));
            return steps;
        }

        if (advance is not null)
        {
            if (apply)
            {
                await MoveAsync(repo, issue, pr, MergeGate.InReview, MergeGate.ReadyToMerge, advance, null, null, cancellationToken);
            }

            steps.Add(new(issue, pr.Number, GateKind.Advance, advance.Reason, MergeGate.InReview, MergeGate.ReadyToMerge));
        }

        var riskResult = MergeGate.Risk(pr, risk, SizeExempt);
        var now = _clock.GetUtcNow();
        var brakes = MergeGate.Brakes(repo, pr, approval, riskResult, attention, MergeGate.MergedToday(new EventReader(events.Path).All(), now), dailyCap);
        if (brakes.Kind == GateKind.Wait)
        {
            steps.Add(new(issue, pr.Number, GateKind.Wait, brakes.Reason));
            return steps;
        }

        JevMergeRecord? record = null;
        var decision = brakes;
        if (brakes.Kind == GateKind.AskJev)
        {
            var (verdict, reason) = await MergeGate.AskAsync(jev, attention, MergeGate.Parts(pr, riskResult, MergeGate.ShortSha(approval!.HeadSha), attention.Jev.MaxStateChars), cancellationToken);
            if (verdict is null)
            {
                steps.Add(new(issue, pr.Number, GateKind.Wait, $"Jev couldn't be asked: {reason}"));
                return steps;
            }

            record = verdict.Record;
            decision = verdict.Merge
                ? new(GateKind.Merge, verdict.Reason, MergeGate.OnAutoMerge)
                : new(GateKind.Hold, verdict.Reason, MergeGate.OnHold);
        }

        if (decision.Kind == GateKind.Merge)
        {
            if (!apply)
            {
                steps.Add(new(issue, pr.Number, GateKind.Merge, decision.Reason, MergeGate.ReadyToMerge, MergeGate.Merged));
                return steps;
            }

            var refused = await MergeAsync(repo, issue, pr, decision, riskResult, record!, cancellationToken);
            if (refused is null)
            {
                steps.Add(new(issue, pr.Number, GateKind.Merge, decision.Reason, MergeGate.ReadyToMerge, MergeGate.Merged));
                return steps;
            }

            // GitHub refused (a push since the gate read the PR, a rule, a lost permission): Daniel's, not every tick's
            decision = new(GateKind.Hold, $"{decision.Reason}; but GitHub refused the merge: {refused}", MergeGate.OnHold);
        }

        if (apply)
        {
            await HoldAsync(repo, issue, pr, snapshot.Url, decision, riskResult, record, cancellationToken);
        }

        steps.Add(new(issue, pr.Number, GateKind.Hold, decision.Reason));
        return steps;
    }

    /// <summary>
    /// Why the PR lets another merge first: one that lost a conflict with main earlier and changes a file this one changes too.
    /// An order and no brake, so a PR that can't be read holds nobody up.
    /// </summary>
    private async Task<string?> FirstAsync(string repo, int issue, PrFacts pr, IReadOnlyList<OpenIssue> open, CancellationToken cancellationToken)
    {
        foreach (var other in new EventReader(events.Path).ConflictedBefore(repo, issue, _clock.GetUtcNow() - MergeGate.ConflictFirst))
        {
            if (open.FirstOrDefault(i => i.Number == other)?.Statuses is not [MergeGate.InDev or MergeGate.InReview or MergeGate.ReadyToMerge])
            {
                continue;
            }

            try
            {
                var theirs = await Stages.PullRequests.FindAsync(gh, repo, other, factoryLogin, cancellationToken);
                var view = await RequireAsync(repo, ["pr", "view", Num(theirs.Number), "--repo", repo, "--json", PrFacts.ViewFields], null, "gh pr view", cancellationToken);
                var files = PrFacts.ParseView(view).Files;
                if (files.Count >= PrFacts.FilesListed || !pr.FilesComplete
                    || files.Select(f => f.Path).Intersect(pr.Files.Select(f => f.Path), StringComparer.Ordinal).Any())
                {
                    return $"PR #{Num(theirs.Number)} of #{Num(other)} already lost a conflict with main and changes the same files, so it merges first (ADR-170)";
                }
            }
            catch (InvalidOperationException ex)
            {
                log.WriteLine($"#{Num(issue)}: the gate doesn't wait for #{Num(other)}: {SecretMasker.Mask(ex.Message)}");
            }
        }

        return null;
    }

    private async Task<PrFacts> FactsAsync(string repo, PullRequestSnapshot snapshot, CancellationToken cancellationToken)
    {
        var view = await RequireAsync(repo, ["pr", "view", Num(snapshot.Number), "--repo", repo, "--json", PrFacts.ViewFields], null, "gh pr view", cancellationToken);
        var (files, checks, mergeable, state, labels) = PrFacts.ParseView(view);
        var diff = await Stages.PullRequests.DiffAsync(gh, repo, snapshot.Number, cancellationToken);
        return new PrFacts(snapshot.Number, snapshot.Title, snapshot.Body, snapshot.HeadSha, files, checks, mergeable, state, labels, diff);
    }

    /// <summary>Merges and records it; null when merged, otherwise GitHub's refusal and nothing changed.</summary>
    private async Task<string?> MergeAsync(string repo, int issue, PrFacts pr, GateDecision decision, RiskResult riskResult, JevMergeRecord record, CancellationToken cancellationToken)
    {
        Require(MergeGate.ReadyToMerge, MergeGate.Merged, MergeGate.OnAutoMerge);
        // only the commit the review approved and the gate read: a later push makes GitHub refuse
        var merged = await gh.RunAsync(repo, ["pr", "merge", Num(pr.Number), "--repo", repo, "--" + attention.AutoMerge.Method, "--match-head-commit", pr.HeadSha], null, cancellationToken);
        if (merged.ExitCode != 0)
        {
            return SecretMasker.Mask(merged.Stderr.Trim());
        }

        // recorded before the label moves: the merge happened, and the daily limit counts it even if the edit fails
        // (then the next tick's MergeWatch moves the label)
        Append(repo, issue, pr, MergeGate.OnAutoMerge, MergeGate.ReadyToMerge, MergeGate.Merged, decision.Reason, riskResult, record);
        await EditAsync(repo, issue, ["--remove-label", "status:" + MergeGate.ReadyToMerge, "--add-label", "status:" + MergeGate.Merged], cancellationToken);
        await CommentAsync(repo, issue, Comment("Merged by the factory", $"PR #{Num(pr.Number)} at {MergeGate.ShortSha(pr.HeadSha)} merged without Daniel (ADR-013): every check passed, the review approved it, risk:{riskResult.Tier.ToLabel()}.", decision.Reason, null), cancellationToken);
        return null;
    }

    private async Task HoldAsync(string repo, int issue, PrFacts pr, string url, GateDecision decision, RiskResult riskResult, JevMergeRecord? record, CancellationToken cancellationToken)
    {
        // the label first: if anything after it fails, the gate leaves the issue to Daniel rather than asking again every tick
        await EditAsync(repo, issue, ["--add-label", attention.Labels.NeedsHuman], cancellationToken);
        Append(repo, issue, pr, MergeGate.OnHold, null, null, decision.Reason, riskResult, record);
        await CommentAsync(repo, issue, Comment("Merge gate: waits for Daniel",
            $"PR #{Num(pr.Number)} at {MergeGate.ShortSha(pr.HeadSha)} doesn't merge without Daniel.", decision.Details is { } details ? $"{decision.Reason}\n\n{details}" : decision.Reason,
            $"Merge it when you agree. Remove `{attention.Labels.NeedsHuman}` to have the gate ask again."), cancellationToken);
        await NotifyAsync(repo, issue, url, $"#{Num(issue)} waits for your merge", decision.Reason, cancellationToken);
    }

    private async Task MoveAsync(string repo, int issue, PrFacts pr, string from, string to, GateDecision decision, RiskResult? riskResult, JevMergeRecord? record, CancellationToken cancellationToken)
    {
        Require(from, to, decision.On!);
        await EditAsync(repo, issue, ["--remove-label", "status:" + from, "--add-label", "status:" + to], cancellationToken);
        Append(repo, issue, pr, decision.On!, from, to, decision.Reason, riskResult, record);
        if (to == TransitionRules.NeedsHuman)
        {
            await CommentAsync(repo, issue, Comment("Merge gate: needs new work",
                $"PR #{Num(pr.Number)} at {MergeGate.ShortSha(pr.HeadSha)} can't merge.", decision.Reason,
                "`/answer` sends it back to development with your answer."), cancellationToken);
        }
        else if (to == MergeGate.InDev)
        {
            await CommentAsync(repo, issue, Comment("Merge gate: built again on main",
                $"PR #{Num(pr.Number)} at {MergeGate.ShortSha(pr.HeadSha)} conflicts with main.", decision.Reason,
                "Nothing for you to do: the developer's next round starts from main and replaces the PR's branch, then it is reviewed again."), cancellationToken);
        }
    }

    /// <summary>
    /// The logs go on the issue first, as the latest review: the developer works from it, so without it nothing moves.
    /// </summary>
    private async Task SendBackAsync(string repo, int issue, PrFacts pr, PullRequestSnapshot snapshot, GateDecision decision, IReadOnlyList<CiCheck> failed, CancellationToken cancellationToken)
    {
        Require(MergeGate.InReview, MergeGate.InDev, decision.On!);
        var tails = await Stages.PullRequestChecks.TailsAsync(gh, repo, failed, cancellationToken);
        var comment = Stages.PullRequestChecks.SendBack(snapshot, failed, tails, MergeGate.ReviewerRole, approved: true);
        await RequireAsync(repo, ["issue", "comment", Num(issue), "--repo", repo, "--body-file", "-"], comment, $"gh issue comment for #{Num(issue)}", cancellationToken);
        await EditAsync(repo, issue, ["--remove-label", "status:" + MergeGate.InReview, "--add-label", "status:" + MergeGate.InDev], cancellationToken);
        Append(repo, issue, pr, decision.On!, MergeGate.InReview, MergeGate.InDev, decision.Reason, null, null);
    }

    private void Require(string from, string to, string on)
    {
        var check = rules.Check(from, to, TransitionRules.SystemActor, on);
        if (!check.Allowed)
        {
            throw new InvalidOperationException(check.Reason);
        }
    }

    private void Append(string repo, int issue, PrFacts pr, string outcome, string? from, string? to, string reason, RiskResult? riskResult, JevMergeRecord? record) =>
        events.Append(new StageEvent
        {
            Ts = _clock.GetUtcNow(),
            Repo = repo,
            Issue = issue,
            Pr = pr.Number,
            Stage = MergeGate.EventStage,
            Actor = TransitionRules.SystemActor,
            Outcome = outcome,
            FromStatus = from,
            ToStatus = to,
            HeadSha = pr.HeadSha,
            RiskTier = riskResult?.Tier.ToLabel(),
            PrSize = outcome == MergeGate.OnHold ? PrSize.Of(pr.Files.Select(f => (f.Path, f.Added + f.Deleted))) : null,
            Reason = SecretMasker.Mask(reason),
            Jev = record,
        });

    private async Task EditAsync(string repo, int issue, IReadOnlyList<string> labels, CancellationToken cancellationToken) =>
        await RequireAsync(repo, ["issue", "edit", Num(issue), "--repo", repo, .. labels], null, $"gh issue edit for #{Num(issue)}", cancellationToken);

    private async Task CommentAsync(string repo, int issue, string body, CancellationToken cancellationToken)
    {
        // the move is made and recorded; a comment that fails is a line in the log, not a second move
        var result = await gh.RunAsync(repo, ["issue", "comment", Num(issue), "--repo", repo, "--body-file", "-"], body, cancellationToken);
        if (result.ExitCode != 0)
        {
            log.WriteLine($"#{Num(issue)}: the merge gate's comment wasn't posted: {SecretMasker.Mask(result.Stderr.Trim())}");
        }
    }

    private async Task NotifyAsync(string repo, int issue, string url, string title, string reason, CancellationToken cancellationToken)
    {
        if (notifier is null)
        {
            return;
        }

        try
        {
            await notifier.SendAsync(new Notification($"{title} ({repo})",
                HttpLangfuseReader.Cap(SecretMasker.Mask($"{repo}#{Num(issue)}: {reason}"), 900), Urgency.High,
                Uri.TryCreate(url, UriKind.Absolute, out var link) ? link : null, ["merge"]), cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            log.WriteLine($"warning: the notification wasn't sent ({ex.Message}); the decision is in the event log");
        }
    }

    /// <summary>
    /// The gate's comment. The reason can quote paths and check names from the PR, so it sits in a
    /// fence it cannot close, and no mention or markdown in it renders.
    /// </summary>
    public static string Comment(string heading, string lead, string reason, string? next)
    {
        var masked = SecretMasker.Mask(reason);
        var fence = Diagnosis.Fence(masked);
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"## {heading}").AppendLine();
        sb.AppendLine(lead).AppendLine();
        sb.AppendLine(fence).AppendLine(masked).AppendLine(fence);
        if (next is not null)
        {
            sb.AppendLine().AppendLine(next);
        }

        return sb.ToString();
    }

    private async Task<string> RequireAsync(string repo, IReadOnlyList<string> args, string? stdin, string what, CancellationToken cancellationToken)
    {
        var result = await gh.RunAsync(repo, args, stdin, cancellationToken);
        return result.ExitCode == 0
            ? result.Stdout
            : throw new InvalidOperationException($"{what} failed: {SecretMasker.Mask(result.Stderr.Trim())}");
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}
