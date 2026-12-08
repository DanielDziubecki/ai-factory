using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Factory.Core.Attention;

/// <summary>
/// The parts of factory/config/attention.yml the executor uses (ADR-012, ADR-024): how to reach
/// Jev, its questions and the thresholds below which an answer counts as needing Daniel. Loading
/// fails closed: a missing endpoint, model, question or threshold throws instead of defaulting.
/// </summary>
public sealed class AttentionConfig
{
    public JevConfig Jev { get; init; } = new();
    public string CommonInstructions { get; init; } = "";
    public Dictionary<string, Dictionary<string, JevQuestion>> Questions { get; init; } = [];
    public ThresholdsConfig Thresholds { get; init; } = new();

    public static AttentionConfig Load(string path) => Parse(File.ReadAllText(path));

    public static AttentionConfig Parse(string yaml)
    {
        AttentionConfig? config;
        try
        {
            config = new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .IgnoreUnmatchedProperties()   // the merge gate's sections are read elsewhere
                .Build()
                .Deserialize<AttentionConfig>(yaml);
        }
        catch (YamlException ex)
        {
            throw new FormatException($"attention.yml: {ex.Message}", ex);
        }

        config ??= new AttentionConfig();
        if (!Uri.TryCreate(config.Jev.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
        {
            throw new FormatException("attention.yml: jev.endpoint must be an https URL");
        }

        if (string.IsNullOrWhiteSpace(config.Jev.Model) || config.Jev.Model.StartsWith('~'))
        {
            throw new FormatException("attention.yml: jev.model must be a pinned model, never an alias like ~typesafe/jev-latest");
        }

        if (config.Jev.TimeoutSeconds is <= 0 or > 120)
        {
            throw new FormatException("attention.yml: jev.timeout_seconds must be between 1 and 120");
        }

        if (config.Jev.MaxStateChars <= 0)
        {
            throw new FormatException("attention.yml: jev.max_state_chars must be positive");
        }

        if (config.Thresholds.InjectionMax is <= 0 or >= 0.5)
        {
            throw new FormatException("attention.yml: thresholds.injection_max must be above 0 and below 0.5");
        }

        if (config.Thresholds.InjectionMinConfidence is <= 0 or > 1)
        {
            throw new FormatException("attention.yml: thresholds.injection_min_confidence must be above 0 and at most 1");
        }

        return config;
    }

    /// <summary>A question from <c>questions.&lt;group&gt;.&lt;key&gt;</c>, or a FormatException naming what's missing.</summary>
    public JevQuestion Question(string group, string key) =>
        Questions.TryGetValue(group, out var g) && g.TryGetValue(key, out var q) && !string.IsNullOrWhiteSpace(q.Type)
            ? q
            : throw new FormatException($"attention.yml: no questions.{group}.{key}");
}

public sealed class JevConfig
{
    public string Endpoint { get; init; } = "";
    public string Model { get; init; } = "";
    public ProviderRouting Provider { get; init; } = new();
    public int TimeoutSeconds { get; init; }

    /// <summary>The most text one question sends; a longer state is not sent, and the gate fails closed.</summary>
    public int MaxStateChars { get; init; }
}

/// <summary>OpenRouter's provider routing: zero data retention and no fallback to another provider (ADR-012).</summary>
public sealed class ProviderRouting
{
    public bool Zdr { get; init; } = true;
    public string DataCollection { get; init; } = "deny";
    public bool AllowFallbacks { get; init; }
}

/// <summary>One typed question (`noul`, `choice`, …): what to decide and what each answer means.</summary>
public sealed class JevQuestion
{
    public string Type { get; init; } = "";
    public string Instructions { get; init; } = "";
    public Dictionary<string, string> Criteria { get; init; } = [];

    /// <summary>For a `choice` the gate asks: the option that means an injection (ADR-024).</summary>
    public string Suspect { get; init; } = "";
}

public sealed class ThresholdsConfig
{
    public double MinConfidence { get; init; }
    public double NoAttentionMinProbability { get; init; }
    public double WeakensBrakeMax { get; init; }

    /// <summary>The highest probability of an injection at which a stage still runs (ADR-024).</summary>
    public double InjectionMax { get; init; }

    /// <summary>
    /// The lowest confidence, when Jev gives one, at which the gate lets a stage run (ADR-025). Its own,
    /// not `min_confidence`: for a two-option choice Jev's confidence is 1 - 2p, so it must match
    /// `injection_max` or it silently becomes the stricter threshold.
    /// </summary>
    public double InjectionMinConfidence { get; init; }
}
