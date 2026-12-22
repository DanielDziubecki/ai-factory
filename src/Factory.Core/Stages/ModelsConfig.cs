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

    /// <summary>MCP servers a role may name in `mcp:` (ADR-063), by name; Pi loads none for any other role.</summary>
    public Dictionary<string, McpServerConfig> McpServers { get; init; } = [];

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

            // ADR-107: a pool names known providers once, its first choice among them
            if (role.Pool.Count > 0 && (!role.Pool.Contains(role.Provider) || role.Pool.Any(p => !config.Providers.ContainsKey(p))
                || role.Pool.Count != role.Pool.Distinct(StringComparer.Ordinal).Count()))
            {
                throw new FormatException($"models.yml: role {name}'s pool must name known providers once each, its provider '{role.Provider}' among them");
            }

            if (role.Tools is { } set && (!config.Tools.TryGetValue(set, out var tools) || tools.Count == 0))
            {
                throw new FormatException($"models.yml: role {name} uses tool set '{set}', which isn't in `tools`");
            }

            if (role.Thinking is { } level && !RoleConfig.ThinkingLevels.Contains(level))
            {
                throw new FormatException($"models.yml: role {name} has unknown thinking '{level}' ({string.Join(", ", RoleConfig.ThinkingLevels)})");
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

            // ADR-137: the author's provider may judge its work only on another model than any role runs there with tools that write
            foreach (var (author, model) in role.AuthorModel)
            {
                if (!config.Providers.TryGetValue(author, out var own) || string.IsNullOrWhiteSpace(model))
                {
                    throw new FormatException($"models.yml: role {name} has author_model for '{author}', which must be a known provider with a model");
                }

                if (model == own.Model || config.Roles.Values.Any(r => r.Provider == author && r.Model == model
                    && r.Tools is { } set && config.Tools.TryGetValue(set, out var tools) && !tools.All(RoleConfig.ReadOnlyTools.Contains)))
                {
                    throw new FormatException($"models.yml: role {name} has author_model '{model}' for {author}, the model that writes the work there; name another one");
                }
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

            // the idea chat reads the product and writes nothing; only `factory ui` runs it, never the tick (ADR-064)
            if (role.Input == RoleConfig.DraftInput && (role.Tick || role.Tools is not { } draftSet || !config.Tools[draftSet].All(RoleConfig.ReadOnlyTools.Contains)))
            {
                throw new FormatException($"models.yml: role {name} drafts an idea (input: draft), so it needs read-only tools ({string.Join(", ", RoleConfig.ReadOnlyTools)}) and no `tick`");
            }

            // the inbox reads the waits the panel assembles and writes nothing; it has no checkout (ADR-080)
            if (role.Input == RoleConfig.InboxInput && (role.Tick || role.Tools is not null || role.Mcp.Count > 0))
            {
                throw new FormatException($"models.yml: role {name} reads the inbox (input: inbox), so it has no tools and no `tick`");
            }

            // ADR-063: an MCP server is web content for one role's design work, never a writer's or a reviewer's
            if (role.Mcp.Count > 0)
            {
                if (role.Workspace != RoleConfig.DesignWorkspace)
                {
                    throw new FormatException($"models.yml: role {name} names MCP servers; only a role with `workspace: {RoleConfig.DesignWorkspace}` may (ADR-063)");
                }

                if (role.Mcp.FirstOrDefault(m => !config.McpServers.ContainsKey(m)) is { } unknown)
                {
                    throw new FormatException($"models.yml: role {name} names MCP server '{unknown}', which isn't in `mcp_servers`");
                }
            }

            if (role.Workspace is { } workspace)
            {
                if (workspace != RoleConfig.DesignWorkspace || role.Input != RoleConfig.IssueInput || role.Tools is null)
                {
                    throw new FormatException($"models.yml: role {name} has workspace '{workspace}'; the only one is `{RoleConfig.DesignWorkspace}`, for an issue role with tools");
                }

                // the designer writes its mockup; it never runs a command (ADR-063)
                if (config.Tools[role.Tools].FirstOrDefault(t => !RoleConfig.DesignTools.Contains(t)) is { } tool)
                {
                    throw new FormatException($"models.yml: role {name} designs, so its tools may only read and write files ({string.Join(", ", RoleConfig.DesignTools)}), not '{tool}'");
                }
            }

            // a plan stage has no checkout for tools to work in (ADR-042)
            if (role.Input == RoleConfig.PlanInput && role.Tools is not null)
            {
                throw new FormatException($"models.yml: role {name} reads the product plan (input: plan), which has no checkout for tools; remove `tools`");
            }
        }

        foreach (var (name, server) in config.McpServers)
        {
            server.Check(name);
        }

        foreach (var (name, provider) in config.Providers)
        {
            // Pi gets its arguments without a shell, so "~" or a relative path would never resolve
            var relative = provider.Extensions.FirstOrDefault(e => !e.StartsWith('/'));
            if (relative is not null)
            {
                throw new FormatException($"models.yml: provider {name} has extension '{relative}'; use an absolute path inside the sandbox");
            }

            foreach (var fallback in provider.Fallback)
            {
                if (fallback == name || !config.Providers.TryGetValue(fallback, out var other) || other.Fallback.Count > 0)
                {
                    throw new FormatException($"models.yml: provider {name} falls back to '{fallback}', which must be another provider without a fallback of its own");
                }
            }

            if (provider.Share <= 0)
            {
                throw new FormatException($"models.yml: provider {name} has share {provider.Share}; it must be above 0");
            }

            if (provider.Fallback.Count != provider.Fallback.Distinct(StringComparer.Ordinal).Count())
            {
                throw new FormatException($"models.yml: provider {name} names a fallback twice");
            }
        }

        return config;
    }

    /// <summary>Pi's names of the MCP tools the role may call (`mcp__server__tool`), in config order; none without `mcp:`.</summary>
    public IReadOnlyList<string> McpToolsOf(RoleConfig role)
    {
        ArgumentNullException.ThrowIfNull(role);
        return [.. role.Mcp.SelectMany(s => McpServers[s].Tools.Select(t => McpServerConfig.ToolName(s, t)))];
    }

    /// <summary>The role, its provider, and the model as Pi names it (provider/model).</summary>
    public (RoleConfig Role, ProviderConfig Provider, string Model) Resolve(string roleName, string? chosen = null)
    {
        if (!Roles.TryGetValue(roleName, out var role))
        {
            throw new ArgumentException($"unknown role '{roleName}' (known: {string.Join(", ", Roles.Keys.Order(StringComparer.Ordinal))})");
        }

        // ADR-107: a provider picked from the pool runs its own model; the role's model belongs to the role's provider
        var name = chosen ?? role.Provider;
        var provider = Providers[name];
        var model = name == role.Provider ? role.Model ?? provider.Model : provider.Model;
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new FormatException($"models.yml: role {roleName} has no model, nor has provider {role.Provider}");
        }

        return (role, provider, $"{provider.Provider}/{model}");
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

        if (role.Workspace == RoleConfig.DesignWorkspace)
        {
            return StageWorkspace.Design;
        }

        return role.Input switch
        {
            RoleConfig.PrInput => StageWorkspace.PullRequestHead,
            RoleConfig.IssueInput => Tools[set].All(RoleConfig.ReadOnlyTools.Contains) ? StageWorkspace.MainCheckout : StageWorkspace.Development,
            RoleConfig.FrictionInput => StageWorkspace.MainCheckout,
            RoleConfig.DraftInput => StageWorkspace.MainCheckout,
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

    /// <summary>A worktree on the issue's design branch from main, where the model writes a mockup; the executor adds the rest, commits and pushes (ADR-063).</summary>
    Design,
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

    /// <summary>Pi's built-in MCP support, loaded with the extension flag for a role with `mcp:` (ADR-063).</summary>
    public string McpExtension { get; init; } = "builtin:mcp";

    /// <summary>Switches Pi's MCP support off; every role without `mcp:` runs with it (ADR-063).</summary>
    public string NoMcpFlag { get; init; } = "--no-mcp";

    /// <summary>Ignores the trust-gated project files of the checkout (its `.pi/`), for a role with `mcp:` (ADR-063).</summary>
    public string NoApproveFlag { get; init; } = "--no-approve";

    /// <summary>Sets the model's thinking level, for a role with `thinking:` (ADR-142).</summary>
    public string ThinkingFlag { get; init; } = "--thinking";
}

