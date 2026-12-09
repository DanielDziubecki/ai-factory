using System.Globalization;
using System.Text;
using System.Text.Json;
using Factory.Core.GitHub;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Core.Plans;

/// <summary>What the scheduler did, or would do, with one planned ticket.</summary>
public sealed record ScheduleDecision(int Issue, string Key, bool Picked, string Reason);

/// <summary>
/// One lane the scheduler fills: tickets move from <c>From</c> to <c>To</c> (by system, on picked)
/// while fewer than the limit are in one of <c>Wip</c>. <c>LimitName</c> is the budgets.yml key.
/// </summary>
public sealed record SchedulerLane(string From, string To, IReadOnlySet<string> Wip, string LimitName)
{
    /// <summary>planned → refining, while the spec loop (refining, critique) has room.</summary>
    public static readonly SchedulerLane Spec = new("planned", "refining", new HashSet<string>(StringComparer.Ordinal) { "refining", "critique" }, "wip_refining");

    /// <summary>ready → in-dev, while the implementation loop (in-dev, in-review) has room (ADR-026).</summary>
    public static readonly SchedulerLane Development = new("ready", "in-dev", new HashSet<string>(StringComparer.Ordinal) { "in-dev", "in-review" }, "wip_in_dev");
}

/// <summary>
/// Moves tickets along one lane (transitions.yml, by system, on picked): planned tickets into the
/// spec loop, or ready ones into development (ADR-026), in the plan's order, while the lane's
/// budgets.yml WIP limit allows. A ticket waits until every ticket it depends on is merged or
/// deployed. Which tickets exist and what they depend on comes from the factory's plan records,
/// never from issue text; their statuses are read from GitHub at that moment.
/// </summary>
public sealed class Scheduler(TransitionRules rules, PlanStore plans, IGh gh, EventLog events, int wipLimit, TimeProvider? clock = null, SchedulerLane? lane = null)
{
    public const string On = "picked";
    public static readonly IReadOnlySet<string> Done = new HashSet<string>(StringComparer.Ordinal) { "merged", "deployed" };
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SchedulerLane _lane = lane ?? SchedulerLane.Spec;

    private string From => _lane.From;

    private string To => _lane.To;

    private sealed record IssueState(bool Open, IReadOnlyList<string> Statuses)
    {
        public string? Status => Statuses.Count == 1 ? Statuses[0] : null;
    }

    public async Task<IReadOnlyList<ScheduleDecision>> RunAsync(string repo, bool apply, CancellationToken cancellationToken)
    {
        var allowed = rules.Check(From, To, TransitionRules.SystemActor, On);
        if (!allowed.Allowed)
        {
            throw new InvalidOperationException($"transitions.yml doesn't let the scheduler move {From} tickets: {allowed.Reason}");
        }

        var issues = await IssuesAsync(repo, cancellationToken);
        var wip = issues.Values.Count(i => i.Open && i.Status is { } s && _lane.Wip.Contains(s));
        var decisions = new List<ScheduleDecision>();
        foreach (var record in plans.All(repo))
        {
            foreach (var ticket in ApprovablePlan.Parse(record.Plan).Milestones.SelectMany(m => m.Tickets))
            {
                if (!record.Tickets.TryGetValue(ticket.Key, out var number)
                    || !issues.TryGetValue(number, out var state) || !state.Open || state.Status != From)
                {
                    continue;   // not created, closed, or not waiting in the lane's From
                }

                var waits = ticket.DependsOn.Select(d => Waiting(record, d, issues)).OfType<string>().ToList();
                if (waits.Count > 0)
                {
                    decisions.Add(new(number, ticket.Key, false, "waits for " + string.Join(", ", waits)));
                    continue;
                }

                if (wip >= wipLimit)
                {
                    decisions.Add(new(number, ticket.Key, false, $"{string.Join(" and ", _lane.Wip.Order(StringComparer.Ordinal))} are full ({Num(wip)} of {Num(wipLimit)}, budgets.yml {_lane.LimitName})"));
                    continue;
                }

                if (apply)
                {
                    await MoveAsync(repo, number, cancellationToken);
                }

                wip++;
                decisions.Add(new(number, ticket.Key, true, $"status:{From} → status:{To}"));
            }
        }

        return decisions;
    }

