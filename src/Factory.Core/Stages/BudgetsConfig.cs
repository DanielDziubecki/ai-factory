using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Factory.Core.Stages;

/// <summary>The parts of factory/config/budgets.yml the stage executor enforces.</summary>
public sealed class BudgetsConfig
{
    public LoopsConfig Loops { get; init; } = new();
    public RateLimitsConfig RateLimits { get; init; } = new();
    public Dictionary<string, int> TimeoutsMinutes { get; init; } = [];

    /// <summary>The most one ticket may cost in estimated USD before a human decides (ADR-040); 0 means no limit.</summary>
    public double PerTicketUsd { get; init; }

    /// <summary>The most all products may cost in one UTC month, in estimated USD (ADR-040); 0 means no limit.</summary>
    public double MonthlyUsd { get; init; }

    /// <summary>The share of <see cref="MonthlyUsd"/> at which one push warns (ADR-040).</summary>
    public double MonthlyAlertAt { get; init; } = 0.8;

    public CircuitBreakersConfig CircuitBreakers { get; init; } = new();
    public StallsConfig Stalls { get; init; } = new();

    public static BudgetsConfig Load(string path) => Parse(File.ReadAllText(path));

    public static BudgetsConfig Parse(string yaml) =>
        new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build()
            .Deserialize<BudgetsConfig>(yaml) ?? new BudgetsConfig();

    public TimeSpan Timeout(string budgetKey) =>
        TimeoutsMinutes.TryGetValue(budgetKey, out var minutes) && minutes > 0
            ? TimeSpan.FromMinutes(minutes)
            : throw new FormatException($"budgets.yml: no timeouts_minutes.{budgetKey}");
}

public sealed class RateLimitsConfig
{
    /// <summary>All stage runs of all products in one UTC day; 0 means no limit.</summary>
    public int StageRunsPerDay { get; init; }

    /// <summary>PRs the merge gate may merge without Daniel in one UTC day, all products together (ADR-013); at 0 none.</summary>
    public int AutoMergesPerDay { get; init; }

    /// <summary>Most tickets in the spec loop (refining or critique) at once, per product; the scheduler adds none at 0.</summary>
    public int WipRefining { get; init; }
    public int WipInDev { get; init; }

    /// <summary>Most stages one tick runs at once (ADR-034); 0 or less means one at a time.</summary>
    public int TickParallel { get; init; }

    /// <summary>Minutes before the tick retries a stage the provider throttled or that crashed (ADR-038); 0 or less means 30.</summary>
    public int RetryAfterMinutes { get; init; }

    /// <summary>
    /// The base pause before a throttled or crashed stage runs again (ADR-038, ADR-078): <see cref="RetryAfterMinutes"/>,
    /// or 30 minutes when that is 0 or less. The tick and the panel both read it here, so they show the same retry time.
    /// </summary>
    [YamlIgnore]
    public TimeSpan RetryAfter => TimeSpan.FromMinutes(RetryAfterMinutes > 0 ? RetryAfterMinutes : 30);

    /// <summary>
    /// Turns of `factory ui`'s issue chat in one UTC day, all issues together (ADR-054); each is a model run and
    /// counts against <see cref="StageRunsPerDay"/> too. 0 or less: no chat turn runs (fails closed).
    /// </summary>
    public int ChatTurnsPerDay { get; init; }

    /// <summary>New friction issues `factory judge` opens in one UTC day (ADR-057); updates of open ones don't count. 0 or less: it opens none (fails closed).</summary>
    public int FrictionIssuesPerDay { get; init; }

    /// <summary>Runs of the factory-ops role in one UTC day (ADR-057); each counts against <see cref="StageRunsPerDay"/> too. 0 or less: none runs.</summary>
    public int OpsRunsPerDay { get; init; }
}

/// <summary>budgets.yml `circuit_breakers`: what stops the whole tick rather than one issue.</summary>
public sealed class CircuitBreakersConfig
{
    public int ReopenLimit { get; init; }

    /// <summary>Above this share of failed stage runs in the last hour the tick starts nothing new (ADR-040); 0 or less turns it off.</summary>
    [YamlMember(Alias = "stage_failure_rate_1h")]
    public double StageFailureRate1h { get; init; }

    /// <summary>The fewest stage runs in the last hour the rate is judged on, so one failed run isn't a 100% rate.</summary>
    [YamlMember(Alias = "min_runs_1h")]
    public int MinRuns1h { get; init; } = 5;
}

/// <summary>budgets.yml `stalls`: how long an open issue may sit in one status before one push says so (ADR-040).</summary>
public sealed class StallsConfig
{
    /// <summary>Hours in a status a tick role works on (refining, critique, in-dev, in-review); 0 or less turns it off.</summary>
    public double StatusHours { get; init; }

    /// <summary>Hours waiting for a human: needs-human, ready-to-merge, or an approved review waiting for its merge; 0 or less turns it off.</summary>
    public double HumanHours { get; init; }
}

/// <summary>budgets.yml `loops`: how often each loop may go round before a human decides.</summary>
public sealed class LoopsConfig
{
    /// <summary>Refine ↔ critique rounds: the critic asking for changes in the last one escalates instead.</summary>
    public int SpecRounds { get; init; }
    public int PlanRounds { get; init; }
    public int ReviewRounds { get; init; }
    public int OutputRetries { get; init; } = 1;

    /// <summary>
    /// The limit a transitions.yml <c>bound</c> names. Fails closed: an unknown key, or a limit
    /// that isn't positive, throws rather than leaving a loop unbounded.
    /// </summary>
    public int Rounds(string key)
    {
        var limit = key switch
        {
            "spec_rounds" => SpecRounds,
            "plan_rounds" => PlanRounds,
            "review_rounds" => ReviewRounds,
            _ => throw new FormatException("transitions.yml: a bound is not a round limit in budgets.yml loops (spec_rounds, plan_rounds or review_rounds)"),
        };
        return limit > 0 ? limit : throw new FormatException($"budgets.yml: loops.{key} must be a positive number of rounds");
    }
}
