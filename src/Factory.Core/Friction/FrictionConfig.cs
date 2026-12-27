using System.Text.RegularExpressions;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Factory.Core.Friction;

/// <summary>factory/config/friction.yml: the judge's window, its detectors' thresholds, and the factory-ops role's settings (ADR-057).</summary>
public sealed partial class FrictionConfig
{
    public string Repo { get; init; } = "";
    public string Label { get; init; } = "";

    /// <summary>
    /// The pipeline status a new friction issue enters with (ADR-071): "proposed" sends it to triage like any
    /// idea; "" keeps it out of the pipeline (ADR-165, as ADR-066 had it), for the orchestrator, `factory ops` or Daniel to take.
    /// </summary>
    public string Status { get; init; } = "";
    public int WindowDays { get; init; }
    public int EvidenceMax { get; init; } = 12;
    public DetectorsConfig Detectors { get; init; } = new();
    public OpsConfig Ops { get; init; } = new();

    public static FrictionConfig Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>Reads and checks the config; anything missing or out of range fails loading.</summary>
    public static FrictionConfig Parse(string yaml)
    {
        var config = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .Build()
            .Deserialize<FrictionConfig>(yaml) ?? new FrictionConfig();
        Check(config);
        return config;
    }

    private static void Check(FrictionConfig c)
    {
        string? bad = !RepoName().IsMatch(c.Repo) ? "repo must be owner/name"
            : string.IsNullOrWhiteSpace(c.Label) ? "label is missing"
            : c.Status is not ("" or "proposed") ? "status must be proposed or empty"
            : c.WindowDays is < 1 or > 30 ? "window_days must be 1 to 30"
            : c.EvidenceMax is < 1 or > 50 ? "evidence_max must be 1 to 50"
            : null;
        bad ??= c.Detectors.All().FirstOrDefault(d => d.Value is null || d.Value.MinCount < 1) is { Key: { } name } ? $"detectors.{name}.min_count must be at least 1" : null;
        bad ??= c.Detectors.Metrics.MinSample < 1 ? "detectors.metrics.min_sample must be at least 1"
            : c.Detectors.Metrics.Limits().Any(l => l.Limit is < 0 or > 1) ? "detectors.metrics limits are shares between 0 and 1" : null;
        bad ??= c.Detectors.RejectedOutput.ShareAbove is <= 0 or >= 1 ? "detectors.rejected_output.share_above is a share between 0 and 1"
            : c.Detectors.RejectedOutput.MinRuns < 3 ? "detectors.rejected_output.min_runs must be at least 3" : null;
        bad ??= c.Detectors.UseGrowth.Factor <= 1 ? "detectors.use_growth.factor must be above 1"
            : c.Detectors.UseGrowth.MinRuns < 3 ? "detectors.use_growth.min_runs must be at least 3"
            : c.Detectors.UseGrowth.Days is < 1 or > 30 ? "detectors.use_growth.days must be 1 to 30" : null;
        bad ??= c.Detectors.CostOutlier.Factor <= 1 ? "detectors.cost_outlier.factor must be above 1"
            : c.Detectors.CostOutlier.MinRuns < 3 ? "detectors.cost_outlier.min_runs must be at least 3"
            : null;
        var o = c.Ops;
        bad ??= string.IsNullOrWhiteSpace(o.Sandbox) ? "ops.sandbox is missing"
            : o.HeadRepo.Length > 0 && !RepoName().IsMatch(o.HeadRepo) ? "ops.head_repo must be owner/name or empty"
            : !BranchPrefix().IsMatch(o.BranchPrefix) ? "ops.branch_prefix must be lowercase letters, digits and - ending in /"
            : !o.Labels.Contains("risk:high", StringComparer.Ordinal) ? "ops.labels must hold risk:high: a change to the factory always needs Daniel"
            : string.IsNullOrWhiteSpace(o.BrakeLabel) ? "ops.brake_label is missing"
            : o.Diagnoses is < 0 or > 10 ? "ops.diagnoses must be 0 to 10"
            : o.EvalK is < 1 or > 10 ? "ops.eval_k must be 1 to 10"
            : string.IsNullOrWhiteSpace(o.EvalProduct) || string.IsNullOrWhiteSpace(o.EvalCasesDir) ? "ops.eval_product and ops.eval_cases_dir are needed"
            : null;
        if (bad is not null)
        {
            throw new FormatException($"friction.yml: {bad}");
        }
    }

    [GeneratedRegex("^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?/[A-Za-z0-9_.][A-Za-z0-9_.-]*$")]
    private static partial Regex RepoName();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*/$")]
    private static partial Regex BranchPrefix();
}

