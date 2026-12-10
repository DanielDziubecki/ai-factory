using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Transitions;

namespace Factory.Core.Stages;

/// <summary>What the repair did, or would do, to one open issue's status labels.</summary>
public sealed record RepairStep(int Issue, string To, IReadOnlyList<string> Remove, bool Add, string Reason);

/// <summary>
/// Puts back the status the factory's own event log last recorded (ADR-037), when GitHub half-did a
/// label move: one `gh issue edit` removes the old status and adds the new one, and a failed call
/// can leave an open issue with no status label, which no stage or scheduler ever looks at again.
/// Only an issue with no status label, or with several of which one is the recorded status, is
/// repaired; an issue with exactly one status is left as it is, since a human may have moved it.
/// It reads labels and the event log, never issue text.
/// </summary>
public sealed class StatusRepair(IGh gh, TransitionRules rules, EventLog events, TimeProvider? clock = null)
{
    /// <summary>The stage name of a repair's event; the tick's plan doesn't count it as a stage's last word.</summary>
    public const string Stage = "status_repair";

    public const string Outcome = "status_restored";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The repairs the open issues need, from the last status each issue's events record.</summary>
    public IReadOnlyList<RepairStep> Plan(string repo, IReadOnlyList<OpenIssue> issues, IReadOnlyList<JsonObject> history)
    {
        ArgumentNullException.ThrowIfNull(issues);
        ArgumentNullException.ThrowIfNull(history);
        var known = rules.All.SelectMany(t => new[] { t.From, t.To }).ToHashSet(StringComparer.Ordinal);
        var recorded = new Dictionary<int, string>();
        foreach (var e in history.Where(e => e["repo"]?.ToString() == repo))
        {
            if (e["issue"] is JsonValue n && n.TryGetValue<int>(out var number)
                && e["to_status"] is JsonValue s && s.TryGetValue<string>(out var to) && known.Contains(to))
            {
                recorded[number] = to;
            }
        }

        var steps = new List<RepairStep>();
        foreach (var issue in issues)
        {
            if (!recorded.TryGetValue(issue.Number, out var to))
            {
                continue;   // the factory never moved it: not the factory's to repair
            }

            var statuses = issue.Statuses;
            if (statuses.Count == 0)
            {
                steps.Add(new(issue.Number, to, [], true, $"it has no status label; the event log's last move put it in status:{to}"));
            }
            else if (statuses.Count > 1 && statuses.Contains(to))
            {
                steps.Add(new(issue.Number, to, [.. statuses.Where(s => s != to)], false,
                    $"it has {Num(statuses.Count)} status labels; the event log's last move put it in status:{to}"));
            }
        }

        return steps;
    }

    public async Task<IReadOnlyList<RepairStep>> RunAsync(string repo, IReadOnlyList<OpenIssue> issues, bool apply, CancellationToken cancellationToken)
    {
        var steps = Plan(repo, issues, new EventReader(events.Path).All());
        if (!apply)
        {
            return steps;
        }

        foreach (var step in steps)
        {
            var edit = new List<string> { "issue", "edit", Num(step.Issue), "--repo", repo };
            if (step.Add)
            {
                edit.AddRange(["--add-label", "status:" + step.To]);
            }

            foreach (var extra in step.Remove)
            {
                edit.AddRange(["--remove-label", "status:" + extra]);
            }

            var result = await gh.RunAsync(repo, edit, null, cancellationToken);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException($"gh issue edit failed for #{Num(step.Issue)}: {SecretMasker.Mask(result.Stderr.Trim())}");
            }

            events.Append(new StageEvent
            {
                Ts = _clock.GetUtcNow(),
                Repo = repo,
                Issue = step.Issue,
                Stage = Stage,
                Actor = TransitionRules.SystemActor,
                Outcome = Outcome,
                ToStatus = step.To,
                Error = step.Reason,
            });
        }

        return steps;
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}
