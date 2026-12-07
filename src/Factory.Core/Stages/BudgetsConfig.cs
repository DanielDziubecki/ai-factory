using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Factory.Core.Stages;

/// <summary>The parts of factory/config/budgets.yml the stage executor enforces.</summary>
public sealed class BudgetsConfig
{
    public LoopsConfig Loops { get; init; } = new();
    public RateLimitsConfig RateLimits { get; init; } = new();
    public Dictionary<string, int> TimeoutsMinutes { get; init; } = [];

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

    /// <summary>Most tickets in the spec loop (refining or critique) at once, per product; the scheduler adds none at 0.</summary>
    public int WipRefining { get; init; }
}

public sealed class LoopsConfig
{
    public int OutputRetries { get; init; } = 1;
}
