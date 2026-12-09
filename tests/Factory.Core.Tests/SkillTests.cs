using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Core.Stages;

namespace Factory.Core.Tests;

// Skills per role, chosen by the executor (ADR-028): selection, load-time checks, the prompt's
// cacheable prefix, and the provenance of every vendored skill file.
public sealed partial class SkillTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly ModelsConfig Models = ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml"));
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-skills-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private const string Header = """
        ---
        source: https://github.com/example/skills/blob/0123456789abcdef0123456789abcdef01234567/x/SKILL.md
        commit: 0123456789abcdef0123456789abcdef01234567
        license: MIT, Copyright (c) 2026 Example
        ---

        """;

    private const string Config = """
        providers:
          p: {provider: x, model: m}
        roles:
          dev:
            provider: p
            prompt: dev.md
            skills:
              - {name: alpha}
              - {name: bug-only, when: {label: "type:bug"}}
              - {name: beta}
          plain: {provider: p, prompt: plain.md}
        """;

    private string SkillsDir(params string[] names)
    {
        var dir = Path.Combine(_tmp, "skills");
        Directory.CreateDirectory(dir);
        foreach (var name in names)
        {
            File.WriteAllText(Path.Combine(dir, name + ".md"), Header + $"Body of {name}.\n");
        }

        return dir;
    }

    // ---------- selection ----------

    [Fact]
    public void A_role_gets_its_unconditional_skills_in_config_order()
    {
        var role = ModelsConfig.Parse(Config).Roles["dev"];
        Assert.Equal(["alpha", "beta"], role.SkillsFor(["type:feature", "status:ready"]));
    }

    [Fact]
    public void A_skill_with_a_label_condition_joins_only_when_the_issue_has_that_label()
    {
        var role = ModelsConfig.Parse(Config).Roles["dev"];
        Assert.Equal(["alpha", "bug-only", "beta"], role.SkillsFor(["status:in-dev", "type:bug"]));
        Assert.Equal(["alpha", "beta"], role.SkillsFor([]));
    }

    [Fact]
    public void Label_conditions_match_the_whole_label_exactly()
    {
        var role = ModelsConfig.Parse(Config).Roles["dev"];
        Assert.Equal(["alpha", "beta"], role.SkillsFor(["type:bugfix", "TYPE:BUG", "type"]));
    }

    [Fact]
    public void A_role_without_skills_gets_none()
    {
        var role = ModelsConfig.Parse(Config).Roles["plain"];
        Assert.Empty(role.SkillsFor(["type:bug"]));
    }

    [Fact]
    public void The_factory_gives_the_refiner_and_the_developer_their_first_set()
    {
        Assert.Equal(["to-spec"], Models.Roles["refiner"].SkillsFor(["type:feature"]));
        Assert.Equal(["tdd", "prove-it-works", "test-behavior-not-implementation"], Models.Roles["developer"].SkillsFor(["type:feature"]));
        Assert.Equal(["tdd", "prove-it-works", "test-behavior-not-implementation", "diagnosing-bugs"], Models.Roles["developer"].SkillsFor(["type:bug"]));
    }

    [Fact]
    public void Skills_are_read_from_the_skills_folder_without_their_provenance_header()
    {
        var dir = SkillsDir("alpha", "bug-only", "beta");
        var skills = SkillLibrary.For(dir, ModelsConfig.Parse(Config).Roles["dev"], ["type:bug"]);

        Assert.Equal(["alpha", "bug-only", "beta"], skills.Select(s => s.Name));
        Assert.Equal("Body of bug-only.", skills[1].Text);
    }

    // ---------- load-time validation ----------

    [Fact]
    public void A_skill_without_a_file_fails_at_load()
    {
        var dir = SkillsDir("alpha", "beta");   // no bug-only.md
        var ex = Assert.Throws<FormatException>(() => ModelsConfig.Parse(Config, dir));
        Assert.Contains("bug-only", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Loading_models_yml_checks_the_skill_files_next_to_the_config_folder()
    {
        var config = Path.Combine(_tmp, "factory", "config");
        Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "models.yml"), Config);
        Assert.Throws<FormatException>(() => ModelsConfig.Load(Path.Combine(config, "models.yml")));

        var skills = Path.Combine(_tmp, "factory", "skills");
        Directory.CreateDirectory(skills);
        foreach (var name in new[] { "alpha", "bug-only", "beta" })
        {
            File.WriteAllText(Path.Combine(skills, name + ".md"), Header + "x\n");
        }

        Assert.Equal(["alpha", "beta"], ModelsConfig.Load(Path.Combine(config, "models.yml")).Roles["dev"].SkillsFor([]));
    }

    [Theory]
    [InlineData("{name: alpha, when: {labels: \"type:bug\"}}", "labels")]
    [InlineData("{name: alpha, when: {risk: high}}", "risk")]
    public void An_unknown_condition_key_fails_at_load(string skill, string key)
    {
        var yaml = $"providers:\n  p: {{provider: x, model: m}}\nroles:\n  dev:\n    provider: p\n    prompt: d.md\n    skills: [{skill}]\n";
        var ex = Assert.Throws<FormatException>(() => ModelsConfig.Parse(yaml, SkillsDir("alpha")));
        Assert.Contains(key, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{name: \"../secrets\"}")]
    [InlineData("{name: \"Alpha\"}")]
    [InlineData("{name: \"\"}")]
    [InlineData("{name: alpha, when: {}}")]
    [InlineData("{name: alpha, when: {label: \"\"}}")]
    [InlineData("{name: alpha}, {name: alpha}")]
    public void A_malformed_skill_entry_fails_at_load(string skills)
    {
        var yaml = $"providers:\n  p: {{provider: x, model: m}}\nroles:\n  dev:\n    provider: p\n    prompt: d.md\n    skills: [{skills}]\n";
        Assert.Throws<FormatException>(() => ModelsConfig.Parse(yaml, SkillsDir("alpha")));
    }

    [Theory]
    [InlineData("Body only, no header.\n")]
    [InlineData("---\nsource: https://github.com/x/y\nlicense: MIT\n---\nno commit\n")]
    public void A_skill_file_without_its_provenance_header_fails_at_load(string text)
    {
        var dir = SkillsDir("beta", "bug-only");
        File.WriteAllText(Path.Combine(dir, "alpha.md"), text);
        Assert.Throws<FormatException>(() => ModelsConfig.Parse(Config, dir));
    }

    // ---------- the prompt ----------

    private static readonly Skill[] Two = [new("alpha", "ALPHA TEXT"), new("beta", "BETA TEXT")];

    private static readonly string[] Sections = ["COMMON", "ROLE", "### Skill: alpha", "ALPHA TEXT", "### Skill: beta", "BETA TEXT", "## Output schema", "## Input", "INPUT TEXT"];

    [Fact]
    public void Skills_sit_after_the_role_and_before_the_schema_and_the_inputs_in_the_given_order()
    {
        var prompt = PromptBuilder.Build("COMMON", "ROLE", "{\"type\":\"object\"}", [new StageInput("issue", "INPUT TEXT")], "b0", Two);

        var at = Sections.Select(s => prompt.IndexOf(s, StringComparison.Ordinal))
            .ToList();
        Assert.DoesNotContain(-1, at);
        Assert.Equal(at.Order(), at);
        Assert.Contains("common rules and your role win", prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Without_skills_the_prompt_has_no_skills_section()
    {
        var prompt = PromptBuilder.Build("COMMON", "ROLE", null, [new StageInput("issue", "x")], "b0", []);
        Assert.DoesNotContain("## Skills", prompt, StringComparison.Ordinal);
        Assert.Equal(PromptBuilder.Build("COMMON", "ROLE", null, [new StageInput("issue", "x")], "b0"), prompt);
    }

    [Fact]
    public void The_prefix_before_the_inputs_is_identical_across_runs_with_different_inputs()
    {
        // the cacheable prefix (ADR-028): common rules, role, skills, schema; the boundary and inputs come after
        var one = PromptBuilder.Build("COMMON", "ROLE", "{}", [new StageInput("issue #1", "first issue")], skills: Two);
        var two = PromptBuilder.Build("COMMON", "ROLE", "{}", [new StageInput("issue #2", "second"), new StageInput("plan", "p")], skills: Two);

        var prefix = one[..one.IndexOf("## Input", StringComparison.Ordinal)];
        Assert.Contains("BETA TEXT", prefix, StringComparison.Ordinal);
        Assert.StartsWith(prefix + "## Input", two, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_stage_runner_puts_the_skills_the_issue_labels_choose_into_the_prompt()
    {
        var bug = await PromptOfAsync("developer", ["status:in-dev", "type:bug"]);
        var feature = await PromptOfAsync("developer", ["status:in-dev", "type:feature"]);
        var refiner = await PromptOfAsync("refiner", ["status:new"]);

        Assert.Contains("### Skill: diagnosing-bugs", bug, StringComparison.Ordinal);
        Assert.DoesNotContain("### Skill: diagnosing-bugs", feature, StringComparison.Ordinal);
        Assert.Contains("### Skill: tdd", feature, StringComparison.Ordinal);
        Assert.Contains("### Skill: to-spec", refiner, StringComparison.Ordinal);
        Assert.DoesNotContain("### Skill: tdd", refiner, StringComparison.Ordinal);
        Assert.DoesNotContain("commit:", feature, StringComparison.Ordinal);   // the header stays out of the prompt
    }

    private async Task<string> PromptOfAsync(string role, string[] labels)
    {
        var fake = new PromptRecorder();
        var runner = new StageRunner(Paths, Models, BudgetsConfig.Load(Path.Combine(Paths.Config, "budgets.yml")),
            new SchemaValidator(Paths.Schemas), fake, new EventLog(Path.Combine(_tmp, "events.jsonl")));
        var request = new StageRequest(role, new ProductRegistration("sample", ["owner/sample"]), 7, [new StageInput("issue", "x")], Labels: labels);
        await runner.RunAsync(request, CancellationToken.None);
        return fake.Prompts[0];
    }

    private sealed class PromptRecorder : IAgentRunner
    {
        public List<string> Prompts { get; } = [];

        public Task<AgentResult> RunAsync(AgentCall request, CancellationToken cancellationToken)
        {
            Prompts.Add(request.PiArguments[^1]);
            var line = JsonSerializer.Serialize(new
            {
                type = "message_end",
                message = new { role = "assistant", content = new[] { new { type = "text", text = "{}" } }, stopReason = "stop" },
            });
            return Task.FromResult(new AgentResult(0, line + "\n", "", false, TimeSpan.FromSeconds(1)));
        }

        public Task<string> ListModelsAsync(string sandbox, IReadOnlyList<string> piArguments, CancellationToken cancellationToken) =>
            Task.FromResult("claude-code claude-opus-5-5\nopenai-codex gpt-6.2-sol");
    }

    // ---------- the vendored files ----------

    public static TheoryData<string> SkillFiles() =>
        [.. Directory.GetFiles(Path.Combine(Paths.Root, "factory", "skills"), "*.md").Select(f => Path.GetFileNameWithoutExtension(f)!).Order(StringComparer.Ordinal)];

    [Theory]
    [MemberData(nameof(SkillFiles))]
    public void Every_skill_file_names_its_source_its_pinned_commit_and_the_MIT_license(string name)
    {
        var header = SkillLibrary.Header(File.ReadAllText(Path.Combine(Paths.Skills, name + ".md")));

        Assert.Matches(CommitPattern(), header["commit"]);
        Assert.StartsWith("https://github.com/", header["source"], StringComparison.Ordinal);
        Assert.Contains($"/blob/{header["commit"]}/", header["source"], StringComparison.Ordinal);   // the link is pinned too
        Assert.StartsWith("MIT", header["license"], StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(SkillFiles))]
    public void Every_skill_file_is_300_to_600_words_and_used_by_a_role(string name)
    {
        var words = SkillLibrary.Read(Paths.Skills, name).Text.Split(Whitespace, StringSplitOptions.RemoveEmptyEntries).Length;
        Assert.InRange(words, 300, 600);
        Assert.Contains(Models.Roles.Values, r => r.Skills.Any(s => s.Name == name));
    }

    private static readonly char[] Whitespace = [' ', '\n', '\t'];

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex CommitPattern();
}
