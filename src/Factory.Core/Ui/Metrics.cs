using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Core.Ui;

/// <summary>A number with its sample size and a one-sentence definition (ADR-083).</summary>
public sealed record Metric(string Key, string Label, string Value, int Sample, string Definition, double? Share = null, double? P50 = null, double? P90 = null);

/// <summary>Why a stage ran again, how often, and what those runs cost (ADR-083).</summary>
public sealed record RerunCause(string Cause, int Runs, double CostUsd, double Hours);

/// <summary>Where one role's model runs went in a window (ADR-095): its time, tokens and cost, and its share of the window's.</summary>
public sealed record RoleSpend(string Role, int Runs, double Hours, long Tokens, double CostUsd, double TimeShare, double TokenShare);

/// <summary>
/// One author and its critic in a window (ADR-095): the issues the critic judged, how many verdicts each took
/// (median and p90), the share approved at the first verdict, and the share that ended with Daniel.
/// </summary>
public sealed record LoopStat(string Author, string Critic, int Issues, double? MedianRounds, double? P90Rounds, double? FirstPass, double? EndedWithYou);

/// <summary>
/// What a ticket closed in a window took (ADR-114): its stage runs' tokens (in, cache included, plus out),
/// the wall clock from its first event to its merge, and the agents' busy time in that span; each as a mean
/// and a median over <see cref="Tickets"/> tickets. Null with no ticket closed.
/// </summary>
public sealed record ClosedTicketCost(int Tickets, double? MeanTokens, double? MedianTokens, double? MeanHours, double? MedianHours,
    double? MeanBusyHours, double? MedianBusyHours)
{
    public static readonly ClosedTicketCost None = new(0, null, null, null, null, null, null);
}

/// <summary>One scope's numbers (a product, or the whole factory) over one window.</summary>
public sealed record MetricsWindow(DateTimeOffset From, DateTimeOffset To, IReadOnlyList<Metric> Numbers, IReadOnlyList<RerunCause> Reruns)
{
    /// <summary>The average closed ticket's tokens and time (ADR-114).</summary>
    public ClosedTicketCost Closed { get; init; } = ClosedTicketCost.None;

    /// <summary>Every role's runs in the window, the longest first (ADR-095).</summary>
    public IReadOnlyList<RoleSpend> Roles { get; init; } = [];

    /// <summary>The author–critic loops (ADR-095).</summary>
    public IReadOnlyList<LoopStat> Loops { get; init; } = [];
}

/// <summary>A scope's numbers for this window and the one before it, so a change shows as before and after.</summary>
public sealed record MetricsScope(string Product, string Repo, MetricsWindow Now, MetricsWindow Before)
{
    /// <summary>How much of the backlog is done and how much waits (ADR-111); null when its issues were not read.</summary>
    public BacklogProgress? Backlog { get; init; }
}

/// <summary>A follow-up issue (its title starts "Follow-up to #N"): N had work left after it merged.</summary>
public sealed record FollowUp(string Repo, int Issue, int Parent);

/// <summary>
/// How well the factory turns issues into merged code (ADR-083), from its own event log: first-pass
/// rates, why stages ran again, cost and time per merged ticket, how often Daniel was needed, work
/// left after a merge, and failed runs. Medians and p90, never means; every number carries its
/// sample size and its definition. Deterministic: the same events give the same numbers.
/// </summary>
public static class Metrics
{
    public const string AllProducts = "";

    private static readonly HashSet<string> Failures = new(StringComparer.Ordinal)
    {
        Tick.Crashed, Tick.FailedRun, IssueStage.NoOutputOutcome,
    };

    /// <summary>
    /// Each scope's numbers for the last <paramref name="days"/> days and the days before; with <paramref name="since"/>, for
    /// [since, now) and a window as long before it, to see whether a change to the factory helped (ADR-134).
    /// </summary>
    public static IReadOnlyList<MetricsScope> Build(IReadOnlyList<JsonObject> events, IReadOnlyList<(string Product, string Repo)> products,
        IReadOnlyList<FollowUp> followUps, DateTimeOffset now, int days, DateTimeOffset? since = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(products);
        ArgumentNullException.ThrowIfNull(followUps);
        if (days < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(days), "the window is at least one day");
        }

        if (since is { } s0 && s0 >= now)
        {
            throw new ArgumentOutOfRangeException(nameof(since), "the split is before now");
        }

