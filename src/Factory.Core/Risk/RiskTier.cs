namespace Factory.Core.Risk;

/// <summary>Ordered risk tiers. Numeric order is the severity order.</summary>
public enum RiskTier
{
    Low = 0,
    Medium = 1,
    High = 2,
}

public static class RiskTierExtensions
{
    public static RiskTier Parse(string value) => value?.Trim().ToUpperInvariant() switch
    {
        "LOW" => RiskTier.Low,
        "MEDIUM" => RiskTier.Medium,
        "HIGH" => RiskTier.High,
        _ => throw new FormatException($"Unknown risk tier '{value}'. Expected low, medium or high."),
    };

    public static string ToLabel(this RiskTier tier) => tier switch
    {
        RiskTier.Low => "low",
        RiskTier.Medium => "medium",
        RiskTier.High => "high",
        _ => throw new ArgumentOutOfRangeException(nameof(tier)),
    };

    public static RiskTier Max(RiskTier a, RiskTier b) => a >= b ? a : b;
}
