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
    public AttentionLabels Labels { get; init; } = new();
    public AutoMergeConfig AutoMerge { get; init; } = new();

    public static AttentionConfig Load(string path) => Parse(File.ReadAllText(path));

    public static AttentionConfig Parse(string yaml)
    {
        AttentionConfig? config;
        try
        {
            config = new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .IgnoreUnmatchedProperties()   // `fail_closed` documents the order the code keeps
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

        AutoMergeConfig.Check(config);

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

    /// <summary>Required by the config check; the merge gate no longer holds on it, it reads a long diff in up to 5 parts of <see cref="MaxStateChars"/> (ADR-156).</summary>
    public int MaxDiffChars { get; init; }

    /// <summary>The checks that must have passed before a diff leaves the VPS for Jev (the secret scan, ADR-012).</summary>
    public List<string> SendAfterChecks { get; init; } = [];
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
    /// <summary>ADR-055: the highest probability Jev gives `needs_human` at which a PR still merges without Daniel.</summary>
    public double NeedsHumanMax { get; init; }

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

/// <summary>The labels Jev's answers become (ADR-012).</summary>
public sealed class AttentionLabels
{
    public string NeedsHuman { get; init; } = "";
    public string Fyi { get; init; } = "";
}

/// <summary>
/// attention.yml <c>auto_merge</c> (ADR-013, ADR-035): whether, and for which products, a PR may
/// merge without Daniel. <c>requires</c> states the gate's conditions so a reader sees them next to
/// the switch; the code enforces them whatever the file says, and loading fails if the file asks
/// for less (a high tier, a fork, red checks, no review, an answer Jev may want Daniel for). It
/// may ask for more: <c>risk_tier: [low]</c> keeps medium PRs for Daniel.
/// </summary>
public sealed class AutoMergeConfig
{
    public static readonly IReadOnlySet<string> Methods = new HashSet<string>(StringComparer.Ordinal) { "squash", "merge", "rebase" };

    /// <summary>The kill switch for every product: off, nothing merges without Daniel.</summary>
    public bool Enabled { get; init; }

    /// <summary>The products whose PRs may merge without Daniel, each added on purpose; none by default.</summary>
    public List<string> Products { get; init; } = [];

    /// <summary>The factory's own repository: never merged this way, whatever a product registration says.</summary>
    public string FactoryRepo { get; init; } = "";

    /// <summary>`gh pr merge --squash|--merge|--rebase`, always with `--match-head-commit`.</summary>
    public string Method { get; init; } = "";

    public string AnswerKey { get; init; } = "";
    public int PassK { get; init; }
    public AutoMergeRequires Requires { get; init; } = new();

    /// <summary>Whether the gate may merge this product's PRs: the switch is on and the product is listed.</summary>
    public bool EnabledFor(string product) => Enabled && Products.Contains(product, StringComparer.Ordinal);

    /// <summary>Whether owner/name is the factory's own repository. GitHub names ignore case.</summary>
    public bool IsFactoryRepo(string repo) => string.Equals(FactoryRepo, repo, StringComparison.OrdinalIgnoreCase);

    internal static void Check(AttentionConfig config)
    {
        var a = config.AutoMerge;
        if (!a.FactoryRepo.Contains('/', StringComparison.Ordinal))
        {
            throw new FormatException("attention.yml: auto_merge.factory_repo must name the factory's repository (owner/name)");
        }

        if (!Methods.Contains(a.Method))
        {
            throw new FormatException("attention.yml: auto_merge.method must be squash, merge or rebase");
        }

        if (a.PassK is < 1 or > 10 || string.IsNullOrWhiteSpace(a.AnswerKey))
        {
            throw new FormatException("attention.yml: auto_merge needs an answer_key and a pass_k from 1 to 10");
        }

        var r = a.Requires;
        var weaker = r.HeadRepo != "same" ? "head_repo must be same (never a fork)"
            : r.RiskTier.Count == 0 || r.RiskTier.Any(t => t is not ("low" or "medium")) ? "risk_tier may hold only low and medium"
            : r.RequiredChecks != "passed" ? "required_checks must be passed"
            : r.CrossModelReview != "approved" ? "cross_model_review must be approved"
            : r.JevAttention != "not_needs_human" ? "jev_attention must be not_needs_human"
            : null;
        if (weaker is not null)
        {
            throw new FormatException($"attention.yml: auto_merge.requires asks for less than ADR-013: {weaker}");
        }

        // the merge gate reads these, in a dry run too: any of them missing fails closed at load
        var t = config.Thresholds;
        var missing = config.Jev.MaxDiffChars <= 0 ? "jev.max_diff_chars"
            : config.Jev.SendAfterChecks.Count == 0 ? "jev.send_after_checks"
            : t.NeedsHumanMax is <= 0 or > 0.25 ? "thresholds.needs_human_max (above 0, at most 0.25)"
            : t.WeakensBrakeMax is <= 0 or >= 0.5 ? "thresholds.weakens_brake_max"
            : string.IsNullOrWhiteSpace(config.Labels.NeedsHuman) ? "labels.needs_human"
            : null;
        if (missing is not null)
        {
            throw new FormatException($"attention.yml: auto_merge needs {missing}");
        }
    }
}

/// <summary>The conditions ADR-013 lists, as attention.yml states them.</summary>
public sealed class AutoMergeRequires
{
    public string HeadRepo { get; init; } = "";
    public List<string> RiskTier { get; init; } = [];
    public string RequiredChecks { get; init; } = "";
    public string CrossModelReview { get; init; } = "";
    public string JevAttention { get; init; } = "";
}
