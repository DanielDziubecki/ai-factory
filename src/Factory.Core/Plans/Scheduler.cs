using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Notify;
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
    /// <summary>
    /// planned → refining, while the spec loop (refining, critique) has room. A spec may be written one
    /// level ahead: once every ticket it depends on is being built, not only merged (ADR-091).
    /// </summary>
    public static readonly SchedulerLane Spec = new("planned", "refining", new HashSet<string>(StringComparer.Ordinal) { "refining", "critique" }, "wip_refining")
    {
        DependencyMet = new HashSet<string>(StringComparer.Ordinal) { "in-dev", "in-review", "ready-to-merge", "merged", "deployed" },
    };

    /// <summary>
    /// ready → in-dev, while the implementation loop (in-dev, in-review) has room (ADR-026); a ticket
    /// labelled area:ui without an approved design goes to design instead, which counts in the same
    /// limit (ADR-063).
    /// </summary>
    public static readonly SchedulerLane Development = new("ready", "in-dev", new HashSet<string>(StringComparer.Ordinal) { "design", "in-dev", "in-review" }, "wip_in_dev");

    /// <summary>The statuses a dependency may be in for a ticket to enter this lane: merged or deployed, unless the lane says otherwise.</summary>
    public IReadOnlySet<string> DependencyMet { get; init; } = Scheduler.Done;
}

/// <summary>
/// Moves tickets along one lane (transitions.yml, by system, on picked): planned tickets into the
/// spec loop, or ready ones into development (ADR-026), in the plan's order, while the lane's
/// budgets.yml WIP limit allows. A ticket waits until every ticket it depends on is merged or
/// deployed; into the spec loop, until each is at least being built (ADR-091). Which tickets exist
/// and what they depend on comes from the factory's plan records, never from issue text, which can
/// only make a ticket wait (ADR-079: while an issue it waits for is open and unmerged, no lane moves it); their
/// statuses are read from GitHub at that moment. After the plan's tickets come the issues the
/// factory opened itself (author is the factory's account, label source:agent, in no plan), such
/// as ADR-053's follow-ups, oldest first and with no dependencies
/// (ADR-056); and those Daniel accepted from a draft in the panel, which the factory opened with
/// source:human (ADR-064); and those triage or Daniel accepted, whoever opened them, as the event log
/// records it (ADR-154). Who authored an issue is GitHub's record, not issue text.
/// </summary>
public sealed class Scheduler(TransitionRules rules, PlanStore plans, IGh gh, EventLog events, int wipLimit, TimeProvider? clock = null, SchedulerLane? lane = null, string? factoryLogin = null)
{
    public const string On = "picked";
    public const string DesignOn = "picked_for_design";
    public const string DesignStatus = Notify.EventReader.DesignStatus;
    public const string UiLabel = "area:ui";
    public const string FactoryTicketKey = "factory";
    public const string AcceptedTicketKey = "accepted";
    public const string AgentLabel = "source:agent";

    /// <summary>The labels of an issue the factory opened outside a plan: its own follow-ups (ADR-056) and Daniel's accepted drafts (ADR-064).</summary>
    public static readonly IReadOnlySet<string> OwnSources = new HashSet<string>(StringComparer.Ordinal) { AgentLabel, IdeaPlan.HumanSource };
    public static readonly IReadOnlySet<string> Done = new HashSet<string>(StringComparer.Ordinal) { "merged", "deployed" };

    /// <summary>
    /// The issues triage accepted (proposed → planned) or a human's command put in planned (needs-human → planned), by the
    /// factory's own record of the move (ADR-154). A label someone set on GitHub is no such record, and neither is a repair's.
    /// </summary>
    public static IReadOnlySet<int> Accepted(IEnumerable<JsonObject> history, string repo)
    {
        ArgumentNullException.ThrowIfNull(history);
        return history
            .Where(e => e["repo"]?.ToString() == repo && e["to_status"]?.ToString() == "planned"
                && e["from_status"]?.ToString() is "proposed" or TransitionRules.NeedsHuman)
            .Select(e => e["issue"] is JsonValue n && n.TryGetValue<int>(out var number) ? number : 0)
            .Where(n => n > 0)
            .ToHashSet();
    }

