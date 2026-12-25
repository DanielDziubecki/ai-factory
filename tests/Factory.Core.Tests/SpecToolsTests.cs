using System.Text.Json.Nodes;
using Factory.Core.Stages;

namespace Factory.Core.Tests;

/// <summary>ADR-042: the spec loop reads the product's code at main with read-only tools.</summary>
public sealed class SpecToolsConfigTests
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly ModelsConfig Models = ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml"));

    private const string Base = """
        providers:
          codex: {provider: openai-codex, model: m}
        tools:
          read_only: [read, grep, find, ls]
          reads_and_runs: [read, grep, bash]
          developer: [read, edit, bash]
        roles:

        """;

    private static StageWorkspace WorkspaceOf(string role)
    {
        var models = ModelsConfig.Parse(Base + role);
        return models.WorkspaceOf(models.Roles.Single().Value);
    }

    [Theory]
    [InlineData("refiner")]
    [InlineData("spec_critic")]
    public void The_spec_loop_reads_main_with_read_only_tools_and_runs_pi_with_them(string name)
    {
        var (role, provider, model) = Models.Resolve(name);
        var args = PiArguments.For(Models.Harness, provider, model, Models.Tools[role.Tools!], "p");

        Assert.Equal(RoleConfig.IssueInput, role.Input);
        Assert.All(Models.Tools[role.Tools!], t => Assert.Contains(t, RoleConfig.ReadOnlyTools));
        Assert.Equal(StageWorkspace.MainCheckout, Models.WorkspaceOf(role));
        Assert.Equal("read,grep,find,ls", args[args.ToList().IndexOf("--tools") + 1]);
        Assert.DoesNotContain("--no-tools", args);
    }

    [Fact]
    public void Every_role_s_workspace_follows_from_its_input_and_tools()
    {
        Assert.Equal(StageWorkspace.PullRequestHead, Models.WorkspaceOf(Models.Roles["reviewer"]));
        Assert.Equal(StageWorkspace.Development, Models.WorkspaceOf(Models.Roles["developer"]));
        Assert.Equal(StageWorkspace.None, Models.WorkspaceOf(Models.Roles["planner"]));
        Assert.Equal(StageWorkspace.MainCheckout, Models.WorkspaceOf(Models.Roles["triage"]));   // reads main to judge a proposal (ADR-073)
    }

    [Theory]
    [InlineData("  x: {provider: codex, prompt: r.md, budget: b, input: issue}\n", StageWorkspace.None)]
    [InlineData("  x: {provider: codex, prompt: r.md, budget: b, input: issue, tools: read_only}\n", StageWorkspace.MainCheckout)]
    [InlineData("  x: {provider: codex, prompt: r.md, budget: b, input: issue, tools: developer}\n", StageWorkspace.Development)]
    [InlineData("  x: {provider: codex, prompt: r.md, budget: b, input: pr, tools: read_only}\n", StageWorkspace.PullRequestHead)]
    [InlineData("  x: {provider: codex, prompt: r.md, budget: b, input: pr}\n", StageWorkspace.None)]
    [InlineData("  x: {provider: codex, prompt: r.md, budget: b, input: plan}\n", StageWorkspace.None)]
    public void An_input_and_a_tool_set_give_one_workspace(string role, StageWorkspace expected) =>
        Assert.Equal(expected, WorkspaceOf(role));

    [Fact]
    public void One_tool_that_runs_a_command_makes_an_issue_role_a_developer_with_every_check()
    {
        // only a set made entirely of read-only tools skips the development checks
        Assert.Equal(StageWorkspace.Development, WorkspaceOf("  x: {provider: codex, prompt: r.md, budget: b, input: issue, tools: reads_and_runs}\n"));
    }

    [Fact]
    public void A_plan_role_with_tools_fails_loading()
    {
        var ex = Assert.Throws<FormatException>(() => ModelsConfig.Parse(Base + "  x: {provider: codex, prompt: r.md, budget: b, input: plan, tools: read_only}\n"));

        Assert.Contains("input: plan", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("refiner.md")]
    [InlineData("spec-critic.md")]
    public void The_spec_prompts_say_the_checkout_is_read_only_and_paths_come_from_the_code(string prompt)
    {
        var text = File.ReadAllText(Path.Combine(Paths.Prompts, prompt));

        Assert.Contains("checkout of the product repository at main", text, StringComparison.Ordinal);
        Assert.Contains("read-only tools", text, StringComparison.Ordinal);
        Assert.DoesNotContain("no contents yet", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_spec_critic_keeps_to_the_ticket_and_converges()
    {
        var text = File.ReadAllText(Path.Combine(Paths.Prompts, "spec-critic.md"));

        // ADR-048: proportion, later rounds block only on blockers or unaddressed findings, no escalation for running out of rounds
        Assert.Contains("The product's own code is trusted", text, StringComparison.Ordinal);
        Assert.Contains("From the second round on", text, StringComparison.Ordinal);
        Assert.Contains("Never escalate because the rounds ran out", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_spec_critic_never_lets_a_sibling_on_the_same_schema_pass_as_minor()
    {
        // ADR-157: job-radar #301's spec critic noted a column #300 also added as `minor`, and both collided
        var text = File.ReadAllText(Path.Combine(Paths.Prompts, "spec-critic.md"))
            .Replace("\r", "", StringComparison.Ordinal).Replace("\n   ", " ", StringComparison.Ordinal);

        Assert.Contains("the same database table, column, constraint or migration, that is never `minor`", text, StringComparison.Ordinal);
        Assert.Contains("names the sibling's issue number and the shared object", text, StringComparison.Ordinal);
        Assert.Contains("only one of the two tickets makes the schema change", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_common_rules_spell_out_a_question_s_shape_from_its_schema()
    {
        // job-radar #14 and #16: the refiner wrote `recommended` as 0 and as a string, and left fields out
        var common = File.ReadAllText(Path.Combine(Paths.Prompts, "_common.md"));
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(Paths.Schemas, "escalation.schema.json")))!;
        foreach (var field in schema["required"]!.AsArray().Select(f => f!.GetValue<string>()))
        {
            Assert.Contains($"`{field}`", common, StringComparison.Ordinal);
        }

        Assert.Equal(1, schema["properties"]!["recommended"]!["minimum"]!.GetValue<int>());
        Assert.Contains("counting\n  from 1", common.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("`recommended` counts from 1", File.ReadAllText(Path.Combine(Paths.Prompts, "refiner.md")), StringComparison.Ordinal);
    }
}

public sealed class MainCheckoutWorkspaceTests
{
    private static readonly ProductRegistration Product = new("shop", ["o/shop"]);
    private static readonly string Main = new('a', 40);
    private static readonly Workspace Work = Workspace.For(Product, 7, "whatever the title is");

    private sealed class Sandbox(string main, string? head = null, string? failOn = null) : ISandbox
    {
        public List<string> Calls { get; } = [];

        public Task<AgentResult> ExecAsync(string sandbox, IReadOnlyList<string> command, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var line = string.Join(' ', command);
            Calls.Add(line);
            if (failOn is not null && line.Contains(failOn, StringComparison.Ordinal))
            {
                return Task.FromResult(new AgentResult(128, "", "fatal: could not read from remote", false, TimeSpan.Zero));
            }

            var stdout = line.EndsWith("rev-parse HEAD", StringComparison.Ordinal) ? (head ?? main) + "\n"
                : line.Contains("rev-parse", StringComparison.Ordinal) ? main + "\n" : "";
            return Task.FromResult(new AgentResult(0, stdout, "", false, TimeSpan.Zero));
        }

        public List<string> RootCalls { get; } = [];

        public Task<AgentResult> ExecAsRootAsync(string sandbox, IReadOnlyList<string> command, TimeSpan timeout, CancellationToken cancellationToken)
        {
            RootCalls.Add(string.Join(' ', command.Skip(4)));   // after sh -c <script> sh: "<parent> <name>"
            return Task.FromResult(new AgentResult(0, "", "", false, TimeSpan.Zero));
        }

        public Task PullAsync(string sandbox, string path, string localPath, CancellationToken cancellationToken) => throw new InvalidOperationException("a spec stage pulls nothing");
    }

    [Fact]
    public async Task A_worktree_the_agent_can_t_remove_is_removed_as_root_and_rebuilt()
    {
        var box = new Sandbox(Main, failOn: "rm -rf");

        var sha = await new MainCheckoutWorkspace(box).PrepareAsync(Product, Work, CancellationToken.None);

        Assert.Equal(Main, sha);
        Assert.Equal(["/home/agent/work shop-7"], box.RootCalls);
    }

    [Fact]
    public async Task The_issue_s_worktree_is_rebuilt_detached_at_main_as_just_fetched()
    {
        var box = new Sandbox(Main);

        var sha = await new MainCheckoutWorkspace(box).PrepareAsync(Product, Work, CancellationToken.None);

        Assert.Equal(Main, sha);
        Assert.Equal(
        [
            "git -C /home/agent/src/shop fetch -q --no-tags origin +refs/heads/main:refs/remotes/origin/main",
            "git -C /home/agent/src/shop rev-parse refs/remotes/origin/main",
            "git -C /home/agent/src/shop worktree remove --force /home/agent/work/shop-7",
            "rm -rf -- /home/agent/work/shop-7",
            "git -C /home/agent/src/shop worktree prune",
            "mkdir -p -- /home/agent/work",
            $"git -C /home/agent/src/shop worktree add -q --detach /home/agent/work/shop-7 {Main}",
            "git -C /home/agent/work/shop-7 rev-parse HEAD",
        ], box.Calls);
        Assert.DoesNotContain(box.Calls, c => c.Contains("config", StringComparison.Ordinal) || c.Contains(" -B ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_fetch_stops_before_the_worktree_changes()
    {
        var box = new Sandbox(Main, failOn: "fetch");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new MainCheckoutWorkspace(box).PrepareAsync(Product, Work, CancellationToken.None));

        Assert.Contains("git fetch", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(box.Calls, c => c.Contains("worktree", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Main_that_isn_t_a_full_commit_stops_before_the_worktree_changes()
    {
        var box = new Sandbox("main");

        await Assert.ThrowsAsync<InvalidOperationException>(() => new MainCheckoutWorkspace(box).PrepareAsync(Product, Work, CancellationToken.None));

        Assert.DoesNotContain(box.Calls, c => c.Contains("worktree", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_worktree_that_isn_t_at_main_fails_the_stage()
    {
        var box = new Sandbox(Main, head: new string('b', 40));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new MainCheckoutWorkspace(box).PrepareAsync(Product, Work, CancellationToken.None));

        Assert.Contains("main", ex.Message, StringComparison.Ordinal);
    }
}