    /// <summary>Why a dependency isn't met yet, or null when it is.</summary>
    private static string? Waiting(PlanRecord record, string dependency, IReadOnlyDictionary<int, IssueState> issues)
    {
        if (!record.Tickets.TryGetValue(dependency, out var number))
        {
            return $"{dependency} (not created)";
        }

        return issues.TryGetValue(number, out var state) && state.Status is { } s && Done.Contains(s)
            ? null
            : $"#{Num(number)} ({dependency})";
    }

    private async Task MoveAsync(string repo, int issue, CancellationToken cancellationToken)
    {
        var edit = await gh.RunAsync(repo,
            ["issue", "edit", Num(issue), "--repo", repo, "--remove-label", "status:" + From, "--add-label", "status:" + To], null, cancellationToken);
        if (edit.ExitCode != 0)
        {
            throw new InvalidOperationException($"gh issue edit failed for #{Num(issue)}: {SecretMasker.Mask(edit.Stderr.Trim())}");
        }

        events.Append(new StageEvent
        {
            Ts = _clock.GetUtcNow(),
            Repo = repo,
            Issue = issue,
            Stage = "schedule",
            Actor = TransitionRules.SystemActor,
            Outcome = On,
            FromStatus = From,
            ToStatus = To,
        });
    }

    /// <summary>Every issue of the repo, open or closed, with its status labels, read from GitHub now.</summary>
    private async Task<Dictionary<int, IssueState>> IssuesAsync(string repo, CancellationToken cancellationToken)
    {
        var list = await gh.RunAsync(repo, ["issue", "list", "--repo", repo, "--state", "all", "--limit", "1000", "--json", "number,state,labels"], null, cancellationToken);
        if (list.ExitCode != 0)
        {
            throw new InvalidOperationException($"gh issue list failed: {SecretMasker.Mask(list.Stderr.Trim())}");
        }

        try
        {
            using var doc = JsonDocument.Parse(list.Stdout);
            return doc.RootElement.EnumerateArray().ToDictionary(
                i => i.GetProperty("number").GetInt32(),
                i => new IssueState(
                    i.GetProperty("state").GetString() == "OPEN",
                    i.GetProperty("labels").EnumerateArray()
                        .Select(l => l.GetProperty("name").GetString() ?? "")
                        .Where(n => n.StartsWith("status:", StringComparison.Ordinal))
                        .Select(n => n["status:".Length..])
                        .ToList()));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidOperationException("gh issue list returned no issue list", ex);
        }
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// The milestone a ticket belongs to, from the factory's plan record: its goal and the other
/// tickets, so a stage keeps to its own ticket and doesn't propose another one's work.
/// </summary>
public static class MilestoneContext
{
    public static StageInput? For(PlanStore plans, string repo, int issue)
    {
        if (plans.TicketOf(repo, issue) is not var (record, key))
        {
            return null;
        }

        var plan = ApprovablePlan.Parse(record.Plan);
        var milestone = plan.Milestones.First(m => m.Tickets.Any(t => t.Key == key));
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"This issue is ticket {key} of milestone {milestone.GitHubTitle}.");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Milestone goal: {milestone.Goal}").AppendLine();
        // facts only: a stage reads this as untrusted data, so an instruction here is flagged as an injection (refiner.md says what to do with it)
        sb.AppendLine("The milestone's tickets, each its own issue:");
        foreach (var t in milestone.Tickets)
        {
            var number = record.Tickets.TryGetValue(t.Key, out var n) ? "#" + n.ToString(CultureInfo.InvariantCulture) : "(not created)";
            var deps = t.DependsOn.Count == 0 ? "" : $" (depends on {string.Join(", ", t.DependsOn)})";
            sb.AppendLine(CultureInfo.InvariantCulture, $"- {number} {t.Key}{(t.Key == key ? " (this one)" : "")}: {t.Title}{deps}");
        }

        return new StageInput($"{repo} milestone {milestone.Key} from plan #{record.Issue.ToString(CultureInfo.InvariantCulture)} (the factory's record)", sb.ToString());
    }
}