    /// <summary>
    /// The open issues in a status only the scheduler leaves (planned, ready) that no lane will ever move: in no plan, not the
    /// factory's own and never accepted (ADR-154). The panel names them, so they don't wait in silence.
    /// </summary>
    public static IReadOnlySet<int> Unclaimed(string repo, IEnumerable<StatusIssue> issues, IEnumerable<PlanRecord> plans, IEnumerable<JsonObject> history, string factoryLogin)
    {
        ArgumentNullException.ThrowIfNull(issues);
        ArgumentNullException.ThrowIfNull(plans);
        var claimed = plans.SelectMany(p => p.Tickets.Values).Concat(Accepted(history, repo)).ToHashSet();
        return issues
            .Where(i => i.Statuses is [var status] && (status == SchedulerLane.Spec.From || status == SchedulerLane.Development.From)
                && !claimed.Contains(i.Number)
                && !IsOwn(i.Author, i.Labels.Any(OwnSources.Contains), factoryLogin))
            .Select(i => i.Number)
            .ToHashSet();
    }

    private static bool IsOwn(string? author, bool ownSource, string? login) =>
        ownSource && login is { Length: > 0 } && string.Equals(author, login, StringComparison.OrdinalIgnoreCase);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SchedulerLane _lane = lane ?? SchedulerLane.Spec;

    private string From => _lane.From;

    private string To => _lane.To;

    private sealed record IssueState(bool Open, IReadOnlyList<string> Statuses, string? Author = null, bool Own = false, bool Ui = false, bool Priority = false)
    {
        public IReadOnlyList<int> WaitsFor { get; init; } = [];

        public string? Status => Statuses.Count == 1 ? Statuses[0] : null;
    }

