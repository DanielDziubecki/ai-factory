using System.Globalization;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Transitions;

namespace Factory.Core.Stages;

/// <summary>
/// Closes, as not planned, an open issue whose only status is `rejected` (ADR-102). A rejection,
/// by Daniel's /reject or by triage, only moves the label; the issue stayed open and cluttered the
/// repo's list. The tick closes it on its next round, from whichever path it came. It reads labels,
/// never issue text; reopening the issue and moving its label brings it back.
/// </summary>
public sealed class RejectedClose(IGh gh, EventLog events, TimeProvider? clock = null)
{
    public const string Stage = "rejected_close";

    public const string Outcome = "closed_not_planned";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The open issues to close: exactly one status label, and that is `rejected`.</summary>
    public static IReadOnlyList<int> Plan(IReadOnlyList<OpenIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(issues);
        return [.. issues.Where(i => i.Statuses is [TransitionRules.Rejected]).Select(i => i.Number)];
    }

    /// <summary>Closes the planned issues when <paramref name="apply"/>; the ones closed, or that would be.</summary>
    public async Task<IReadOnlyList<int>> RunAsync(string repo, IReadOnlyList<OpenIssue> issues, bool apply, CancellationToken cancellationToken)
    {
        var plan = Plan(issues);
        if (!apply)
        {
            return plan;
        }

        var closed = new List<int>();
        foreach (var number in plan)
        {
            var n = number.ToString(CultureInfo.InvariantCulture);
            var result = await gh.RunAsync(repo, ["issue", "close", n, "--repo", repo, "--reason", "not planned"], null, cancellationToken);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException($"gh issue close {n} failed: {SecretMasker.Mask(result.Stderr.Trim())}");
            }

            events.Append(new StageEvent
            {
                Ts = _clock.GetUtcNow(),
                Repo = repo,
                Issue = number,
                Stage = Stage,
                Actor = "factory",
                Outcome = Outcome,
            });
            closed.Add(number);
        }

        return closed;
    }
}
