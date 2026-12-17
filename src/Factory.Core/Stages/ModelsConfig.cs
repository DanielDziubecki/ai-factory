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

    /// <summary>models.yml, with every role's skills checked against factory/skills next to the config folder.</summary>
    public static ModelsConfig Load(string path) =>
        Parse(File.ReadAllText(path), Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "..", "skills"));

    /// <summary>
    /// The config, checked: a role's provider and tool set exist, and its skills are well formed
    /// (ADR-028). With <paramref name="skillsDir"/>, each skill's file must exist there and carry its
    /// provenance header, so a stage never starts with a skill it can't read.
    /// </summary>
    public static ModelsConfig Parse(string yaml, string? skillsDir = null)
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

            SkillLibrary.Check(name, role.Skills, skillsDir);

            if (!RoleConfig.Inputs.Contains(role.Input))
            {
                throw new FormatException($"models.yml: role {name} has unknown input '{role.Input}' ({string.Join(", ", RoleConfig.Inputs)})");
            }

            if (role.TickMax is { } max && (max < 1 || !role.Tick || role.Input == RoleConfig.PlanInput))
            {
                throw new FormatException($"models.yml: role {name} has tick_max {max}; it needs `tick: true`, an issue or pr input and a value of at least 1");
            }

            // a reviewer reads; it never writes, runs commands or pushes (ADR-030)
            if (role.Input == RoleConfig.PrInput && role.Tools is { } reviewSet
                && config.Tools[reviewSet].FirstOrDefault(t => !RoleConfig.ReadOnlyTools.Contains(t)) is { } writer)
            {
                throw new FormatException($"models.yml: role {name} reviews a PR (input: pr), so its tools must be read-only ({string.Join(", ", RoleConfig.ReadOnlyTools)}), not '{writer}'");
            }

            // factory-ops reads the factory's repo and writes nothing; only `factory ops` runs it, never the tick (ADR-057)
            if (role.Input == RoleConfig.FrictionInput && (role.Tick || role.Tools is not { } opsSet || !config.Tools[opsSet].All(RoleConfig.ReadOnlyTools.Contains)))
            {
                throw new FormatException($"models.yml: role {name} reads a friction issue (input: friction), so it needs read-only tools ({string.Join(", ", RoleConfig.ReadOnlyTools)}) and no `tick`");
            }

            // a plan stage has no checkout for tools to work in (ADR-042)
            if (role.Input == RoleConfig.PlanInput && role.Tools is not null)
            {
                throw new FormatException($"models.yml: role {name} reads the product plan (input: plan), which has no checkout for tools; remove `tools`");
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

    /// <summary>
    /// Where the role's model works, from its input and tool set alone, so the executor names no
    /// role: without tools, nowhere; a PR's reviewer, at the PR's head (ADR-030); an issue role whose
    /// tools only read, in a detached checkout of main (ADR-042); an issue role with any tool that
    /// writes or runs a command, in a worktree on its own branch, with every check (ADR-026).
    /// </summary>
    public StageWorkspace WorkspaceOf(RoleConfig role)
    {
        ArgumentNullException.ThrowIfNull(role);
        if (role.Tools is not { } set)
        {
            return StageWorkspace.None;
        }

        return role.Input switch
        {
            RoleConfig.PrInput => StageWorkspace.PullRequestHead,
            RoleConfig.IssueInput => Tools[set].All(RoleConfig.ReadOnlyTools.Contains) ? StageWorkspace.MainCheckout : StageWorkspace.Development,
            RoleConfig.FrictionInput => StageWorkspace.MainCheckout,
            _ => throw new FormatException($"models.yml: a role with input '{role.Input}' has no workspace for its tools"),
        };
    }
}

/// <summary>Where a stage's model works inside the product's sandbox (<see cref="ModelsConfig.WorkspaceOf"/>).</summary>
public enum StageWorkspace
{
    /// <summary>No tools, so no files: the model reads only its prompt.</summary>
    None,

    /// <summary>A detached worktree at origin/main, read with read-only tools (ADR-042).</summary>
    MainCheckout,

    /// <summary>A detached worktree at the factory PR's head, read with read-only tools (ADR-030).</summary>
    PullRequestHead,

    /// <summary>A worktree on the issue's branch from main, where the model commits; the executor checks and pushes (ADR-026).</summary>
    Development,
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

    /// <summary>A friction issue the judge filed in the factory's own repo, its evidence, and a checkout of that repo's main (factory-ops, ADR-057).</summary>
    public const string FrictionInput = "friction";

    public static readonly IReadOnlyList<string> Inputs = [PlanInput, IssueInput, PrInput, FrictionInput];

    /// <summary>Pi's tools that read and change nothing: the only ones a PR's reviewer may have.</summary>
    public static readonly IReadOnlySet<string> ReadOnlyTools = new HashSet<string>(StringComparer.Ordinal) { "read", "grep", "find", "ls" };

    /// <summary>`plan`, `issue`, `pr` or `friction`: what the stage reads.</summary>
    public string Input { get; init; } = IssueInput;

    /// <summary>The stage works on one issue: `issue`, or `pr` (the issue and its PR).</summary>
    public bool ReadsIssue => Input is IssueInput or PrInput;

    /// <summary>`factory tick` runs this role on every issue in a status it moves from (ADR-023); off unless set.</summary>
    public bool Tick { get; init; }

    /// <summary>
    /// How many runs of this role one tick may start (ADR-032); no limit when null. A long role (the
    /// developer: up to an hour per attempt) gets 1, and the tick runs it after every unlimited role.
    /// </summary>
    public int? TickMax { get; init; }

    /// <summary>The role's tool set (a key of `tools`); none when null, so Pi runs with `--no-tools`.</summary>
    public string? Tools { get; init; }

    /// <summary>Skills the executor puts into this role's prompt, in this order (ADR-028); none when empty.</summary>
    public List<SkillConfig> Skills { get; init; } = [];

    /// <summary>The names of the skills this run gets, in config order, from facts known before it starts.</summary>
    public IReadOnlyList<string> SkillsFor(IReadOnlyCollection<string> labels) =>
        [.. Skills.Where(s => s.Applies(labels)).Select(s => s.Name)];
}

/// <summary>
/// One skill of a role: a file in factory/skills, and an optional condition on facts the executor
/// knows before the run. <c>when: {label: "type:bug"}</c>: only when the issue has exactly that label.
/// </summary>
public sealed class SkillConfig
{
    /// <summary>The condition keys the executor knows; any other key fails at load.</summary>
    public static readonly IReadOnlySet<string> ConditionKeys = new HashSet<string>(StringComparer.Ordinal) { "label" };

    public string Name { get; init; } = "";
    public Dictionary<string, string>? When { get; init; }

    public bool Applies(IReadOnlyCollection<string> labels) =>
        When is null || (When.TryGetValue("label", out var label) && labels.Contains(label, StringComparer.Ordinal));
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