    public async Task<IReadOnlyList<ScheduleDecision>> RunAsync(string repo, bool apply, CancellationToken cancellationToken)
    {
        var allowed = rules.Check(From, To, TransitionRules.SystemActor, On);
        if (!allowed.Allowed)
        {
            throw new InvalidOperationException($"transitions.yml doesn't let the scheduler move {From} tickets: {allowed.Reason}");
        }

        // ADR-063: in the development lane, a ticket labelled area:ui waits for Daniel's approved design first
        var designs = _lane == SchedulerLane.Development && rules.Check(From, DesignStatus, TransitionRules.SystemActor, DesignOn).Allowed
            ? new Notify.EventReader(events.Path)
            : null;
        var issues = await IssuesAsync(repo, cancellationToken);
        var wip = issues.Values.Count(i => i.Open && i.Status is { } s && _lane.Wip.Contains(s));
        var decisions = new List<ScheduleDecision>();
        // ADR-123: tickets labelled priority:high go first, the rest keep the plans' order
        var tickets = plans.All(repo)
            .SelectMany(record => ApprovablePlan.Parse(record.Plan).Milestones.SelectMany(m => m.Tickets).Select(ticket => (record, ticket)))
            .OrderByDescending(x => x.record.Tickets.TryGetValue(x.ticket.Key, out var n) && issues.TryGetValue(n, out var s) && s.Priority)
            .ToList();
        foreach (var (record, ticket) in tickets)
        {
            if (!record.Tickets.TryGetValue(ticket.Key, out var number)
                || !issues.TryGetValue(number, out var state) || !state.Open || state.Status != From)
            {
                continue;   // not created, closed, or not waiting in the lane's From
            }

            var waits = ticket.DependsOn.Select(d => Waiting(record, d, issues, _lane.DependencyMet)).OfType<string>().ToList();
            if (waits.Count > 0)
            {
                decisions.Add(new(number, ticket.Key, false, "waits for " + string.Join(", ", waits)));
                continue;
            }

            // ADR-175: a ticket the tick would only hold (ADR-079) takes no WIP slot from the issue it waits for
            if (Held(number, state, issues) is { } blocker)
            {
                decisions.Add(new(number, ticket.Key, false, Tick.WaitReason(blocker)));
                continue;
            }

            if (wip >= wipLimit)
            {
                decisions.Add(new(number, ticket.Key, false, $"{string.Join(" and ", _lane.Wip.Order(StringComparer.Ordinal))} are full ({Num(wip)} of {Num(wipLimit)}, budgets.yml {_lane.LimitName})"));
                continue;
            }

            var (to, on) = Target(designs, repo, number, state);
            if (apply)
            {
                await MoveAsync(repo, number, to, on, cancellationToken);
            }

            wip++;
            decisions.Add(new(number, ticket.Key, true, $"status:{From} → status:{to}"));
        }

        // then what no plan lists: what the factory opened itself (ADR-056), Daniel's accepted drafts too (ADR-064), and
        // what triage or Daniel accepted, whoever opened it (ADR-154)
        var planned = plans.All(repo).SelectMany(r => r.Tickets.Values).ToHashSet();
        var accepted = Accepted(new Notify.EventReader(events.Path).All(), repo);
        foreach (var (number, state) in issues.OrderByDescending(i => i.Value.Priority).ThenBy(i => i.Key))
        {
            var own = IsOwn(state.Author, state.Own, factoryLogin);
            if (!state.Open || state.Status != From || planned.Contains(number) || (!own && !accepted.Contains(number)))
            {
                continue;
            }

            var key = own ? FactoryTicketKey : AcceptedTicketKey;
            // ADR-175: a ticket the tick would only hold (ADR-079) takes no WIP slot from the issue it waits for
            if (Held(number, state, issues) is { } blocker)
            {
                decisions.Add(new(number, key, false, Tick.WaitReason(blocker)));
                continue;
            }

            if (wip >= wipLimit)
            {
                decisions.Add(new(number, key, false, $"{string.Join(" and ", _lane.Wip.Order(StringComparer.Ordinal))} are full ({Num(wip)} of {Num(wipLimit)}, budgets.yml {_lane.LimitName})"));
                continue;
            }

            var (to, on) = Target(designs, repo, number, state);
            if (apply)
            {
                await MoveAsync(repo, number, to, on, cancellationToken);
            }

            wip++;
            decisions.Add(new(number, key, true, $"status:{From} → status:{to}"));
        }

        return decisions;
    }

    /// <summary>The first issue this one waits for by its title or body (ADR-079) that is open and not merged or deployed, or null.</summary>
    private static int? Held(int number, IssueState state, IReadOnlyDictionary<int, IssueState> issues) =>
        state.WaitsFor.Where(n => n != number && issues.TryGetValue(n, out var on) && on.Open && !on.Statuses.Any(Done.Contains))
            .Select(n => (int?)n)
            .FirstOrDefault();

    /// <summary>Why a dependency isn't met yet, or null when it is.</summary>
    private static string? Waiting(PlanRecord record, string dependency, IReadOnlyDictionary<int, IssueState> issues, IReadOnlySet<string> met)
    {
        if (!record.Tickets.TryGetValue(dependency, out var number))
        {
            return $"{dependency} (not created)";
        }

        return issues.TryGetValue(number, out var state) && state.Status is { } s && met.Contains(s)
            ? null
            : $"#{Num(number)} ({dependency})";
    }

    /// <summary>
    /// Where a picked ticket goes: the lane's target, or design for an area:ui ticket whose design
    /// Daniel hasn't approved since it last went into design (ADR-063).
    /// </summary>
    private (string To, string On) Target(Notify.EventReader? designs, string repo, int issue, IssueState state) =>
        designs is not null && state.Ui && designs.DesignOf(repo, issue) is null ? (DesignStatus, DesignOn) : (To, On);