public sealed class ProviderConfig
{
    public string Provider { get; init; } = "";
    public string? Model { get; init; }

    /// <summary>Its relative capacity for a role pool (ADR-107): 2 takes twice the work of 1 before the next provider goes first.</summary>
    public double Share { get; init; } = 1;

    /// <summary>
    /// Other providers in models.yml a run switches to, in this order, when this one answers with its usage or
    /// rate limit (ADR-085, ADR-100): one the sandbox doesn't list (no login) is skipped, and one that hits its
    /// limit too hands on to the next. The run is recorded with `fallback_from`; a review approval on the author's
    /// own family never merges by itself. Empty: the run fails and the tick waits (ADR-038).
    /// </summary>
    public List<string> Fallback { get; init; } = [];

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

    /// <summary>
    /// Providers the role may run on, chosen per run by load (ADR-107): the least loaded against its share goes first,
    /// and one the sandbox doesn't list is skipped. Empty: always <see cref="Provider"/>. A role whose input is a PR
    /// never picks the provider its author ran on.
    /// </summary>
    public List<string> Pool { get; init; } = [];

    /// <summary>
    /// For a role that judges work (ADR-137): the model it runs on when the provider that wrote the work is all that
    /// is left, by that provider's name in models.yml. It comes after every other provider hit its limit, and never is
    /// the model the author ran on, so its approval counts. A provider without an entry runs its own model as a
    /// fallback, whose approval doesn't count (ADR-085).
    /// </summary>
    public Dictionary<string, string> AuthorModel { get; init; } = [];

