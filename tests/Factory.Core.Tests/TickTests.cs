using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Xunit;

namespace Factory.Core.Tests;

// Tests for `factory tick` (ADR-023): which role runs on which open issue, what waits, and the
// lock. No GitHub, no model.

public sealed class TickTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private static readonly ModelsConfig Models = ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml"));
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-tick-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private string EventsPath => Path.Combine(_tmp, "events.jsonl");

    private static OpenIssue Issue(int number, params string[] labels) => new(number, labels);

    private IReadOnlyList<TickStep> Plan(params OpenIssue[] issues) =>
        Tick.Plan("o/shop", issues, Rules, Models, new EventReader(EventsPath));

    private void Run(int issue, string role, string outcome, string repo = "o/shop") => new EventLog(EventsPath).Append(new StageEvent
    {
        Ts = DateTimeOffset.UtcNow,
        Repo = repo,
        Issue = issue,
        Stage = role,
        Actor = role,
        Model = "m/x",
        Attempt = 1,
        Outcome = outcome,
    });

    private void Moved(int issue, string from, string to) => new EventLog(EventsPath).Append(new StageEvent
    {
        Ts = DateTimeOffset.UtcNow,
        Repo = "o/shop",
        Issue = issue,
        Stage = "command",
        Actor = "human",
        Outcome = "answer",
        FromStatus = from,
        ToStatus = to,
    });

    [Fact]
    public void The_spec_loop_development_and_review_run_on_their_own()
    {
        var roles = Models.Roles.Where(r => r.Value.Tick).Select(r => r.Key).Order(StringComparer.Ordinal);

        Assert.Equal(["developer", "refiner", "reviewer", "spec_critic"], roles);
        Assert.Equal(1, Models.Roles["developer"].TickMax);   // up to an hour per attempt: one per tick (ADR-032)
    }

    [Fact]
    public void Each_issue_gets_the_role_that_leaves_its_status()
    {
        var steps = Plan(
            Issue(3, "status:refining", "type:feature"),
            Issue(4, "status:critique"),
            Issue(5, "status:planned"),        // the scheduler's, not a role's
            Issue(6, "status:needs-human"),    // a human's
            Issue(7, "status:in-dev"),
            Issue(8, "status:proposed"),       // triage: not tick yet
            Issue(9, "type:chore"),            // no status
            Issue(10, "status:in-review"),
            Issue(11, "status:merged"));       // nobody's

        Assert.Equal([(3, "refiner"), (4, "spec_critic"), (10, "reviewer"), (7, "developer")], steps.Select(s => (s.Issue, s.Role)));
    }

    [Fact]
    public void Two_statuses_wait_for_a_human()
    {
        var step = Assert.Single(Plan(Issue(3, "status:refining", "status:critique")));

        Assert.Null(step.Role);
        Assert.Contains("2 status labels", step.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failed_run_waits_until_something_else_happens()
    {
        Run(4, "spec_critic", Tick.FailedRun);
        var waiting = Assert.Single(Plan(Issue(4, "status:critique")));
        Assert.Null(waiting.Role);
        Assert.Contains("factory stage spec_critic", waiting.Reason, StringComparison.Ordinal);

        Run(4, "spec_critic", "done");     // a run by hand that worked
        Assert.Equal("spec_critic", Assert.Single(Plan(Issue(4, "status:critique"))).Role);
    }

    [Fact]
    public void A_human_move_after_a_failed_run_lets_it_run_again()
    {
        Run(4, "refiner", Tick.FailedRun);
        Moved(4, "needs-human", "refining");

        Assert.Equal("refiner", Assert.Single(Plan(Issue(4, "status:refining"))).Role);
    }

    [Theory]
    [InlineData("refiner", "needs_human")]       // another role's failure
    [InlineData("spec_critic", "budget_exceeded")] // the daily limit, which passes
    [InlineData("spec_critic", "escalate")]
    public void Only_a_failed_run_of_the_same_role_waits(string role, string outcome)
    {
        Run(4, role, outcome);

        Assert.Equal("spec_critic", Assert.Single(Plan(Issue(4, "status:critique"))).Role);
    }

    [Fact]
    public void Another_repos_or_issues_failure_doesnt_count()
    {
        Run(4, "spec_critic", Tick.FailedRun, repo: "o/other");
        Run(5, "spec_critic", Tick.FailedRun);

        Assert.Equal("spec_critic", Assert.Single(Plan(Issue(4, "status:critique"))).Role);
    }

    [Fact]
    public void A_role_that_doesnt_read_an_issue_never_ticks()
    {
        var models = ModelsConfig.Parse("""
            providers:
              p: {provider: x, model: y}
            roles:
              planner: {provider: p, prompt: a.md, budget: plan, input: plan, tick: true}
              refiner: {provider: p, prompt: b.md, budget: refine, input: issue}
            """);
        var rules = TransitionRules.Parse(
            "transitions:\n  - {from: a, to: b, by: planner, on: done}\n  - {from: a, to: c, by: refiner, on: done}\n",
            new HashSet<string> { "a", "b", "c" }, new HashSet<string> { "planner", "refiner" });

        Assert.Empty(Tick.Plan("o/shop", [Issue(1, "status:a")], rules, models, new EventReader(EventsPath)));
    }

    [Fact]
    public void Two_tick_roles_on_one_status_wait_for_transitions_yml()
    {
        var models = ModelsConfig.Parse("""
            providers:
              p: {provider: x, model: y}
            roles:
              one: {provider: p, prompt: a.md, budget: a, input: issue, tick: true}
              two: {provider: p, prompt: b.md, budget: b, input: issue, tick: true}
            """);
        var rules = TransitionRules.Parse(
            "transitions:\n  - {from: a, to: b, by: one, on: done}\n  - {from: a, to: c, by: two, on: done}\n",
            new HashSet<string> { "a", "b", "c" }, new HashSet<string> { "one", "two" });

        var step = Assert.Single(Tick.Plan("o/shop", [Issue(1, "status:a")], rules, models, new EventReader(EventsPath)));

        Assert.Null(step.Role);
        Assert.Contains("one and two", step.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void The_issue_list_is_read_in_number_order()
    {
        var issues = OpenIssue.ParseList("""
            [{"number": 9, "labels": [{"name": "status:critique"}]},
             {"number": 2, "labels": [{"name": "status:refining"}, {"name": "type:feature"}]}]
            """);

        Assert.Equal([2, 9], issues.Select(i => i.Number));
        Assert.Equal(["refining"], issues[0].Statuses);
        Assert.Throws<InvalidOperationException>(() => OpenIssue.ParseList("{}"));
        Assert.Throws<InvalidOperationException>(() => OpenIssue.ParseList("not json"));
    }

    [Fact]
    public void One_tick_at_a_time()
    {
        var path = Path.Combine(_tmp, "state", "tick.lock");

        using (var first = TickLock.TryAcquire(path))
        {
            Assert.NotNull(first);
            Assert.Null(TickLock.TryAcquire(path));
        }

        using var again = TickLock.TryAcquire(path);
        Assert.NotNull(again);
    }

    [Fact]
    public void Events_written_here_are_valid()
    {
        Run(4, "spec_critic", Tick.FailedRun);
        Moved(4, "needs-human", "refining");
        var validator = new SchemaValidator(Paths.Schemas);

        foreach (var line in File.ReadAllLines(EventsPath))
        {
            Assert.Empty(validator.Validate("event.schema.json", JsonNode.Parse(line)!.AsObject()));
        }
    }

    // ADR-032: development and review run from the tick too

    [Fact]
    public void One_development_run_per_tick_after_the_quick_stages()
    {
        var steps = Plan(Issue(7, "status:in-dev"), Issue(8, "status:in-dev"), Issue(9, "status:refining"));

        Assert.Equal([(9, "refiner"), (7, "developer")], steps.Where(s => s.Role is not null).Select(s => (s.Issue, s.Role)));
        var waits = Assert.Single(steps, s => s.Issue == 8);
        Assert.Null(waits.Role);
        Assert.Contains("tick_max", waits.Reason, StringComparison.Ordinal);
        Assert.Equal(9, steps[0].Issue);   // the limited role comes last
    }

    [Fact]
    public void An_approved_review_waits_for_a_human_merge_instead_of_another_review()
    {
        Run(10, "reviewer", Tick.Approved);

        var step = Assert.Single(Plan(Issue(10, "status:in-review")));

        Assert.Null(step.Role);
        Assert.Contains("human's merge", step.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void After_changes_and_a_new_pr_the_review_runs_again()
    {
        Run(10, "reviewer", Tick.Approved);
        Moved(10, "in-dev", "in-review");   // the developer's next round opened its PR again

        Assert.Equal("reviewer", Assert.Single(Plan(Issue(10, "status:in-review"))).Role);
    }

    [Fact]
    public void A_failed_development_run_waits_for_a_human()
    {
        Run(7, "developer", Tick.FailedRun);   // e.g. the provider's rate limit

        Assert.Null(Assert.Single(Plan(Issue(7, "status:in-dev"))).Role);
    }

    [Theory]
    [InlineData("tick: true, tick_max: 0")]
    [InlineData("tick_max: 1")]
    public void A_bad_tick_max_fails_at_load(string tick)
    {
        var yaml = $$"""
            providers:
              p: {provider: x, model: y}
            roles:
              developer: {provider: p, prompt: developer.md, budget: develop, input: issue, {{tick}}}
            """;

        var ex = Assert.Throws<FormatException>(() => ModelsConfig.Parse(yaml));
        Assert.Contains("tick_max", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("factory/7-walking-skeleton-net-10-solution-api", 7)]
    [InlineData("factory/123-x", 123)]
    [InlineData("factory/0-x", null)]
    [InlineData("factory/7", null)]
    [InlineData("feature/7-x", null)]
    [InlineData("factory/7-x/../8-y", null)]
    [InlineData("factory/7-X", null)]
    public void A_merged_prs_issue_comes_only_from_a_factory_branch(string branch, int? issue) =>
        Assert.Equal(issue, MergeWatch.IssueOf(branch));

    /// <summary>Answers `gh pr list` with the PRs and `gh issue view N` with the labels given; records every call.</summary>
    private sealed class MergeGh(string prs, Dictionary<int, string[]> labels) : IGh
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add(args);
            var answer = (args[0], args[1]) switch
            {
                ("pr", "list") => new AgentResult(0, prs, "", false, TimeSpan.Zero),
                ("issue", "view") when labels.TryGetValue(int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture), out var l) =>
                    new AgentResult(0, $$"""{"labels":[{{string.Join(",", l.Select(x => $$"""{"name":"{{x}}"}"""))}}]}""", "", false, TimeSpan.Zero),
                ("issue", "view") => new AgentResult(1, "", "not found", false, TimeSpan.Zero),
                _ => new AgentResult(0, "", "", false, TimeSpan.Zero),
            };
            return Task.FromResult(answer);
        }

        public IEnumerable<IReadOnlyList<string>> Edits => Calls.Where(c => c[0] == "issue" && c[1] == "edit");
    }

    private const string MergedPrs = """
        [{"number":23,"headRefName":"factory/7-walking-skeleton","isCrossRepository":false},
         {"number":24,"headRefName":"ci-test-reports","isCrossRepository":false},
         {"number":25,"headRefName":"factory/8-storage","isCrossRepository":true},
         {"number":26,"headRefName":"factory/9-otel","isCrossRepository":false},
         {"number":27,"headRefName":"factory/10-pii","isCrossRepository":false},
         {"number":28,"headRefName":"factory/99-gone","isCrossRepository":false}]
        """;

    private static MergeGh Gh() => new(MergedPrs, new()
    {
        [7] = ["status:in-review", "type:chore"],
        [8] = ["status:in-review"],   // its PR came from a fork
        [9] = ["status:merged"],      // seen by an earlier tick
        [10] = ["status:needs-human"],
    });

    [Fact]
    public async Task A_merged_factory_pr_moves_its_issue_to_merged()
    {
        var gh = Gh();

        var steps = await new MergeWatch(gh, Rules, new EventLog(EventsPath)).RunAsync("o/shop", apply: true, CancellationToken.None);

        var step = Assert.Single(steps);
        Assert.Equal((23, 7, "in-review"), (step.Pr, step.Issue, step.From));
        Assert.Equal(["issue", "edit", "7", "--repo", "o/shop", "--remove-label", "status:in-review", "--add-label", "status:merged"], Assert.Single(gh.Edits));
        var e = JsonNode.Parse(File.ReadAllLines(EventsPath).Single())!;
        Assert.Equal(("pr_merged", "system", "merged", 23), (e["outcome"]!.ToString(), e["actor"]!.ToString(), e["to_status"]!.ToString(), e["pr"]!.GetValue<int>()));
        Assert.Empty(new SchemaValidator(Paths.Schemas).Validate("event.schema.json", e.AsObject()));
        Assert.DoesNotContain(gh.Calls, c => c[0] == "issue" && c[2] == "8");   // a fork's PR: its issue isn't even read
    }

    [Fact]
    public async Task Without_apply_nothing_moves()
    {
        var gh = Gh();

        var steps = await new MergeWatch(gh, Rules, new EventLog(EventsPath)).RunAsync("o/shop", apply: false, CancellationToken.None);

        Assert.Single(steps);
        Assert.Empty(gh.Edits);
        Assert.False(File.Exists(EventsPath));
    }

    [Fact]
    public void A_merge_moves_only_from_review_states()
    {
        Assert.True(Rules.Check("in-review", "merged", "system", MergeWatch.On).Allowed);
        Assert.True(Rules.Check("ready-to-merge", "merged", "system", MergeWatch.On).Allowed);
        Assert.False(Rules.Check("in-dev", "merged", "system", MergeWatch.On).Allowed);
        Assert.False(Rules.Check("needs-human", "merged", "system", MergeWatch.On).Allowed);
    }

    [Fact]
    public void Approve_after_a_review_escalation_never_marks_an_unmerged_pr_merged()
    {
        Assert.False(Rules.Check("needs-human", "merged", "human", "approve", origin: "in-review").Allowed);
        Assert.True(Rules.Check("needs-human", "merged", "human", "approve", origin: "ready-to-merge").Allowed);   // unchanged
    }
}