    private async Task MoveAsync(string repo, int issue, string to, string on, CancellationToken cancellationToken)
    {
        var edit = await gh.RunAsync(repo,
            ["issue", "edit", Num(issue), "--repo", repo, "--remove-label", "status:" + From, "--add-label", "status:" + to], null, cancellationToken);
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
            Outcome = on,
            FromStatus = From,
            ToStatus = to,
        });
    }

    /// <summary>Every issue of the repo, open or closed, with its status labels, read from GitHub now.</summary>
    private async Task<Dictionary<int, IssueState>> IssuesAsync(string repo, CancellationToken cancellationToken)
    {
        var list = await gh.RunAsync(repo, ["issue", "list", "--repo", repo, "--state", "all", "--limit", "1000", "--json", "number,state,labels,author,title,body"], null, cancellationToken);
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
                    Labels(i).Where(n => n.StartsWith("status:", StringComparison.Ordinal))
                        .Select(n => n["status:".Length..])
                        .ToList(),
                    i.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("login", out var l)
                        ? l.GetString() : null,
                    Labels(i).Any(OwnSources.Contains),
                    Labels(i).Contains(UiLabel),
                    Labels(i).Contains(OpenIssue.PriorityLabel))
                {
                    WaitsFor = OpenIssue.Dependencies(Text(i, "title"), Text(i, "body")),
                });
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidOperationException("gh issue list returned no issue list", ex);
        }
    }

    private static string? Text(JsonElement issue, string name) =>
        issue.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static List<string> Labels(JsonElement issue) =>
        issue.GetProperty("labels").EnumerateArray().Select(l => l.GetProperty("name").GetString() ?? "").ToList();

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// The milestone a ticket belongs to, from the factory's plan record: its goal and the other
/// tickets, so a stage keeps to its own ticket and doesn't propose another one's work.
/// </summary>
/// <summary>
/// The issues a plan ticket depends on (its <c>depends_on</c> keys), from the factory's plan record, never
/// from issue text; a key whose ticket was never created names no issue (ADR-155).
/// </summary>
public static class PlanDependencies
{
    public static IReadOnlyList<int> For(PlanStore plans, string repo, int issue)
    {
        ArgumentNullException.ThrowIfNull(plans);
        if (plans.TicketOf(repo, issue) is not var (record, key))
        {
            return [];
        }

        var ticket = ApprovablePlan.Parse(record.Plan).Milestones.SelectMany(m => m.Tickets).FirstOrDefault(t => t.Key == key);
        return ticket is null
            ? []
            : Issues(record, ticket, issue);
    }

    /// <summary>Every created ticket of the repo's plans with its plan dependencies, read once (for the tick and the panel).</summary>
    public static IReadOnlyDictionary<int, IReadOnlyList<int>> All(PlanStore plans, string repo)
    {
        ArgumentNullException.ThrowIfNull(plans);
        var map = new Dictionary<int, IReadOnlyList<int>>();
        foreach (var record in plans.All(repo))
        {
            foreach (var ticket in ApprovablePlan.Parse(record.Plan).Milestones.SelectMany(m => m.Tickets))
            {
                if (record.Tickets.TryGetValue(ticket.Key, out var issue))
                {
                    map.TryAdd(issue, Issues(record, ticket, issue));
                }
            }
        }

        return map;
    }

    private static IReadOnlyList<int> Issues(PlanRecord record, PlanTicket ticket, int issue) =>
        [.. ticket.DependsOn.Select(d => record.Tickets.TryGetValue(d, out var n) ? n : 0).Where(n => n > 0 && n != issue).Distinct()];
}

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
            var waits = t.WaitsFor.Count == 0 ? "" : $" (waits for {string.Join(", ", t.WaitsFor.Select(w => "#" + w.ToString(CultureInfo.InvariantCulture)))})";
            sb.AppendLine(CultureInfo.InvariantCulture, $"- {number} {t.Key}{(t.Key == key ? " (this one)" : "")}: {t.Title}{deps}{waits}");
        }

        return new StageInput($"{repo} milestone {milestone.Key} from plan #{record.Issue.ToString(CultureInfo.InvariantCulture)} (the factory's record)", sb.ToString());
    }
}
