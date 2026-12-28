using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Core.Attention;
using Factory.Core.Stages;

namespace Factory.Core.Friction;

/// <summary>
/// One event behind a finding: the factory's own record (ADR-041 id, time, where, what), with the
/// event's error, summary or reason masked, on one line and cut. That text can come from a model
/// or an issue: it is data wherever it is shown.
/// </summary>
public sealed record Evidence(string Id, DateTimeOffset Ts, string Repo, int? Issue, string Stage, string Outcome, string? TraceId, string? Detail);

/// <summary>
/// Recurring friction one detector found (ADR-057): a stable fingerprint that names the kind and
/// never the counts, a title, what it means, the least count that makes it a finding
/// (friction.yml), and every event behind it in the window, oldest first.
/// </summary>
public sealed record Finding(string Fingerprint, string Detector, string Title, string Explanation, int MinCount, IReadOnlyList<Evidence> Evidence)
{
    public int Count => Evidence.Count;

    /// <summary>Whether the count reached the detector's threshold.</summary>
    public bool Over => Count >= MinCount;

    /// <summary>How many of its events came after <paramref name="time"/>: friction that came back after its issue was closed.</summary>
    public int CountSince(DateTimeOffset time) => Evidence.Count(e => e.Ts > time);
}

/// <summary>What the judge reads besides the event log: the open issues of each product repo, and the statuses a stage works on.</summary>
public sealed record JudgeWorld(IReadOnlyDictionary<string, IReadOnlyList<OpenIssue>> OpenIssues, IReadOnlySet<string> StageStatuses)
{
    /// <summary>
    /// The repos of the products registered today (ADR-165): an event of any other repo is a retired product's, and no
    /// friction to fix. Null judges every event: also when a registration didn't load, so a typo hides nothing.
    /// </summary>
    public IReadOnlySet<string>? Repos { get; init; }