    /// <summary>
    /// The model for this role, as `pi --list-models` lists it under the provider; null: the provider's own model.
    /// Light roles run on a smaller model to spare the subscription's limit (ADR-101). A fallback runs on the
    /// fallback provider's own model.
    /// </summary>
    public string? Model { get; init; }

    /// <summary>
    /// How much the role's model thinks: one of <see cref="ThinkingLevels"/>, passed as `--thinking` (ADR-142);
    /// null: Pi's own default. It holds on whichever provider the run ends up.
    /// </summary>
    public string? Thinking { get; set; }

    /// <summary>The levels Pi's `--thinking` takes (Pi 1.10.0 `--help`).</summary>
    public static readonly IReadOnlyList<string> ThinkingLevels = ["off", "minimal", "low", "medium", "high", "xhigh", "max"];

    public string Prompt { get; init; } = "";
    public string? Schema { get; init; }
    public string Budget { get; init; } = "";

    public const string PlanInput = "plan";
    public const string IssueInput = "issue";

    /// <summary>The issue and its open PR by the factory: the PR's diff and comments, and a worktree at its head (ADR-030).</summary>
    public const string PrInput = "pr";

    /// <summary>A friction issue the judge filed in the factory's own repo, its evidence, and a checkout of that repo's main (factory-ops, ADR-057).</summary>
    public const string FrictionInput = "friction";

    /// <summary>No issue: a conversation about a new idea for the product, and a checkout of its main (the idea chat, ADR-064).</summary>
    public const string DraftInput = "draft";

    /// <summary>No issue: every wait for Daniel across the products, read by the panel's inbox (ADR-080). No tools.</summary>
    public const string InboxInput = "inbox";

