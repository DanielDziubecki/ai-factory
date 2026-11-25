using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Factory.Core.Risk;

public sealed record PathRule(string Glob, RiskTier Tier, string? Reason);

public sealed record SizeRule(int? MaxChangedLines, RiskTier Tier, string? Reason);

public sealed record RiskRules(
    RiskTier DefaultTier,
    IReadOnlyList<PathRule> PathRules,
    IReadOnlyList<SizeRule> SizeRules,
    int? DeletedFilesMediumThreshold,
    RiskTier NewDependencyTier)
{
    public static RiskRules Load(string yamlPath) => Parse(File.ReadAllText(yamlPath));

    public static RiskRules Parse(string yaml)
    {
        var dto = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .Build()
            .Deserialize<RulesDto>(yaml) ?? throw new FormatException("Empty risk rules file.");

        return new RiskRules(
            RiskTierExtensions.Parse(dto.DefaultTier ?? "medium"),
            (dto.PathRules ?? []).Select(r => new PathRule(
                r.Glob ?? throw new FormatException("Path rule without glob."),
                RiskTierExtensions.Parse(r.Tier ?? throw new FormatException($"Rule '{r.Glob}' has no tier.")),
                r.Reason)).ToList(),
            (dto.SizeRules ?? []).Select(r => new SizeRule(
                r.MaxChangedLines,
                RiskTierExtensions.Parse(r.Tier ?? throw new FormatException("Size rule without tier.")),
                r.Reason)).ToList(),
            dto.OtherRules?.DeletedFilesMediumThreshold,
            RiskTierExtensions.Parse(dto.OtherRules?.NewDependencyTier ?? "high"));
    }

    // YAML DTOs (mutable for the deserializer)
    private sealed class RulesDto
    {
        public string? DefaultTier { get; set; }
        public List<PathRuleDto>? PathRules { get; set; }
        public List<SizeRuleDto>? SizeRules { get; set; }
        public OtherRulesDto? OtherRules { get; set; }
    }

    private sealed class PathRuleDto
    {
        public string? Glob { get; set; }
        public string? Tier { get; set; }
        public string? Reason { get; set; }
    }

    private sealed class SizeRuleDto
    {
        public int? MaxChangedLines { get; set; }
        public string? Tier { get; set; }
        public string? Reason { get; set; }
    }

    private sealed class OtherRulesDto
    {
        public int? DeletedFilesMediumThreshold { get; set; }
        public string? NewDependencyTier { get; set; }
    }
}