    /// <summary>Every registered product's repos and the factory's own, for <see cref="Repos"/>; null when a registration doesn't load.</summary>
    public static IReadOnlySet<string>? RegisteredRepos(FactoryPaths paths, string factoryRepo)
    {
        var broken = false;
        var products = ProductRegistration.All(paths, _ => broken = true);
        return broken ? null : new HashSet<string>(products.SelectMany(p => p.Repos).Append(factoryRepo), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Whether the judge reads this event. One without a repo is the factory's own (the inbox's brief), so it counts.</summary>
    public bool Judges(JsonObject e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return Repos is null || e["repo"]?.ToString() is not { Length: > 0 } repo || Repos.Contains(repo);
    }

    public static readonly JudgeWorld Empty = new(new Dictionary<string, IReadOnlyList<OpenIssue>>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
}

/// <summary>
/// The judge's detectors (ADR-057): deterministic, over the factory's own event log, no model and
/// no network. Each returns every candidate with its count, under its threshold too, so a
/// finding whose issue is open gets its count updated as it falls; <see cref="Find"/> runs them all.
/// </summary>
public static class Detectors
{
    public const string StageFailure = "stage_failure";
    public const string Escalation = "escalation";
    public const string RoundsOut = "rounds_out";
    public const string Breaker = "breaker";
    public const string CostOutlier = "cost_outlier";
    public const string RejectedOutput = "rejected_output";
    public const string UseGrowth = "use_growth";
    public const string Stuck = "stuck";
    public const string GateRefused = "gate_refused";
    public const string Metric = "metrics";

    /// <summary>Stages whose lines are the judge's and factory-ops' own bookkeeping, never friction.</summary>
    public const string JudgeStage = "judge";

    public const int DetailMax = 160;

    /// <summary>Every detector over the window that ends at <paramref name="now"/>, sorted by fingerprint.</summary>
    public static IReadOnlyList<Finding> Find(IReadOnlyList<JsonObject> events, FrictionConfig config, BudgetsConfig budgets, JudgeWorld world, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(budgets);
        ArgumentNullException.ThrowIfNull(world);
        var from = now - TimeSpan.FromDays(config.WindowDays);
        var log = events.Where(e => !Notify.EventReader.IsWait(e) && e["stage"]?.ToString() != JudgeStage).ToList();
        var all = log.Where(world.Judges).ToList();
        var window = all.Where(e => Spend.Ts(e) is { } ts && ts > from && ts <= now).ToList();
        var d = config.Detectors;
        return
        [
            .. StageFailures(window, d.StageFailure.MinCount),
            .. Escalations(window, d.Escalation.MinCount),
            .. RoundsOuts(window, d.RoundsOut.MinCount),
            .. BreakerTrips(log, budgets.CircuitBreakers, from, now, d.Breaker.MinCount, all),
            .. CostOutliers(window, d.CostOutlier),
            .. RejectedOutputs(window, d.RejectedOutput),
            .. UseGrowths(all, d.UseGrowth, now),
            .. StuckIssues(all, world, budgets.Stalls, now, d.Stuck.MinCount),
            .. GateRefusals(window, d.GateRefused.MinCount),
            .. MetricLimits(all, d.Metrics, from, now),
        ];
    }

    /// <summary>
    /// Runs of one stage with no valid output, by the cause the executor wrote (it writes these
    /// errors itself, so the cause is stable), and crashes of the stage. A throttled run is its own
    /// cause: it retries by itself (ADR-038), but a stage throttled every day is still friction.
    /// </summary>
    public static IReadOnlyList<Finding> StageFailures(IEnumerable<JsonObject> window, int minCount) =>
        [.. window
            .Where(e => IsFailedRun(e) || Outcome(e) == Tick.Crashed)
            .GroupBy(e => (Stage: Stage(e), Cause: Outcome(e) == Tick.Crashed ? "crashed" : Cause(e["error"]?.ToString())))
            .Select(g => new Finding(
                $"stage-failure:{g.Key.Stage}:{g.Key.Cause}", StageFailure,
                $"the {g.Key.Stage} fails: {CauseText(g.Key.Cause)}",
                $"Runs of the {g.Key.Stage} ended without a valid output, or crashed, with the cause `{g.Key.Cause}`. Each one cost a run and, after the retry, a wait for Daniel.",
                minCount, Ordered(g)))
            .OrderBy(f => f.Fingerprint, StringComparer.Ordinal)];

    /// <summary>
    /// Moves to needs-human of one kind (stage and outcome). A no-output move counts under <see cref="StageFailures"/>.
    /// A required approval (ADR-128: the plan or design waiting for Daniel's /approve) is the route transitions.yml
    /// takes on purpose, not a stage asking too readily, so it is no escalation (ADR-160).
    /// </summary>
    public static IReadOnlyList<Finding> Escalations(IEnumerable<JsonObject> window, int minCount) =>
        [.. window
            .Where(e => e["to_status"]?.ToString() == Transitions.TransitionRules.NeedsHuman && Outcome(e) != IssueStage.NoOutputOutcome
                && !Ui.Metrics.IsRequiredApproval(e))
            .GroupBy(e => (Stage: Stage(e), Outcome: Outcome(e)))
            .Select(g => new Finding(
                $"escalation:{g.Key.Stage}:{g.Key.Outcome}", Escalation,
                $"the {g.Key.Stage} sends work to Daniel ({g.Key.Outcome})",
                $"Issues moved to needs-human from the {g.Key.Stage} with the outcome `{g.Key.Outcome}`. Repeated, it may be a prompt that asks too readily, a missing rule, or a real gap in the product's docs.",
                minCount, Ordered(g)))
            .OrderBy(f => f.Fingerprint, StringComparer.Ordinal)];

    /// <summary>Loops that ran out without a blocker and went on (ADR-053), per stage.</summary>
    public static IReadOnlyList<Finding> RoundsOuts(IEnumerable<JsonObject> window, int minCount) =>
        [.. window
            .Where(e => Outcome(e) == IssueStage.RoundsOutOutcome)
            .GroupBy(Stage)
            .Select(g => new Finding(
                $"rounds-out:{g.Key}", RoundsOut,
                $"the {g.Key}'s loop runs out of rounds",
                $"The {g.Key} still asked for changes when budgets.yml `loops` ran out, so the work went on with open findings (ADR-053). Often it means the judge and the author disagree on the same point every round.",
                minCount, Ordered(g)))
            .OrderBy(f => f.Fingerprint, StringComparer.Ordinal)];

    /// <summary>
    /// Episodes of the failure-rate breaker (ADR-040), replayed from the log: at each stage run in
    /// the window, the rule the tick applies to the hour before it. An episode starts at the first
    /// run that trips it and ends at the first that doesn't; each episode is one count. The breaker counts every
    /// product together, so the replay does too; with <paramref name="judged"/> (ADR-165) an episode counts only when
    /// those events alone trip the rule as well, so a retired product's failures make none.
    /// </summary>
    public static IReadOnlyList<Finding> BreakerTrips(IReadOnlyList<JsonObject> all, CircuitBreakersConfig breaker, DateTimeOffset from, DateTimeOffset now, int minCount, IReadOnlyList<JsonObject>? judged = null)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(breaker);
        if (breaker.StageFailureRate1h <= 0)
        {
            return [];
        }

        bool Trips(IReadOnlyList<JsonObject> events, DateTimeOffset at)
        {
            var rate = Spend.LastHour(events, at);
            return rate.Runs >= Math.Max(1, breaker.MinRuns1h) && rate.Rate > breaker.StageFailureRate1h;
        }

        var runs = (judged ?? all).Where(e => Spend.Ts(e) is { } ts && ts > from && ts <= now && (IsRun(e) || Outcome(e) == Tick.Crashed)).OrderBy(e => Spend.Ts(e)).ToList();
        var episodes = new List<JsonObject>();
        var tripped = false;
        foreach (var run in runs)
        {
            var at = Spend.Ts(run)!.Value;
            var trips = Trips(all, at) && (judged is null || Trips(judged, at));
            if (trips && !tripped)
            {
                episodes.Add(run);
            }

            tripped = trips;
        }

        return
        [
            new Finding("breaker:stage-failure-rate", Breaker,
                "the failure-rate breaker trips",
                $"More than {Percent(breaker.StageFailureRate1h)} of an hour's stage runs failed or crashed (budgets.yml circuit_breakers), so the tick paused. Each episode starts at the run listed.",
                minCount, [.. episodes.Select(ToEvidence)]),
        ];
    }

    /// <summary>
    /// Runs that cost more than <c>factor</c> times the median of their stage's runs on the same product and model in the
    /// window (ADR-168, ADR-169: a big repo's run is no outlier next to a small one's, nor a fallback model's next to a
    /// cheaper one's), judged only where those have at least <c>min_runs</c> costed runs. One finding per stage. Once the window has events that count
    /// every model call (ADR-139), only those are compared: next to the older, lower costs each would be an outlier.
    /// </summary>
    public static IReadOnlyList<Finding> CostOutliers(IEnumerable<JsonObject> window, CostOutlierConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var findings = new List<Finding>();
        var runs = window.Where(e => IsRun(e) && Spend.Cost(e) > 0).ToList();
        runs = runs.Exists(e => ProviderBalance.LoadOf(e) is not null) ? [.. runs.Where(e => ProviderBalance.LoadOf(e) is not null)] : runs;
        foreach (var stage in runs.GroupBy(Stage).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var usual = new List<string>();
            var outliers = new List<(JsonObject Run, double Median)>();
            foreach (var alike in stage.GroupBy(e => (Repo: e["repo"]?.ToString() ?? "", Model: e["model"]?.ToString() ?? ""))
                         .OrderBy(g => g.Key.Repo, StringComparer.Ordinal).ThenBy(g => g.Key.Model, StringComparer.Ordinal))
            {
                var costs = alike.Select(Spend.Cost).Order().ToList();
                if (costs.Count < config.MinRuns)
                {
                    continue;
                }

                var median = costs.Count % 2 == 1 ? costs[costs.Count / 2] : (costs[(costs.Count / 2) - 1] + costs[costs.Count / 2]) / 2;
                usual.Add($"${median.ToString("0.000", CultureInfo.InvariantCulture)} over {costs.Count} runs{(alike.Key.Repo.Length > 0 ? $" on {alike.Key.Repo}" : "")} with {alike.Key.Model}");
                outliers.AddRange(alike.Where(e => Spend.Cost(e) > config.Factor * median).Select(e => (e, median)));
            }

            if (usual.Count == 0)
            {
                continue;
            }

            findings.Add(new Finding($"cost-outlier:{stage.Key}", CostOutlier,
                $"some {stage.Key} runs cost far more than usual",
                $"These runs cost more than {config.Factor.ToString("0.#", CultureInfo.InvariantCulture)} × the {stage.Key}'s median of {string.Join("; ", usual)}: a prompt that reads too much, a loop of tool calls, or an input that grew.",
                config.MinCount, [.. outliers.OrderBy(o => Spend.Ts(o.Run)).Select(o => ToEvidence(o.Run) with { Detail = CostDetail(o.Run, o.Median) })]));
        }

        return findings;
    }

    // the run's own numbers first, so the cut falls on the event's text: "$1.840, 3.4× median, 412,345 in / 8,123 out, weighted use 520k, 14.9 min: …"
    private static string CostDetail(JsonObject e, double median)
    {
        var cost = Spend.Cost(e);
        List<string> parts = [$"${cost.ToString("0.000", CultureInfo.InvariantCulture)}", $"{(cost / median).ToString("0.0", CultureInfo.InvariantCulture)}× median"];
        if (Long(e, "tokens_in") is { } tokensIn && Long(e, "tokens_out") is { } tokensOut)
        {
            parts.Add($"{tokensIn.ToString("N0", CultureInfo.InvariantCulture)} in / {tokensOut.ToString("N0", CultureInfo.InvariantCulture)} out");
        }

        if (ProviderBalance.LoadOf(e) is { } load)
        {
            parts.Add($"weighted use {Thousands(load)}k");
        }

        if (Long(e, "duration_ms") is { } ms)
        {
            parts.Add($"{(ms / 60_000.0).ToString("0.0", CultureInfo.InvariantCulture)} min");
        }

        var numbers = string.Join(", ", parts);
        var text = (e["error"] ?? e["summary"] ?? e["reason"])?.ToString();
        return OneLine(text is { Length: > 0 } ? $"{numbers}: {SecretMasker.Mask(text)}" : numbers, DetailMax);
    }

    private static long? Long(JsonObject e, string field) =>
        e[field] is JsonValue v && v.TryGetValue<long>(out var n) && n >= 0 ? n : null;

    /// <summary>
    /// A stage where more than <c>share_above</c> of its runs (on at least <c>min_runs</c>) had an answer
    /// the schema rejected (ADR-132). Each rejection reran the whole stage, so a run that ended well still
    /// paid twice. The evidence is the runs with a rejection, and the title names the rules they broke most.
    /// Under the share, the stage's finding has no evidence, so an open issue's count falls to zero.
    /// </summary>
    public static IReadOnlyList<Finding> RejectedOutputs(IEnumerable<JsonObject> window, RejectedOutputConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var findings = new List<Finding>();
        foreach (var stage in window.Where(IsRun).GroupBy(Stage).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var runs = stage.ToList();
            var rejected = runs.Where(WasRejected).ToList();
            if (rejected.Count == 0)
            {
                continue;
            }

            var share = (double)rejected.Count / runs.Count;
            var over = runs.Count >= config.MinRuns && share > config.ShareAbove;
            var rules = rejected
                .SelectMany(e => (e["rejected"]?.ToString() ?? "").Split("; ", StringSplitOptions.RemoveEmptyEntries))
                .Select(Rule)
                .Where(r => r.Length > 0)
                .GroupBy(r => r, StringComparer.Ordinal)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Take(3)
                .Select(g => $"`{g.Key}` ({g.Count().ToString(CultureInfo.InvariantCulture)})")
                .ToList();
            findings.Add(new Finding($"rejected-output:{stage.Key}", RejectedOutput,
                $"the {stage.Key}'s answers break its schema ({share.ToString("0%", CultureInfo.InvariantCulture)} of runs)",
                $"{rejected.Count.ToString(CultureInfo.InvariantCulture)} of the {stage.Key}'s {runs.Count.ToString(CultureInfo.InvariantCulture)} runs had an answer the schema rejected, "
                    + "and each rejection ran the whole stage again. "
                    + (rules.Count > 0 ? $"The rules broken most: {string.Join(", ", rules)}. " : "")
                    + "Look at what the prompt asks against what the schema allows: a limit the prompt never states, a field the prompt leaves out, a rule that contradicts another.",
                config.MinCount,
                over ? [.. rejected.OrderBy(e => Spend.Ts(e)).Select(e => ToEvidence(e) with { Detail = OneLine(e["rejected"]!.ToString(), DetailMax) })] : []));
        }

        return findings;
    }

    /// <summary>
    /// A stage whose typical run uses more than before (ADR-146): the median weighted use (<see cref="ProviderBalance.LoadOf"/>)
    /// of its runs in the last <c>days</c> against the <c>days</c> before, each with at least <c>min_runs</c> runs. A single
    /// dear run is <see cref="CostOutliers"/>' work; this finds the slow growth no single run shows. The evidence is the
    /// runs above the old median times <c>factor</c>; under it there is none, so an open issue's count falls to zero.
    /// </summary>
    public static IReadOnlyList<Finding> UseGrowths(IReadOnlyList<JsonObject> all, UseGrowthConfig config, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(config);
        var middle = now - TimeSpan.FromDays(config.Days);
        var from = middle - TimeSpan.FromDays(config.Days);
        var findings = new List<Finding>();
        var runs = all.Where(e => IsRun(e) && ProviderBalance.LoadOf(e) is > 0 && Spend.Ts(e) is { } ts && ts > from && ts <= now);
        foreach (var stage in runs.GroupBy(Stage).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var recent = stage.Where(e => Spend.Ts(e) > middle).ToList();
            var before = stage.Where(e => Spend.Ts(e) <= middle).ToList();
            if (recent.Count < config.MinRuns || before.Count < config.MinRuns)
            {
                continue;
            }

            var (was, latest) = (MedianLoad(before), MedianLoad(recent));
            var over = latest > config.Factor * was;
            findings.Add(new Finding($"use-growth:{stage.Key}", UseGrowth,
                $"a typical {stage.Key} run uses more than it did",
                $"The {stage.Key}'s median weighted use (ADR-139) went from {Thousands(was)}k over {Int(before.Count)} runs to {Thousands(latest)}k over {Int(recent.Count)} runs, "
                    + $"comparing the last {Int(config.Days)} days with the {Int(config.Days)} before. Look for an input that grew, a prompt that asks for more reading, "
                    + "output of a tool pasted whole, or a product area without a map in its knowledge base.",
                config.MinCount,
                over ? [.. recent.Where(e => ProviderBalance.LoadOf(e) > config.Factor * was).OrderBy(e => Spend.Ts(e))
                    .Select(e => ToEvidence(e) with { Detail = $"weighted use {Thousands(ProviderBalance.LoadOf(e)!.Value)}k" })] : []));
        }

        return findings;
    }

    private static double MedianLoad(IEnumerable<JsonObject> runs)
    {
        var loads = runs.Select(e => ProviderBalance.LoadOf(e)!.Value).Order().ToList();
        return loads.Count % 2 == 1 ? loads[loads.Count / 2] : (loads[(loads.Count / 2) - 1] + loads[loads.Count / 2]) / 2;
    }

    private static string Thousands(double load) => (load / 1000).ToString("0", CultureInfo.InvariantCulture);

    private static string Int(int n) => n.ToString(CultureInfo.InvariantCulture);

    // a run whose first answer was rejected names the errors (ADR-132). Older events only have their attempt count,
    // and their retries ran before ADR-130 and ADR-131 changed what is rejected: the judge starts from the new field.
    private static bool WasRejected(JsonObject e) =>
        e["rejected"]?.ToString() is { Length: > 0 };

    // "/assumptions/3: maxLength: Value should be at most 400 characters (yours has 459; …)" → "/assumptions/N: maxLength: Value should be at most 400 characters"
    private static string Rule(string error)
    {
        var rule = Regex.Replace(error.Trim(), @"/\d+(?=[/:])", "/N", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        var cut = rule.IndexOf(" (yours", StringComparison.Ordinal);
        return OneLine(cut < 0 ? rule : rule[..cut], 120);
    }

    /// <summary>
    /// Open issues sitting in a status a stage works on past budgets.yml <c>stalls.status_hours</c>
    /// (<see cref="TickBrakes.Find"/>, the tick's own rule). An issue waiting for Daniel isn't
    /// friction of the factory: the tick pushes those already. Each issue and status is its own finding.
    /// </summary>
    public static IReadOnlyList<Finding> StuckIssues(IReadOnlyList<JsonObject> all, JudgeWorld world, StallsConfig stalls, DateTimeOffset now, int minCount)
    {
        ArgumentNullException.ThrowIfNull(world);
        var findings = new List<Finding>();
        foreach (var (repo, issues) in world.OpenIssues.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            foreach (var stall in TickBrakes.Find(repo, issues, all, world.StageStatuses, stalls, now).Where(s => !s.WaitsForHuman))
            {
                var n = stall.Issue.ToString(CultureInfo.InvariantCulture);
                var last = all.LastOrDefault(e => e["repo"]?.ToString() == repo && IssueOf(e) == stall.Issue);
                var evidence = last is null
                    ? new Evidence($"{repo}#{n}", stall.Since, repo, stall.Issue, "-", "-", null, $"in status:{stall.Status} since its creation")
                    : ToEvidence(last) with { Detail = $"in status:{stall.Status} since {stall.Since.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC" };
                findings.Add(new Finding($"stuck:{repo}#{n}:{stall.Status}", Stuck,
                    $"{repo}#{n} is stuck in {stall.Status}",
                    $"The issue sits in status:{stall.Status}, where a stage should move it, longer than budgets.yml stalls.status_hours; no stage moved it. The tick's plan (`factory tick` without --apply) says why it waits.",
                    minCount, [evidence]));
            }
        }

        return findings;
    }

    /// <summary>Inputs the injection gate stopped (ADR-024, ADR-054), per stage: an issue stage's gate or a chat turn in the panel.</summary>
    public static IReadOnlyList<Finding> GateRefusals(IEnumerable<JsonObject> window, int minCount) =>
        [.. window
            .Where(e => (Stage(e) == InjectionGate.EventStage && Outcome(e) == "suspected") || Outcome(e) == "gate_suspected")
            .GroupBy(Stage)
            .Select(g => new Finding(
                $"gate-refused:{g.Key}", GateRefused,
                g.Key == Chat.IssueChat.Role ? "the injection gate refuses chat turns" : g.Key == Chat.IdeaChat.Role ? "the injection gate refuses idea chat turns" : $"the injection gate stops work ({g.Key})",
                "Jev suspected injected instructions and the work didn't run. When the text is Daniel's own or an ordinary ticket, the gate's threshold or its questions in attention.yml need a look; that file is a brake, so only Daniel changes it.",
                minCount, Ordered(g)))
            .OrderBy(f => f.Fingerprint, StringComparer.Ordinal)];

    /// <summary>The cause of a failed run, from the error the executor itself wrote (StageRunner).</summary>
    public static string Cause(string? error) => error switch
    {
        null or "" => "unknown",
        _ when Tick.IsThrottledError(error) => "throttled",
        _ when error.StartsWith("timed out", StringComparison.Ordinal) => "timeout",
        _ when error.StartsWith("no valid output", StringComparison.Ordinal) || error.Contains("contains no JSON object", StringComparison.Ordinal) => "invalid_output",
        _ when error.StartsWith("pi's provider stopped", StringComparison.Ordinal) => "provider_error",
        _ when error.StartsWith("pi exited", StringComparison.Ordinal) => "pi_exit",
        _ when error.StartsWith("couldn't start pi", StringComparison.Ordinal) => "pi_start",
        _ when error.StartsWith("model ", StringComparison.Ordinal) && error.Contains("isn't listed", StringComparison.Ordinal) => "model_unlisted",
        _ => "other",
    };

    private static string CauseText(string cause) => cause switch
    {
        "crashed" => "the stage crashed",
        "throttled" => "the provider throttled it",
        "timeout" => "it timed out",
        "invalid_output" => "its answer broke the schema",
        "provider_error" => "the provider failed",
        "pi_exit" or "pi_start" => "Pi failed",
        "model_unlisted" => "its model isn't listed in the sandbox",
        _ => "no valid output",
    };

    /// <summary>A stage run's own event: it names its model, and the stage is its actor.</summary>
    private static bool IsRun(JsonObject e) =>
        e["model"] is JsonValue && e["actor"]?.ToString() == Stage(e) && Outcome(e) != "budget_exceeded";

    private static bool IsFailedRun(JsonObject e) => IsRun(e) && Outcome(e) == Tick.FailedRun;

    /// <summary>
    /// Each product's numbers (ADR-083) held to friction.yml's limits (ADR-084): a share past its limit
    /// on at least min_sample items is a finding per product and number, with the events that count
    /// against it as evidence. The factory-wide sum is not judged: a product's own numbers say where.
    /// </summary>
    public static IReadOnlyList<Finding> MetricLimits(IReadOnlyList<JsonObject> all, MetricLimitsConfig limits, DateTimeOffset from, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(limits);
        var findings = new List<Finding>();
        foreach (var product in all.Where(e => IssueOf(e) is > 0 && e["repo"]?.ToString() is { Length: > 0 })
                     .GroupBy(e => e["repo"]!.ToString()).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var events = product.OrderBy(e => Spend.Ts(e)).ToList();
            var window = Ui.Metrics.Window(events, [], from, now);
            var numbers = window.Numbers.ToDictionary(m => m.Key, StringComparer.Ordinal);
            numbers["reruns"] = Ui.Metrics.RedoneByTheFactory(events, from, now).Number;   // ADR-167: the panel's number counts what Daniel asked for too
            findings.AddRange(LoopLimits(product.Key, events, window.Loops, limits, from, now));
            foreach (var (key, limit, below) in limits.Limits())
            {
                if (limit <= 0 || !numbers.TryGetValue(key, out var m) || m.Share is not { } share || m.Sample < limits.MinSample
                    || (below ? share >= limit : share <= limit))
                {
                    continue;
                }

                var against = Ui.Metrics.Against(events, key, from, now);
                if (against.Count == 0)
                {
                    continue;
                }

                var shown = share.ToString("0%", CultureInfo.InvariantCulture);
                var bound = limit.ToString("0%", CultureInfo.InvariantCulture);
                findings.Add(new Finding(
                    $"metric:{key}:{product.Key}", Metric,
                    $"{product.Key}: {m.Label} is {shown} ({(below ? "below" : "above")} {bound})",
                    $"{m.Definition} Over the window it was {m.Value} on {m.Sample.ToString(CultureInfo.InvariantCulture)} items; friction.yml detectors.metrics wants it {(below ? "at least" : "at most")} {bound}. The events below count against it: look for what they share.",
                    1, Ordered(against, events)));
            }
        }

        return findings;
    }

    /// <summary>
    /// A product's author–critic loops held to friction.yml's loop limits (ADR-096): median rounds at or past
    /// loop_rounds_at_least (on any number of issues: one idea in 30 rounds is waste enough), and the share sent
    /// to Daniel past loop_to_you_above (on min_sample issues). The evidence is the critic's verdicts in the
    /// window that weren't approvals.
    /// </summary>
    public static IReadOnlyList<Finding> LoopLimits(string repo, IReadOnlyList<JsonObject> events, IReadOnlyList<Ui.LoopStat> loops,
        MetricLimitsConfig limits, DateTimeOffset from, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(loops);
        ArgumentNullException.ThrowIfNull(limits);
        var findings = new List<Finding>();
        foreach (var l in loops)
        {
            var name = $"{l.Author} and {l.Critic}";
            var issues = l.Issues.ToString(CultureInfo.InvariantCulture);
            IReadOnlyList<JsonObject> Verdicts(params string[] outcomes) => [.. events.Where(e =>
                Stage(e) == l.Critic && e["model"] is null && outcomes.Contains(Outcome(e))
                && Spend.Ts(e) is { } t && t >= from && t < now)];

            if (limits.LoopRoundsAtLeast > 0 && l.MedianRounds is { } rounds && rounds >= limits.LoopRoundsAtLeast
                && Verdicts("changes", "escalate", IssueStage.RoundsOutOutcome) is { Count: > 0 } against)
            {
                var shown = rounds.ToString("0.#", CultureInfo.InvariantCulture);
                findings.Add(new Finding(
                    $"metric:loop_rounds:{l.Critic}:{repo}", Metric,
                    $"{repo}: {name} take {shown} rounds per issue",
                    $"The {l.Critic} gave a median of {shown} verdicts per issue (p90 {l.P90Rounds?.ToString("0.#", CultureInfo.InvariantCulture)}) on the {issues} issues it judged in the window; friction.yml detectors.metrics wants fewer than {limits.LoopRoundsAtLeast.ToString("0.#", CultureInfo.InvariantCulture)}. Each round reruns the {l.Author}. The verdicts below asked for more: look for what the {l.Author} keeps missing, or what the {l.Critic} asks for that it can't see.",
                    1, Ordered(against, events)));
            }

            if (limits.LoopToYouAbove > 0 && l.EndedWithYou is { } you && you > limits.LoopToYouAbove && l.Issues >= limits.MinSample
                && Verdicts("escalate", IssueStage.RoundsOutOutcome) is { Count: > 0 } sent)
            {
                var shown = you.ToString("0%", CultureInfo.InvariantCulture);
                findings.Add(new Finding(
                    $"metric:loop_to_you:{l.Critic}:{repo}", Metric,
                    $"{repo}: {name} send {shown} of issues to Daniel",
                    $"Of the {issues} issues the {l.Critic} judged in the window, {shown} went to Daniel (escalate, or out of rounds); friction.yml detectors.metrics wants at most {limits.LoopToYouAbove.ToString("0%", CultureInfo.InvariantCulture)}. The escalations below are the evidence: look for what they share.",
                    1, Ordered(sent, events)));
            }
        }

        return findings;
    }

    private static IReadOnlyList<Evidence> Ordered(IEnumerable<JsonObject> events) =>
        [.. events.OrderBy(e => Spend.Ts(e)).Select(ToEvidence)];

    /// <summary>
    /// The evidence with each verdict joined to the run that gave it (ADR-103): a verdict event has no trace, but its run
    /// (same job, repo and issue, with a model) has one, and the factory commit it ran on, so the evidence says which
    /// code each verdict came from.
    /// </summary>
    private static IReadOnlyList<Evidence> Ordered(IEnumerable<JsonObject> events, IReadOnlyList<JsonObject> all)
    {
        var runs = all.Where(e => e["model"] is JsonValue && e["job_id"]?.ToString() is { Length: > 0 })
            .GroupBy(e => (Job: e["job_id"]!.ToString(), Repo: e["repo"]?.ToString(), Issue: IssueOf(e)))
            .ToDictionary(g => g.Key, g => g.Last());
        return [.. Ordered(events).Zip(events.OrderBy(e => Spend.Ts(e)), (evidence, e) =>
            evidence.TraceId is null && e["job_id"]?.ToString() is { Length: > 0 } job
                && runs.TryGetValue((job, e["repo"]?.ToString(), IssueOf(e)), out var run)
                ? evidence with
                {
                    TraceId = run["trace_id"]?.ToString(),
                    Detail = run["factory_sha"]?.ToString() is { Length: >= 8 } sha
                        ? OneLine($"factory {sha[..8]}" + (evidence.Detail is { } d ? $": {d}" : ""), DetailMax)
                        : evidence.Detail,
                }
                : evidence)];
    }

    public static Evidence ToEvidence(JsonObject e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var ts = Spend.Ts(e) ?? DateTimeOffset.MinValue;
        var detail = (e["error"] ?? e["summary"] ?? e["reason"])?.ToString();
        return new Evidence(
            e["id"]?.ToString() is { Length: > 0 } id ? id : $"{Stage(e)}@{ts.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}",
            ts,
            e["repo"]?.ToString() ?? "",
            IssueOf(e),
            Stage(e),
            Outcome(e),
            e["trace_id"]?.ToString(),
            detail is null ? null : OneLine(SecretMasker.Mask(detail), DetailMax));
    }

    /// <summary>The text on one line, without control characters, cut to <paramref name="max"/>.</summary>
    public static string OneLine(string text, int max)
    {
        ArgumentNullException.ThrowIfNull(text);
        var line = new string([.. text.Select(c => char.IsControl(c) ? ' ' : c)]).Trim();
        return line.Length <= max ? line : line[..(max - 1)] + "…";
    }

    private static string Stage(JsonObject e) => e["stage"]?.ToString() ?? "?";

    private static string Outcome(JsonObject e) => e["outcome"]?.ToString() ?? "?";

    private static int? IssueOf(JsonObject e) => e["issue"] is JsonValue n && n.TryGetValue<int>(out var number) ? number : null;

    private static string Percent(double share) => (share * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
}
