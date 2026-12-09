using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Factory.Core.Stages;

/// <summary>factory/config/models.yml: the harness, the providers and which role uses which.</summary>
public sealed class ModelsConfig
{
    public HarnessConfig Harness { get; init; } = new();
    public Dictionary<string, ProviderConfig> Providers { get; init; } = [];
    public Dictionary<string, RoleConfig> Roles { get; init; } = [];

    /// <summary>Tool sets in Pi's tool names, by the name a role gives in `tools:`.</summary>
    public Dictionary<string, List<string>> Tools { get; init; } = [];

    public WorkspaceConfig Workspace { get; init; } = new();

    public static ModelsConfig Load(string path) => Parse(File.ReadAllText(path));

    public static ModelsConfig Parse(string yaml)
    {
        var config = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build()
            .Deserialize<ModelsConfig>(yaml) ?? throw new FormatException("models.yml is empty");
        foreach (var (name, role) in config.Roles)
        {
            if (!config.Providers.ContainsKey(role.Provider))
            {
                throw new FormatException($"models.yml: role {name} uses unknown provider '{role.Provider}'");
            }

            if (role.Tools is { } set && (!config.Tools.TryGetValue(set, out var tools) || tools.Count == 0))
            {
                throw new FormatException($"models.yml: role {name} uses tool set '{set}', which isn't in `tools`");
            }

            if (!RoleConfig.Inputs.Contains(role.Input))
            {
                throw new FormatException($"models.yml: role {name} has unknown input '{role.Input}' ({string.Join(", ", RoleConfig.Inputs)})");
            }

            // a reviewer reads; it never writes, runs commands or pushes (ADR-030)
            if (role.Input == RoleConfig.PrInput && role.Tools is { } reviewSet
                && config.Tools[reviewSet].FirstOrDefault(t => !RoleConfig.ReadOnlyTools.Contains(t)) is { } writer)
            {
                throw new FormatException($"models.yml: role {name} reviews a PR (input: pr), so its tools must be read-only ({string.Join(", ", RoleConfig.ReadOnlyTools)}), not '{writer}'");
            }
        }

        foreach (var (name, provider) in config.Providers)
        {
            // Pi gets its arguments without a shell, so "~" or a relative path would never resolve
            var relative = provider.Extensions.FirstOrDefault(e => !e.StartsWith('/'));
            if (relative is not null)
            {
                throw new FormatException($"models.yml: provider {name} has extension '{relative}'; use an absolute path inside the sandbox");
            }
        }

        return config;
    }

    /// <summary>The role, its provider, and the model as Pi names it (provider/model).</summary>
    public (RoleConfig Role, ProviderConfig Provider, string Model) Resolve(string roleName)
    {
        if (!Roles.TryGetValue(roleName, out var role))
        {
            throw new ArgumentException($"unknown role '{roleName}' (known: {string.Join(", ", Roles.Keys.Order(StringComparer.Ordinal))})");
        }

        var provider = Providers[role.Provider];
        if (string.IsNullOrWhiteSpace(provider.Model))
        {
            throw new FormatException($"models.yml: provider {role.Provider} has no model");
        }

        return (role, provider, $"{provider.Provider}/{provider.Model}");
    }
}

public sealed class HarnessConfig
{
    public string Cli { get; init; } = "pi";
    public List<string> Headless { get; init; } = [];
    public List<string> Isolation { get; init; } = [];
    public string NoToolsFlag { get; init; } = "--no-tools";

    /// <summary>Enables exactly the tools listed after it, comma-separated (Pi docs, cli.md).</summary>
    public string ToolsFlag { get; init; } = "--tools";

    /// <summary>Loads one extension file explicitly; still works with `--no-extensions` (Pi 1.8.0).</summary>
    public string ExtensionFlag { get; init; } = "--extension";
}

public sealed class ProviderConfig
{
    public string Provider { get; init; } = "";
    public string? Model { get; init; }

    /// <summary>
    /// Extension files Pi must load for this provider, as absolute paths inside the sandbox. The
    /// isolation flags switch extension discovery off, so a provider that comes from an extension
    /// (claude-code) exists in a stage run only if its file is passed explicitly (ADR-018).
    /// </summary>
    public List<string> Extensions { get; init; } = [];
}

public sealed class RoleConfig
{
    public string Provider { get; init; } = "";
    public string Prompt { get; init; } = "";
    public string? Schema { get; init; }
    public string Budget { get; init; } = "";

    public const string PlanInput = "plan";
    public const string IssueInput = "issue";

    /// <summary>The issue and its open PR by the factory: the PR's diff and comments, and a worktree at its head (ADR-030).</summary>
    public const string PrInput = "pr";

    public static readonly IReadOnlyList<string> Inputs = [PlanInput, IssueInput, PrInput];

    /// <summary>Pi's tools that read and change nothing: the only ones a PR's reviewer may have.</summary>
    public static readonly IReadOnlySet<string> ReadOnlyTools = new HashSet<string>(StringComparer.Ordinal) { "read", "grep", "find", "ls" };

    /// <summary>`plan`, `issue` or `pr`: what the stage reads.</summary>
    public string Input { get; init; } = IssueInput;

    /// <summary>The stage works on one issue: `issue`, or `pr` (the issue and its PR).</summary>
    public bool ReadsIssue => Input is IssueInput or PrInput;

    /// <summary>`factory tick` runs this role on every issue in a status it moves from (ADR-023); off unless set.</summary>
    public bool Tick { get; init; }

    /// <summary>The role's tool set (a key of `tools`); none when null, so Pi runs with `--no-tools`.</summary>
    public string? Tools { get; init; }
}

/// <summary>
/// How the executor checks a developer's work before it leaves the sandbox (ADR-026): paths a
/// change may never touch, and the product's check command, run in the worktree.
/// </summary>
public sealed class WorkspaceConfig
{
    public List<string> ProtectedPaths { get; init; } = [];
    public List<string> Check { get; init; } = [];

    /// <summary>This config, or a FormatException: a stage that changes code never runs without both (fail closed).</summary>
    public WorkspaceConfig Required() =>
        ProtectedPaths.Count > 0 && Check.Count > 0
            ? this
            : throw new FormatException("models.yml: workspace needs protected_paths and a check command (ADR-026)");
}
