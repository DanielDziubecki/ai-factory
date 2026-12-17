using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Core.Risk;
using YamlDotNet.Serialization;

namespace Factory.Core.Friction;

/// <summary>One text replacement factory-ops proposes (ops-proposal.schema.json `edits`).</summary>
public sealed record OpsEdit(string Path, string OldText, string NewText);

/// <summary>An edit the guard refused, and why.</summary>
public sealed record RefusedEdit(OpsEdit Edit, string Reason);

/// <summary>The guard's verdict on a proposal: the edits the executor may apply, and those it refused.</summary>
public sealed record GuardVerdict(IReadOnlyList<OpsEdit> Allowed, IReadOnlyList<RefusedEdit> Refused)
{
    public bool TouchedBrake => Refused.Count > 0;
}

/// <summary>
/// factory-ops may never loosen a brake (ADR-057, AGENTS.md rule 2). Enforced here, in code, not
/// only in its prompt: an edit to a brake's file, a rewrite of an existing test, or text that
/// silences an analyzer is refused and never applied. The list lives in code, not config, so a
/// proposal can't change its own guard without a PR that names this file, which is itself refused.
/// </summary>
public static partial class OpsGuard
{
    /// <summary>The brakes' files. Globs as risk-rules.yml writes them.</summary>
    public static readonly IReadOnlyList<string> BrakePaths =
    [
        "factory/config/budgets.yml",
        "factory/config/transitions.yml",
        "factory/config/risk-rules.yml",
        "factory/config/attention.yml",
        "factory/config/friction.yml",
        "factory/config/labels.yml",
        "factory/evals/**",
        "factory/prompts/_common.md",
        "factory/prompts/factory-ops.md",
        "factory/schemas/ops-proposal.schema.json",
        ".github/**",
        "AGENTS.md",
        "Directory.Build.props",
        "Directory.Packages.props",
        "global.json",
        "**/.editorconfig",
        "**/*.globalconfig",
        "**/*.ruleset",
        "**/BannedSymbols.txt",
        "scripts/**",
        "products/**",
        "src/Factory.Core/Friction/OpsGuard.cs",
        "src/Factory.Core/Risk/**",
        "src/Factory.Core/Transitions/**",
        "src/Factory.Core/Deploy/**",
        "src/Factory.Core/Attention/**",
        "src/Factory.Core/Stages/Brakes.cs",
        "src/Factory.Core/Stages/Spend.cs",
        "src/Factory.Core/Stages/SecretMasker.cs",
        "src/Factory.Core/Stages/BudgetsConfig.cs",
        "src/Factory.Core/Stages/IssueStage.cs",
        "src/Factory.Core/Stages/Development.cs",
        "src/Factory.Core/Stages/Review.cs",
        "src/Factory.Core/Stages/PullRequestChecks.cs",
    ];

    /// <summary>The sections of models.yml that give a role tools, a workspace or a harness: changing one is a brake.</summary>
    public static readonly IReadOnlyList<string> ModelsBrakeSections = ["harness", "tools", "workspace"];

    /// <summary>Text in an edit that silences analyzers, warnings or tests, in any file.</summary>
    [GeneratedRegex(@"#pragma\s+warning\s+disable|SuppressMessage|<NoWarn>|TreatWarningsAsErrors|WarningsNotAsErrors|AnalysisLevel|EnforceCodeStyleInBuild|Skip\s*=\s*""|\[Fact\s*\(\s*Skip|dotnet_diagnostic\.", RegexOptions.IgnoreCase)]
    private static partial Regex Silencer();

    [GeneratedRegex("^[A-Za-z0-9_.][A-Za-z0-9_./-]*$")]
    private static partial Regex SafePath();

    /// <summary>Sorts a proposal's edits into those the executor may apply and those it refuses, with the reason.</summary>
    public static GuardVerdict Check(IReadOnlyList<OpsEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        var allowed = new List<OpsEdit>();
        var refused = new List<RefusedEdit>();
        foreach (var edit in edits)
        {
            if (Refusal(edit) is { } why)
            {
                refused.Add(new(edit, why));
            }
            else
            {
                allowed.Add(edit);
            }
        }

        return new(allowed, refused);
    }

    /// <summary>Why the guard refuses this edit, or null when the executor may apply it.</summary>
    public static string? Refusal(OpsEdit edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (InvalidPath(edit.Path) is { } bad)
        {
            return bad;
        }

        if (IsBrakePath(edit.Path))
        {
            return $"{edit.Path} is a brake (ADR-057): propose it as a question, never as the fix";
        }

        if (Silencer().IsMatch(edit.NewText) && !Silencer().IsMatch(edit.OldText))
        {
            return $"the edit to {edit.Path} silences an analyzer, a warning or a test";
        }

        // a test may be added to, never rewritten: the old text must survive whole in the new
        if (edit.Path.StartsWith("tests/", StringComparison.Ordinal) && edit.OldText.Length > 0
            && !edit.NewText.Contains(edit.OldText, StringComparison.Ordinal))
        {
            return $"the edit to {edit.Path} removes or rewrites existing test code; tests may only be added";
        }

        return null;
    }

    /// <summary>Why a path is no file of the repository the executor may write, or null when it is one.</summary>
    public static string? InvalidPath(string path) =>
        string.IsNullOrEmpty(path) || !SafePath().IsMatch(path) ? $"'{Shown(path)}' isn't a relative path of letters, digits, . _ - and /"
        : path.Split('/').Any(s => s is "" or "." or "..") ? $"'{path}' has an empty, . or .. segment"
        : path.Split('/')[0] is ".git" || path.Contains("/.git/", StringComparison.Ordinal) || path.EndsWith("/.git", StringComparison.Ordinal) ? $"'{path}' is inside .git"
        : null;

    public static bool IsBrakePath(string path) => BrakePaths.Any(g => Glob.IsMatch(path, g));

    /// <summary>
    /// Brake changes in models.yml between main and the proposal: a changed harness, tools or
    /// workspace section, or a role whose tools or input changed or that is new with tools. Empty
    /// when models.yml only changes a role's provider, prompt, schema, skills or a model name.
    /// </summary>
    public static IReadOnlyList<string> ModelsBrakes(string mainYaml, string proposedYaml)
    {
        var before = Yaml(mainYaml);
        var after = Yaml(proposedYaml);
        var reasons = new List<string>();
        foreach (var section in ModelsBrakeSections)
        {
            if (!JsonNode.DeepEquals(before?[section], after?[section]))
            {
                reasons.Add($"models.yml `{section}` changed");
            }
        }

        var rolesBefore = before?["roles"] as JsonObject;
        foreach (var (name, role) in after?["roles"] as JsonObject ?? [])
        {
            if (rolesBefore?[name] is not { } old)
            {
                if (role?["tools"] is not null)
                {
                    reasons.Add($"models.yml: new role {name} with tools");
                }

                continue;
            }

            foreach (var key in new[] { "tools", "input", "tick" })
            {
                if (!JsonNode.DeepEquals(old[key], role?[key]))
                {
                    reasons.Add($"models.yml role {name}: `{key}` changed");
                }
            }
        }

        return reasons;
    }

    private static JsonNode? Yaml(string yaml)
    {
        var data = new DeserializerBuilder().Build().Deserialize<object?>(yaml);
        return JsonSerializer.SerializeToNode(data);
    }

    private static string Shown(string path) => path.Length > 80 ? path[..80] + "…" : path;
}