public sealed class DetectorConfig
{
    public int MinCount { get; init; }
}

public sealed class CostOutlierConfig
{
    public int MinCount { get; init; }
    public double Factor { get; init; }
    public int MinRuns { get; init; }
}

/// <summary>A stage whose share of runs with a rejected answer passes share_above, on min_runs runs (ADR-132).</summary>
public sealed class RejectedOutputConfig
{
    public int MinCount { get; init; }
    public double ShareAbove { get; init; }
    public int MinRuns { get; init; }
}

/// <summary>A stage whose median weighted use over the last days passes factor × that of the days before, on min_runs runs each (ADR-146).</summary>
public sealed class UseGrowthConfig
{
    public int MinCount { get; init; }
    public double Factor { get; init; }
    public int MinRuns { get; init; }
    public int Days { get; init; }
}

/// <summary>
/// The limits the judge holds each product's numbers to (ADR-084), over friction.yml window_days: a
/// share below a *_below or above an *_above limit, on at least min_sample items, is a finding. 0 is off.
/// </summary>
public sealed class MetricLimitsConfig
{
    public int MinSample { get; init; } = 10;
    public double SpecFirstPassBelow { get; init; }
    public double PrFirstPassBelow { get; init; }
    public double RedoneCostAbove { get; init; }
    public double NeedsYouAbove { get; init; }
    public double FailedRunsAbove { get; init; }

    /// <summary>An author–critic loop whose median rounds reach this is a finding, on any number of issues (ADR-096); 0 turns it off.</summary>
    public double LoopRoundsAtLeast { get; init; }

    /// <summary>An author–critic loop that sends more than this share of its issues to Daniel, on min_sample issues, is a finding (ADR-096).</summary>
    public double LoopToYouAbove { get; init; }

    /// <summary>Each limit: the metric's key, the limit, and whether a value below it (true) or above it (false) is bad.</summary>
    public IReadOnlyList<(string Key, double Limit, bool Below)> Limits() =>
    [
        ("spec_critic_first_pass", SpecFirstPassBelow, true),
        ("reviewer_first_pass", PrFirstPassBelow, true),
        ("reruns", RedoneCostAbove, false),
        ("needs_you", NeedsYouAbove, false),
        ("failed_runs", FailedRunsAbove, false),
    ];
}

public sealed class DetectorsConfig
{
    public DetectorConfig StageFailure { get; init; } = new();
    public DetectorConfig Escalation { get; init; } = new();
    public DetectorConfig RoundsOut { get; init; } = new();
    public DetectorConfig Breaker { get; init; } = new();
    public CostOutlierConfig CostOutlier { get; init; } = new();
    public RejectedOutputConfig RejectedOutput { get; init; } = new();
    public UseGrowthConfig UseGrowth { get; init; } = new();
    public DetectorConfig Stuck { get; init; } = new();
    public DetectorConfig GateRefused { get; init; } = new();
    public MetricLimitsConfig Metrics { get; init; } = new();

    /// <summary>Every detector's least count, by its name in friction.yml.</summary>
    public IReadOnlyDictionary<string, DetectorConfig?> All() => new Dictionary<string, DetectorConfig?>(StringComparer.Ordinal)
    {
        [Detectors.StageFailure] = StageFailure,
        [Detectors.Escalation] = Escalation,
        [Detectors.RoundsOut] = RoundsOut,
        [Detectors.Breaker] = Breaker,
        [Detectors.CostOutlier] = new DetectorConfig { MinCount = CostOutlier.MinCount },
        [Detectors.RejectedOutput] = new DetectorConfig { MinCount = RejectedOutput.MinCount },
        [Detectors.UseGrowth] = new DetectorConfig { MinCount = UseGrowth.MinCount },
        [Detectors.Stuck] = Stuck,
        [Detectors.GateRefused] = GateRefused,
        [Detectors.Metric] = new DetectorConfig { MinCount = 1 },
    };

    public int MinCount(string detector) => All()[detector]!.MinCount;
}

public sealed class OpsConfig
{
    public string Sandbox { get; init; } = "";
    public string HeadRepo { get; init; } = "";
    public string BranchPrefix { get; init; } = "";
    public List<string> Labels { get; init; } = [];
    public string BrakeLabel { get; init; } = "";
    public int Diagnoses { get; init; } = 3;
    public string EvalProduct { get; init; } = "";
    public string EvalCasesDir { get; init; } = "";
    public int EvalK { get; init; } = 3;
}