        var span = since is { } s ? now - s : TimeSpan.FromDays(days);
        var repos = products.Select(p => p.Repo).ToHashSet(StringComparer.Ordinal);
        var scopes = new List<MetricsScope>();
        if (products.Count > 1)
        {
            scopes.Add(Scope(AllProducts, AllProducts, events, repos, followUps, now, span));
        }

        foreach (var (product, repo) in products)
        {
            scopes.Add(Scope(product, repo, events, new HashSet<string>(StringComparer.Ordinal) { repo }, followUps, now, span));
        }

        return scopes;
    }

    private static MetricsScope Scope(string product, string repo, IReadOnlyList<JsonObject> events, HashSet<string> repos,
        IReadOnlyList<FollowUp> followUps, DateTimeOffset now, TimeSpan span)
    {
        // every event of the scope's issues, in time order; a window only decides which ones count
        var mine = events.Where(e => e["repo"]?.ToString() is { } r && repos.Contains(r) && IssueOf(e) is > 0 && Spend.Ts(e) is not null)
            .OrderBy(e => Spend.Ts(e)).ToList();
        var follow = followUps.Where(f => repos.Contains(f.Repo)).ToList();
        return new MetricsScope(product, repo,
            Window(mine, follow, now - span, now),
            Window(mine, follow, now - span - span, now - span));
    }

    /// <summary>
    /// When the factory first ran on a commit whose sha starts with <paramref name="shaPrefix"/> (at least 7 hex digits):
    /// the time its events first name it as `factory_sha` (ADR-134). Null when no event does.
    /// </summary>
    public static DateTimeOffset? FirstRunOn(IEnumerable<JsonObject> events, string shaPrefix)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(shaPrefix);
        var prefix = shaPrefix.Trim().ToLowerInvariant();
        if (prefix.Length is < 7 or > 40 || !prefix.All(char.IsAsciiHexDigitLower))
        {
            throw new ArgumentException("a commit is 7 to 40 hex digits", nameof(shaPrefix));
        }

        return events.Where(e => e["factory_sha"]?.ToString() is { } sha && sha.StartsWith(prefix, StringComparison.Ordinal))
            .Select(Spend.Ts).Where(t => t is not null).Min();
    }

    /// <summary>
    /// The scopes with their backlog progress (ADR-111) from each repo's issues: a product's from its
    /// repo, the whole factory's from every repo (without milestones, which are per repo). A scope
    /// whose repo was not read keeps none.
    /// </summary>
    public static IReadOnlyList<MetricsScope> WithBacklog(IReadOnlyList<MetricsScope> scopes, IReadOnlyDictionary<string, IReadOnlyList<BacklogIssue>> issuesByRepo)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(issuesByRepo);
        return [.. scopes.Select(s => s.Product.Length == 0
            ? issuesByRepo.Count == 0 ? s : s with { Backlog = Ui.Backlog.Progress(issuesByRepo.Values.SelectMany(i => i)) with { Milestones = [] } }
            : issuesByRepo.TryGetValue(s.Repo, out var issues) ? s with { Backlog = Ui.Backlog.Progress(issues) } : s)];
    }

    /// <summary>The numbers for events in [from, to).</summary>
    public static MetricsWindow Window(IReadOnlyList<JsonObject> events, IReadOnlyList<FollowUp> followUps, DateTimeOffset from, DateTimeOffset to)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(followUps);
        bool In(JsonObject e) => Spend.Ts(e) is { } t && t >= from && t < to;
        var byIssue = events.GroupBy(Key).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var numbers = new List<Metric>();

        // 1. first pass: the first decision a critic or the reviewer gave on an issue, if it came in the window
        foreach (var (stage, label, what) in new[]
        {
            ("spec_critic", "Specs approved first time", "specs"),
            ("reviewer", "PRs approved first time", "PRs"),
        })
        {
            var firsts = byIssue.Values
                .Select(list => list.FirstOrDefault(e => Decision(e, stage)))
                .Where(e => e is not null && In(e))
                .ToList();
            var passed = firsts.Count(e => e!["outcome"]?.ToString() == Tick.Approved);
            numbers.Add(new(stage + "_first_pass", label, Percent(passed, firsts.Count), firsts.Count,
                $"Of the {what} whose first {stage} verdict came in this window, the share it approved with no round of changes.", Share(passed, firsts.Count)));
        }

        // 2. why stages ran again
        var reruns = Reruns(byIssue, In);
        var runs = events.Where(e => In(e) && IsRun(e)).ToList();
        var counted = runs.Where(e => !Tick.IsThrottled(e)).ToList();   // a usage or rate limit is a pause, not a run (ADR-133)
        var again = reruns.Sum(r => r.Runs);
        var againCost = reruns.Sum(r => r.CostUsd);
        var allCost = counted.Sum(Cost);
        numbers.Add(new("reruns", "Runs that were redone", $"{Percent(again, counted.Count)} of runs, {Percent(againCost, allCost)} of cost",
            counted.Count, "Runs of a stage on an issue after its first run of that stage, and their share of the window's cost; runs a usage or rate limit stopped are not counted. The causes are below.", Share(againCost, allCost)));

        // 3. cost and time per ticket that merged in the window
        var merged = Merged(byIssue, In);
        var costs = merged.Select(m => m.Events.Where(e => Spend.Ts(e) <= m.MergedAt).Sum(Cost)).ToList();
        var leads = merged.Select(m => (m.MergedAt - Spend.Ts(m.Events[0])!.Value).TotalHours).ToList();
        var work = merged.Select(m => m.Events.Where(e => Spend.Ts(e) <= m.MergedAt).Sum(e => Ms(e)) / 3_600_000d).ToList();
        numbers.Add(new("ticket_cost", "Cost per merged ticket", $"median {Usd(Median(costs))}, p90 {Usd(P90(costs))}", merged.Count,
            "Estimated model cost of every run on the issue up to its merge, for the issues merged in this window.", null, Median(costs), P90(costs)));
        numbers.Add(new("ticket_time", "Time to merge", $"median {Hours(Median(leads))}, p90 {Hours(P90(leads))}; agents worked median {Hours(Median(work))}",
            merged.Count, "From the issue's first event to its merge, and the part of it agents spent running, for the issues merged in this window.", null, Median(leads), P90(leads)));

        // 4. Daniel: escalations of the window's active issues, and how long they waited for him
        var active = byIssue.Where(kv => kv.Value.Any(e => In(e) && IsRun(e))).Select(kv => kv.Value).ToList();
        // a required plan or design sign-off is counted apart from every other move to needs-human (ADR-128)
        bool Question(JsonObject e) => In(e) && IsNeedsHuman(e) && !IsRequiredApproval(e);
        bool Approval(JsonObject e) => In(e) && IsRequiredApproval(e);
        var asked = active.Count(list => list.Any(Question));
        var asks = active.Sum(list => list.Count(Question));
        var signed = active.Count(list => list.Any(Approval));
        var requests = active.Sum(list => list.Count(Approval));
        var waits = byIssue.Values.SelectMany(list => Waits(list, from, to)).ToList();
        numbers.Add(new("needs_you", "Tickets that needed you", $"{Percent(asked, active.Count)} ({Num(asks)} questions)", active.Count,
            "Of the issues a stage ran on in this window, the share that went to needs-human at least once for anything but a required approval request (a plan or design sign-off, counted below).",
            Share(asked, active.Count)));
        numbers.Add(new("required_approvals", "Required approvals", $"{Percent(signed, active.Count)} ({Num(requests)} requests)", active.Count,
            "Of the same issues, the share that stopped for a sign-off you give anyway: the plan critic approving a plan, or the UX designer finishing a design. Counted apart, never judged.",
            Share(signed, active.Count)));
        numbers.Add(new("waited_for_you", "Waiting for you", $"median {Hours(Median(waits))}, p90 {Hours(P90(waits))}, total {Hours(waits.Sum())}", waits.Count,
            "Each stay in needs-human or ready-to-merge that ended in this window, from the move there to the move out; sign-off waits count too.", null, Median(waits), P90(waits)));

        // 5. work left after a merge
        var parents = followUps.Select(f => (f.Repo, f.Parent)).ToHashSet();
        var withFollowUp = merged.Count(m => parents.Contains(Split(m.Key)));
        numbers.Add(new("follow_ups", "Merged with work left", Percent(withFollowUp, merged.Count), merged.Count,
            "Of the issues merged in this window, the share with a follow-up issue (\"Follow-up to #N\") opened for leftovers.", Share(withFollowUp, merged.Count)));

        // 6. failed runs
        var failed = runs.Count(e => Failures.Contains(e["outcome"]?.ToString() ?? ""));
        numbers.Add(new("failed_runs", "Failed runs", Percent(failed, runs.Count), runs.Count,
            "Of the window's stage runs, the share that crashed, failed or gave no valid output.", Share(failed, runs.Count)));

        // 7. answers the schema rejected (ADR-132): each one reran the whole stage, even when the run then ended well
        var rejected = runs.Count(e => e["rejected"]?.ToString() is { Length: > 0 });
        numbers.Add(new("rejected_answers", "Answers the schema rejected", Percent(rejected, runs.Count), runs.Count,
            "Of the window's stage runs, the share whose first answer the schema rejected, so the stage ran again (ADR-132; recorded from 2026-12-21).", Share(rejected, runs.Count)));

        return new MetricsWindow(from, to, numbers, reruns) { Roles = Roles(events, In), Loops = Loops(byIssue, In, to), Closed = Closed(merged) };
    }

    /// <summary>The issues merged in the window: each issue's events in time order, and its first move to merged in the window.</summary>
    private static List<(string Key, List<JsonObject> Events, DateTimeOffset MergedAt)> Merged(Dictionary<string, List<JsonObject>> byIssue, Func<JsonObject, bool> inWindow) =>
        [.. byIssue.Where(kv => kv.Value.Any(e => inWindow(e) && e["to_status"]?.ToString() == "merged"))
            .Select(kv => (kv.Key, kv.Value, Spend.Ts(kv.Value.First(e => inWindow(e) && e["to_status"]?.ToString() == "merged"))!.Value))];

    /// <summary>
    /// What a ticket closed in [from, to) took (ADR-114), from the events alone: a closed ticket is an issue
    /// with a move to merged in the window. Its tokens are tokens_in (which holds the cache reads and writes)
    /// plus tokens_out of every stage run on it, chats left out, up to its first such move; its time is the
    /// wall clock from its first event to that move; its busy time the stage runs' durations in that span.
    /// Each repo's issue is its own ticket.
    /// </summary>
    public static ClosedTicketCost ClosedTickets(IReadOnlyList<JsonObject> events, DateTimeOffset from, DateTimeOffset to)
    {
        ArgumentNullException.ThrowIfNull(events);
        bool In(JsonObject e) => Spend.Ts(e) is { } t && t >= from && t < to;
        var byIssue = events.Where(e => IssueOf(e) is > 0 && Spend.Ts(e) is not null).OrderBy(e => Spend.Ts(e))
            .GroupBy(Key).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        return Closed(Merged(byIssue, In));
    }

    private static ClosedTicketCost Closed(List<(string Key, List<JsonObject> Events, DateTimeOffset MergedAt)> merged)
    {
        if (merged.Count == 0)
        {
            return ClosedTicketCost.None;
        }

        var tokens = new List<double>();
        var hours = new List<double>();
        var busy = new List<double>();
        foreach (var (_, list, at) in merged)
        {
            var runs = list.Where(e => Spend.Ts(e) <= at && IsRun(e)).ToList();
            tokens.Add(runs.Sum(Tokens));
            hours.Add((at - Spend.Ts(list[0])!.Value).TotalHours);
            busy.Add(runs.Sum(RunMs) / 3_600_000d);
        }

        return new ClosedTicketCost(merged.Count, Math.Round(tokens.Average()), Median(tokens),
            Math.Round(hours.Average(), 2), Rounded(Median(hours)), Math.Round(busy.Average(), 2), Rounded(Median(busy)));
    }

    private static double? Rounded(double? v) => v is { } x ? Math.Round(x, 2) : null;

    /// <summary>A stage run's duration: a crash records one without a model, so <see cref="Ms"/> would miss it.</summary>
    private static double RunMs(JsonObject e) => e["duration_ms"] is JsonValue v && v.TryGetValue<long>(out var ms) ? ms : 0;

    /// <summary>
    /// Runs of a stage on an issue after its first run of that stage, each named by the last thing that
    /// happened on the issue before it: a critic's or the reviewer's changes, Daniel's answer, a failure.
    /// </summary>
    public static IReadOnlyList<RerunCause> Reruns(IReadOnlyDictionary<string, List<JsonObject>> byIssue, Func<JsonObject, bool> inWindow)
    {
        ArgumentNullException.ThrowIfNull(byIssue);
        ArgumentNullException.ThrowIfNull(inWindow);
        var causes = new Dictionary<string, (int Runs, double Cost, double Hours)>(StringComparer.Ordinal);
        foreach (var (e, cause) in Redone(byIssue.Values).Where(x => inWindow(x.Run)))
        {
            var c = causes.GetValueOrDefault(cause);
            causes[cause] = (c.Runs + 1, c.Cost + Cost(e), c.Hours + (Ms(e) / 3_600_000d));
        }

        return [.. causes.Select(kv => new RerunCause(kv.Key, kv.Value.Runs, Math.Round(kv.Value.Cost, 4), Math.Round(kv.Value.Hours, 2)))
            .OrderByDescending(c => c.CostUsd).ThenByDescending(c => c.Runs).ThenBy(c => c.Cause, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Every redone run, each issue's events in time order, with what came right before it. A run a usage
    /// or rate limit stopped (<see cref="Tick.IsThrottled"/>) is skipped (ADR-133): it is no run of its
    /// stage, no redone run and no cause.
    /// </summary>
    private static IEnumerable<(JsonObject Run, string Cause)> Redone(IEnumerable<List<JsonObject>> issues)
    {
        foreach (var list in issues)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? last = null;
            foreach (var e in list)
            {
                if (IsRun(e))
                {
                    if (Tick.IsThrottled(e))
                    {
                        continue;
                    }

                    if (!seen.Add(e["stage"]?.ToString() ?? ""))
                    {
                        yield return (e, last ?? "other");
                    }

                    if (Failures.Contains(e["outcome"]?.ToString() ?? ""))
                    {
                        last = "a failed run";
                    }

                    continue;
                }

                last = CauseOf(e) ?? last;
            }
        }
    }

    /// <summary>
    /// The redone runs the judge holds to a limit (ADR-167), with the runs behind them: the share of the window's cost
    /// spent on runs that came again for the factory's own reasons. One a human's command asked for (a new design
    /// after /answer) is work, not friction. The sample is issues, not runs: two tickets show nothing recurring.
    /// </summary>
    public static (Metric Number, IReadOnlyList<JsonObject> Against) RedoneByTheFactory(IReadOnlyList<JsonObject> events, DateTimeOffset from, DateTimeOffset to)
    {
        ArgumentNullException.ThrowIfNull(events);
        bool In(JsonObject e) => Spend.Ts(e) is { } t && t >= from && t < to;
        var runs = events.Where(e => In(e) && IsRun(e) && !Tick.IsThrottled(e)).ToList();
        var own = Redone(events.GroupBy(Key).Select(g => g.ToList()))
            .Where(x => In(x.Run) && x.Cause is not (YourAnswer or YourRebuild)).Select(x => x.Run).ToList();
        var cost = own.Sum(Cost);
        var all = runs.Sum(Cost);
        return (new("reruns", "Cost of runs the factory redid", $"{Percent(own.Count, runs.Count)} of runs, {Percent(cost, all)} of cost", runs.Select(Key).Distinct(StringComparer.Ordinal).Count(),
            "Runs of a stage on an issue after its first run of that stage, and their share of the window's cost; runs after a human's command, and those a usage or rate limit stopped, are not counted.", Share(cost, all)), own);
    }

    /// <summary>
    /// The window's events that count against a number (ADR-084), for the judge to cite: the first
    /// verdicts that weren't approve, the runs the factory redid (ADR-167), the moves to needs-human other than required
    /// approval requests (ADR-128), the failed runs.
    /// Events in time order, per issue; a key with no such events gives none.
    /// </summary>
    public static IReadOnlyList<JsonObject> Against(IReadOnlyList<JsonObject> events, string key, DateTimeOffset from, DateTimeOffset to)
    {
        ArgumentNullException.ThrowIfNull(events);
        bool In(JsonObject e) => Spend.Ts(e) is { } t && t >= from && t < to;
        var byIssue = events.GroupBy(Key).Select(g => g.ToList()).ToList();
        return key switch
        {
            "spec_critic_first_pass" or "reviewer_first_pass" => [.. byIssue
                .Select(list => list.FirstOrDefault(e => Decision(e, key[..key.IndexOf("_first_pass", StringComparison.Ordinal)])))
                .OfType<JsonObject>()
                .Where(e => In(e) && e["outcome"]?.ToString() != Tick.Approved)],
            "reruns" => RedoneByTheFactory(events, from, to).Against,
            "needs_you" => [.. events.Where(e => In(e) && IsNeedsHuman(e) && !IsRequiredApproval(e))],
            "failed_runs" => [.. events.Where(e => In(e) && IsRun(e) && Failures.Contains(e["outcome"]?.ToString() ?? ""))],
            _ => [],
        };
    }

    /// <summary>The author–critic pairs whose rounds the metrics count (ADR-095).</summary>
    public static readonly IReadOnlyList<(string Author, string Critic)> Pairs =
    [
        ("refiner", "spec_critic"),
        ("developer", "reviewer"),
        ("idea_planner", "plan_critic"),
    ];

    /// <summary>
    /// Every model run in the window by role, chats among them (they spend tokens too), the longest first:
    /// runs, hours, tokens in and out, cost, and the role's share of the window's time and tokens (ADR-095).
    /// </summary>
    public static IReadOnlyList<RoleSpend> Roles(IReadOnlyList<JsonObject> events, Func<JsonObject, bool> inWindow)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(inWindow);
        var runs = events.Where(e => inWindow(e) && e["model"] is JsonValue && e["stage"]?.ToString() is { Length: > 0 }).ToList();
        var hours = runs.Sum(e => Ms(e)) / 3_600_000d;
        var tokens = runs.Sum(Tokens);
        return [.. runs.GroupBy(e => e["stage"]!.ToString())
            .Select(g =>
            {
                var h = g.Sum(e => Ms(e)) / 3_600_000d;
                var t = g.Sum(Tokens);
                return new RoleSpend(g.Key, g.Count(), Math.Round(h, 2), t, Math.Round(g.Sum(Cost), 4),
                    hours <= 0 ? 0 : Math.Round(h / hours, 4), tokens <= 0 ? 0 : Math.Round((double)t / tokens, 4));
            })
            .OrderByDescending(r => r.Hours).ThenByDescending(r => r.Tokens).ThenBy(r => r.Role, StringComparer.Ordinal)];
    }

    /// <summary>
    /// For each author–critic pair (<see cref="Pairs"/>), the issues the critic judged in the window: the
    /// critic's verdicts on each up to the window's end (its rounds), whether the first one approved, and
    /// whether one sent it to Daniel (escalate, or rounds out). Pairs with no such issue are left out.
    /// </summary>
    public static IReadOnlyList<LoopStat> Loops(IReadOnlyDictionary<string, List<JsonObject>> byIssue, Func<JsonObject, bool> inWindow, DateTimeOffset to)
    {
        ArgumentNullException.ThrowIfNull(byIssue);
        ArgumentNullException.ThrowIfNull(inWindow);
        var loops = new List<LoopStat>();
        foreach (var (author, critic) in Pairs)
        {
            var judged = byIssue.Values
                .Select(list => list.Where(e => Decision(e, critic) && Spend.Ts(e) < to).ToList())
                .Where(verdicts => verdicts.Any(inWindow))
                .ToList();
            if (judged.Count == 0)
            {
                continue;
            }

            var rounds = judged.Select(v => (double)v.Count).ToList();
            var first = judged.Count(v => v[0]["outcome"]?.ToString() == Tick.Approved);
            var you = judged.Count(v => v.Any(e => e["outcome"]?.ToString() is "escalate" or IssueStage.RoundsOutOutcome));
            loops.Add(new LoopStat(author, critic, judged.Count, Median(rounds), P90(rounds), Share(first, judged.Count), Share(you, judged.Count)));
        }

        return loops;
    }

    private static long Tokens(JsonObject e) => Long(e["tokens_in"]) + Long(e["tokens_out"]);

    private static long Long(JsonNode? n) => n is JsonValue v ? v.TryGetValue<long>(out var x) ? x : v.TryGetValue<int>(out var i) ? i : 0 : 0;

    private const string YourAnswer = "your answer";
    private const string YourRebuild = "your /rebuild";

    private static string? CauseOf(JsonObject e)
    {
        var stage = e["stage"]?.ToString();
        var outcome = e["outcome"]?.ToString();
        return (stage, outcome) switch
        {
            ("reviewer", "changes") => "review asked for changes",
            ("spec_critic", "changes") => "spec critic asked for changes",
            ("plan_critic", "changes") => "plan critic asked for changes",
            ("command", "rebuild") => YourRebuild,   // ADR-158: no answer to a question
            ("command", _) when e["actor"]?.ToString() == TransitionRules.SystemActor => "an answer the factory took",   // ADR-112
            ("command", _) => YourAnswer,
            (Attention.MergeGate.EventStage, Attention.MergeGate.OnConflict) => "a conflict with main",
            (Attention.MergeGate.EventStage, Attention.MergeGate.OnCiFailed) => "failed checks",
            (_, DevelopmentRun.ChecksFailed or IssueStage.ChecksRetryOutcome) => "failed checks",
            _ when Failures.Contains(outcome ?? "") || outcome == "no_output_retry" => "a failed run",
            _ => null,
        };
    }

    /// <summary>A stage run: a model ran (chats and the inbox are conversations, not stage runs), or a stage crashed.</summary>
    private static bool IsRun(JsonObject e)
    {
        var stage = e["stage"]?.ToString();
        if (stage is null || Chat.IssueChat.IsChat(stage))
        {
            return false;
        }

        return e["model"] is JsonValue || e["outcome"]?.ToString() == Tick.Crashed;
    }

    private static bool IsNeedsHuman(JsonObject e) => e["to_status"]?.ToString() == TransitionRules.NeedsHuman;

    /// <summary>
    /// The plan or design waiting for Daniel's routine sign-off (ADR-128): exactly the transitions.yml moves
    /// plan-review → needs-human by plan_critic on approve, and design → needs-human by ux_designer on done.
    /// A move missing any of those fields is no approval request.
    /// </summary>
    public static bool IsRequiredApproval(JsonObject e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return IsNeedsHuman(e) && IsRequiredApproval(e["from_status"]?.ToString(), e["stage"]?.ToString(), e["outcome"]?.ToString(), e["actor"]?.ToString());
    }

    /// <summary>
    /// ADR-128's rule on a move to needs-human before its event exists (ADR-160): from, stage, outcome and
    /// actor all match one of the two sign-off moves.
    /// </summary>
    public static bool IsRequiredApproval(string? from, string? stage, string? outcome, string? actor) =>
        (from, stage, outcome) switch
        {
            ("plan-review", "plan_critic", "approve") or ("design", "ux_designer", "done") => actor == stage,
            _ => false,
        };

    /// <summary>A stage's verdict on the issue: the event it writes, without a model, naming its outcome.</summary>
    private static bool Decision(JsonObject e, string stage) =>
        e["stage"]?.ToString() == stage && e["model"] is null && e["outcome"]?.ToString() is "approve" or "changes" or "escalate" or IssueStage.RoundsOutOutcome;

    private static IEnumerable<double> Waits(List<JsonObject> list, DateTimeOffset from, DateTimeOffset to)
    {
        DateTimeOffset? since = null;
        foreach (var e in list)
        {
            if (e["to_status"]?.ToString() is not { } next)
            {
                continue;
            }

            var at = Spend.Ts(e)!.Value;
            if (since is { } s && at >= from && at < to)
            {
                yield return (at - s).TotalHours;
            }

            since = next is TransitionRules.NeedsHuman or "ready-to-merge" ? at : null;
        }
    }

    /// <summary>The scopes as plain text: each number with the window before it, its sample and definition.</summary>
    public static string Render(IReadOnlyList<MetricsScope> scopes)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        var s = new StringBuilder();
        foreach (var scope in scopes)
        {
            var title = scope.Product.Length == 0 ? "the whole factory" : $"{scope.Product} ({scope.Repo})";
            s.Append(CultureInfo.InvariantCulture, $"== {title}, {Day(scope.Now.From)} to {Day(scope.Now.To)} (before: {Day(scope.Before.From)} to {Day(scope.Before.To)})\n");
            if (scope.Backlog is { } backlog)
            {
                s.Append(CultureInfo.InvariantCulture, $"  Backlog: {Ui.Backlog.Line(backlog.All)}\n");
                foreach (var m in backlog.Milestones)
                {
                    s.Append(CultureInfo.InvariantCulture, $"    {m.Name}: {Ui.Backlog.Line(m)}\n");
                }
            }

            s.Append(CultureInfo.InvariantCulture, $"  Per closed ticket: {ClosedLine(scope.Now.Closed)}; before: {ClosedLine(scope.Before.Closed)}\n");
            s.Append("      Tokens of its stage runs and the time from its first event to its merge, for the issues merged in the window (ADR-114).\n");
            for (var i = 0; i < scope.Now.Numbers.Count; i++)
            {
                var now = scope.Now.Numbers[i];
                var before = scope.Before.Numbers[i];
                s.Append(CultureInfo.InvariantCulture, $"  {now.Label}: {now.Value} (n={now.Sample}); before: {before.Value} (n={before.Sample})\n");
                s.Append(CultureInfo.InvariantCulture, $"      {now.Definition}\n");
            }

            if (scope.Now.Reruns.Count > 0)
            {
                s.Append("  Why stages ran again:\n");
                foreach (var r in scope.Now.Reruns)
                {
                    s.Append(CultureInfo.InvariantCulture, $"    {r.Cause}: {r.Runs} runs, ${r.CostUsd:0.00}, {r.Hours:0.0} h\n");
                }
            }

            if (scope.Now.Roles.Count > 0)
            {
                s.Append("  Where the time and tokens went:\n");
                foreach (var r in scope.Now.Roles)
                {
                    s.Append(CultureInfo.InvariantCulture, $"    {r.Role}: {r.Runs} runs, {r.Hours:0.0} h ({r.TimeShare:0%} of time), {r.Tokens / 1e6:0.0}M tokens ({r.TokenShare:0%}), ${r.CostUsd:0.00}\n");
                }
            }

            foreach (var l in scope.Now.Loops)
            {
                s.Append(CultureInfo.InvariantCulture, $"  Loop {l.Author} -> {l.Critic}: {l.Issues} issues, rounds median {l.MedianRounds:0.#}, p90 {l.P90Rounds:0.#}; approved first time {Percent(l.FirstPass ?? 0, 1)}, ended with you {Percent(l.EndedWithYou ?? 0, 1)}\n");
            }

            s.Append('\n');
        }

        return s.ToString();
    }

    /// <summary>One line for a window's closed tickets: means with their medians, and how many tickets.</summary>
    public static string ClosedLine(ClosedTicketCost c)
    {
        ArgumentNullException.ThrowIfNull(c);
        return c.Tickets == 0
            ? "none closed (n=0)"
            : $"avg {TokenCount(c.MeanTokens)} tokens (median {TokenCount(c.MedianTokens)}) · avg {Hours(c.MeanHours)} (median {Hours(c.MedianHours)}), agents busy avg {Hours(c.MeanBusyHours)} (median {Hours(c.MedianBusyHours)}) · n={Num(c.Tickets)}";
    }

    private static string TokenCount(double? t) => t switch
    {
        null => "–",
        >= 1e6 => (t.Value / 1e6).ToString("0.0", CultureInfo.InvariantCulture) + "M",
        >= 1e3 => (t.Value / 1e3).ToString("0", CultureInfo.InvariantCulture) + "k",
        _ => t.Value.ToString("0", CultureInfo.InvariantCulture),
    };

    private static string Day(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string Key(JsonObject e) => $"{e["repo"]}#{IssueOf(e)}";

    private static (string, int) Split(string key)
    {
        var at = key.LastIndexOf('#');
        return (key[..at], int.Parse(key[(at + 1)..], CultureInfo.InvariantCulture));
    }

    private static int? IssueOf(JsonObject e) => e["issue"] is JsonValue n && n.TryGetValue<int>(out var i) ? i : null;

    private static double Cost(JsonObject e) => e["cost_usd"] is JsonValue v && v.TryGetValue<double>(out var c) ? c : 0;

    private static double Ms(JsonObject e) => e["model"] is JsonValue && e["duration_ms"] is JsonValue v && v.TryGetValue<long>(out var ms) ? ms : 0;

    public static double? Median(IReadOnlyList<double> xs) => Quantile(xs, 0.5);

    public static double? P90(IReadOnlyList<double> xs) => Quantile(xs, 0.9);

    /// <summary>The nearest-rank quantile: an actual value from the sample, null for an empty one.</summary>
    public static double? Quantile(IReadOnlyList<double> xs, double q)
    {
        ArgumentNullException.ThrowIfNull(xs);
        if (xs.Count == 0)
        {
            return null;
        }

        var sorted = xs.Order().ToList();
        var rank = (int)Math.Ceiling(q * sorted.Count);
        return sorted[Math.Clamp(rank, 1, sorted.Count) - 1];
    }

    private static double? Share(double part, double whole) => whole <= 0 ? null : Math.Round(part / whole, 4);

    private static string Percent(double part, double whole) =>
        whole <= 0 ? "–" : (part / whole).ToString("0%", CultureInfo.InvariantCulture);

    private static string Usd(double? v) => v is { } x ? "$" + x.ToString("0.00", CultureInfo.InvariantCulture) : "–";

    private static string Hours(double? v) => v switch
    {
        null => "–",
        < 1 => (v.Value * 60).ToString("0", CultureInfo.InvariantCulture) + " min",
        < 48 => v.Value.ToString("0.0", CultureInfo.InvariantCulture) + " h",
        _ => (v.Value / 24).ToString("0.0", CultureInfo.InvariantCulture) + " d",
    };

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}