    public static readonly IReadOnlyList<string> Inputs = [PlanInput, IssueInput, PrInput, FrictionInput, DraftInput, InboxInput];

    /// <summary>Pi's tools that read and change nothing: the only ones a PR's reviewer may have.</summary>
    public static readonly IReadOnlySet<string> ReadOnlyTools = new HashSet<string>(StringComparer.Ordinal) { "read", "grep", "find", "ls" };

    /// <summary>`plan`, `issue`, `pr`, `friction` or `draft`: what the stage reads.</summary>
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

    /// <summary>The workspace's kind when the input and tools don't decide it: only `design` (ADR-063).</summary>
    public string? Workspace { get; init; }

    public const string DesignWorkspace = "design";

    /// <summary>Pi's tools a designing role may have: it reads and writes files, and runs nothing.</summary>
    public static readonly IReadOnlySet<string> DesignTools = new HashSet<string>(StringComparer.Ordinal) { "read", "grep", "find", "ls", "write", "edit" };

    /// <summary>MCP servers (keys of `mcp_servers`) Pi connects for this role; none when empty (ADR-063).</summary>
    public List<string> Mcp { get; init; } = [];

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

    /// <summary>
    /// The command the executor runs on a developer's work before the push. The whole check, unless the product names a
    /// shorter one and the merge gate covers it: only then does nothing merge before CI ran the whole check on the PR, and
    /// a red run goes back to the developer by itself (ADR-153).
    /// </summary>
    public IReadOnlyList<string> CheckFor(ProductRegistration product, bool mergeGate)
    {
        ArgumentNullException.ThrowIfNull(product);
        return mergeGate && product.CheckBeforeCi.Count > 0 ? product.CheckBeforeCi : Check;
    }
}

/// <summary>
/// One MCP server a designing role may use (ADR-063): a stdio command inside the sandbox, its
/// environment, and the only tools of it the model gets. The executor writes it into the agent's
/// Pi `mcp.json` before each run of such a role; every other role runs with MCP off.
/// </summary>
public sealed partial class McpServerConfig
{
    public string Command { get; init; } = "";
    public List<string> Args { get; init; } = [];
    public Dictionary<string, string> Env { get; init; } = [];
    public string Description { get; init; } = "";

    /// <summary>The server's tools the model may call, by the server's own names; Pi hides the rest.</summary>
    public List<string> Tools { get; init; } = [];

    /// <summary>Folders the executor empties before each run: absolute paths under the agent's cache folder (a server's cached web content).</summary>
    public List<string> Fresh { get; init; } = [];

    public const string CacheRoot = "/home/agent/.cache/";

    /// <summary>Pi's name for one of the server's tools: `mcp__server__tool`.</summary>
    public static string ToolName(string server, string tool) => $"mcp__{server}__{tool}";

    public void Check(string name)
    {
        if (!Name().IsMatch(name))
        {
            throw new FormatException($"models.yml: MCP server '{name}' needs a name of lowercase letters, digits and '_'");
        }

        // Pi starts it without a shell, so "~" or a relative path would never resolve
        if (!Command.StartsWith('/') || Args.Any(a => a.StartsWith('~')))
        {
            throw new FormatException($"models.yml: MCP server {name} needs an absolute command and no '~' in its args");
        }

        if (Tools.Count == 0 || Tools.Any(t => !Name().IsMatch(t)))
        {
            throw new FormatException($"models.yml: MCP server {name} needs `tools`, each a name of lowercase letters, digits and '_'");
        }

        if (Fresh.FirstOrDefault(f => !f.StartsWith(CacheRoot, StringComparison.Ordinal) || f.Length <= CacheRoot.Length || f.Contains("..", StringComparison.Ordinal)) is { } outside)
        {
            throw new FormatException($"models.yml: MCP server {name} may empty only folders under {CacheRoot}, not '{outside}'");
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z][a-z0-9_]{0,40}$")]
    private static partial System.Text.RegularExpressions.Regex Name();
}
