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

        Assert.Equal(["developer", "idea_planner", "plan_critic", "refiner", "reviewer", "spec_critic", "triage", "ux_designer"], roles);
        Assert.Equal(3, Models.Roles["developer"].TickMax);   // up to an hour per attempt: three at once across all products (ADR-077, ADR-108)
        Assert.Equal(1, Models.Roles["ux_designer"].TickMax);   // installs its tools and takes screenshots: one per tick (ADR-063)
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
            Issue(8, "status:proposed"),       // triage (ADR-073)
            Issue(9, "type:chore"),            // no status
            Issue(10, "status:in-review"),
            Issue(11, "status:merged"));       // nobody's

        Assert.Equal([(3, "refiner"), (4, "spec_critic"), (8, "triage"), (10, "reviewer"), (7, "developer")], steps.Select(s => (s.Issue, s.Role)));
    }

    // --- an issue that builds on another waits for it (ADR-079) ---

    [Fact]
    public void Follow_ups_and_waits_for_lines_name_what_an_issue_waits_for()
    {
        Assert.Equal([125], OpenIssue.Dependencies("Follow-up to #125: Refresh the panel", "body"));
        Assert.Equal([57, 12], OpenIssue.Dependencies("Tailored CV", "## Related issues\n- #57: Waits for #57's sign-in.\n- #20: Builds on the rating.\nWaits for: #12\n"));
        Assert.Empty(OpenIssue.Dependencies("Tailored CV", "- #20: Builds on the rating by #20.\nIt waits for: #3 in prose"));
        Assert.Equal([4], OpenIssue.ParseList("""[{"number": 9, "labels": [], "title": "Follow-up to #4: x", "body": ""}]""")[0].WaitsFor);
    }

    [Fact]
    public void An_issue_waits_while_what_it_builds_on_is_open_and_unmerged()
    {
        var follow = Issue(8, "status:proposed") with { WaitsFor = [5] };

        var waiting = Assert.Single(Plan(follow, Issue(5, "status:in-review")), s => s.Issue == 8);
        Assert.Null(waiting.Role);
        Assert.Contains("waits for #5", waiting.Reason, StringComparison.Ordinal);

        Assert.Equal("triage", Assert.Single(Plan(follow, Issue(5, "status:merged")), s => s.Issue == 8).Role);   // its code is on main
        Assert.Equal("triage", Assert.Single(Plan(follow)).Role);   // closed: not in the open list
    }

    [Fact]
    public void A_developer_waits_while_a_plan_dependency_is_open_and_unmerged()
    {
        var ticket = Issue(8, "status:in-dev") with { PlanDependsOn = [5] };

        var waiting = Assert.Single(Plan(ticket, Issue(5, "status:in-review")), s => s.Issue == 8);

        Assert.Null(waiting.Role);
        Assert.Equal("it waits for #5 to merge or close", waiting.Reason);
    }

    [Theory]
    [InlineData("status:merged")]
    [InlineData("status:deployed")]
    public void A_developer_runs_once_its_plan_dependency_is_merged_or_deployed(string status)
    {
        var ticket = Issue(8, "status:in-dev") with { PlanDependsOn = [5] };

        Assert.Equal("developer", Assert.Single(Plan(ticket, Issue(5, status)), s => s.Issue == 8).Role);
    }

    [Fact]
    public void A_developer_runs_once_its_plan_dependency_is_closed()
    {
        var ticket = Issue(8, "status:in-dev") with { PlanDependsOn = [5] };

        Assert.Equal("developer", Assert.Single(Plan(ticket)).Role);   // closed: not in the open list
    }

    [Fact]
    public void A_plan_dependency_does_not_hold_back_the_refiner()
    {
        // ADR-091: specs are written one level ahead
        var ticket = Issue(8, "status:refining") with { PlanDependsOn = [5] };

        Assert.Equal("refiner", Assert.Single(Plan(ticket, Issue(5, "status:in-dev")), s => s.Issue == 8).Role);
    }

    [Fact]
    public void A_run_requested_from_the_ui_still_waits_for_a_plan_dependency()
    {
        new EventLog(EventsPath).Append(new StageEvent
        {
            Ts = DateTimeOffset.UtcNow,
            Repo = "o/shop",
            Issue = 8,
            Stage = Tick.Ui,
            Actor = "daniel",
            Outcome = Tick.RunRequested,
        });
        var ticket = Issue(8, "status:in-dev") with { PlanDependsOn = [5] };

        var waiting = Assert.Single(Plan(ticket, Issue(5, "status:in-review")), s => s.Issue == 8);

        Assert.Null(waiting.Role);
        Assert.Equal("it waits for #5 to merge or close", waiting.Reason);
    }

    [Fact]
    public void An_issue_never_waits_for_itself()
    {
        var ticket = Issue(8, "status:in-dev") with { PlanDependsOn = [8], WaitsFor = [8] };

        Assert.Equal("developer", Assert.Single(Plan(ticket)).Role);
    }

    [Theory]
    [InlineData("aaa", "aaa", false)]
    [InlineData("aaa", "bbb", true)]    // a pull under the tick: it starts nothing new (ADR-081)
    [InlineData(null, "bbb", false)]    // git couldn't say at the start
    [InlineData("aaa", null, false)]    // git couldn't say now
    public void A_pull_under_a_running_tick_ends_it(string? atStart, string? now, bool changed) =>
        Assert.Equal(changed, Tick.CodeChanged(atStart, now));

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
    public void Three_development_runs_per_tick_after_the_quick_stages()
    {
        var steps = Plan(Issue(7, "status:in-dev"), Issue(8, "status:in-dev"), Issue(11, "status:in-dev"), Issue(10, "status:in-dev"), Issue(9, "status:refining"));

        Assert.Equal([(9, "refiner"), (7, "developer"), (8, "developer"), (11, "developer")], steps.Where(s => s.Role is not null).Select(s => (s.Issue, s.Role)));
        var waits = Assert.Single(steps, s => s.Issue == 10);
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
         {"number":28,"headRefName":"factory/99-gone","isCrossRepository":false},
         {"number":29,"headRefName":"factory/11-salary","isCrossRepository":false}]
        """;

    private static MergeGh Gh() => new(MergedPrs, new()
    {
        [7] = ["status:in-review", "type:chore"],
        [8] = ["status:in-review"],   // its PR came from a fork
        [9] = ["status:merged"],      // seen by an earlier tick
        [10] = ["status:needs-human"],
        [11] = ["status:in-dev"],      // merged after the review had sent it back (ADR-045)
    });

    [Fact]
    public async Task A_merged_factory_pr_moves_its_issue_to_merged()
    {
        var gh = Gh();

        var steps = await new MergeWatch(gh, Rules, new EventLog(EventsPath)).RunAsync("o/shop", apply: true, new HashSet<int>(), CancellationToken.None);

        Assert.Equal([(23, 7, "in-review"), (27, 10, "needs-human"), (29, 11, "in-dev")], steps.Select(s => (s.Pr, s.Issue, s.From)));
        Assert.Equal(["issue", "edit", "7", "--repo", "o/shop", "--remove-label", "status:in-review", "--add-label", "status:merged"], gh.Edits.First());
        Assert.Equal(["issue", "edit", "10", "--repo", "o/shop", "--remove-label", "status:needs-human", "--add-label", "status:merged"], gh.Edits.ElementAt(1));   // ADR-044
        var e = JsonNode.Parse(File.ReadAllLines(EventsPath)[0])!;
        Assert.Equal(("pr_merged", "system", "merged", 23), (e["outcome"]!.ToString(), e["actor"]!.ToString(), e["to_status"]!.ToString(), e["pr"]!.GetValue<int>()));
        Assert.Empty(new SchemaValidator(Paths.Schemas).Validate("event.schema.json", e.AsObject()));
        Assert.DoesNotContain(gh.Calls, c => c[0] == "issue" && c[2] == "8");   // a fork's PR: its issue isn't even read
    }

    [Fact]
    public async Task A_merge_clears_the_attention_label_daniel_was_asked_with()
    {
        // ADR-125: #115 and #128 kept attention:needs-human after their PRs were merged, so the panel still listed them
        var gh = new MergeGh(MergedPrs, new()
        {
            [7] = ["status:ready-to-merge", "attention:needs-human"],
            [10] = ["status:needs-human"],
        });

        await new MergeWatch(gh, Rules, new EventLog(EventsPath)).RunAsync("o/shop", apply: true, new HashSet<int>(), CancellationToken.None);

        Assert.Equal(["issue", "edit", "7", "--repo", "o/shop", "--remove-label", "status:ready-to-merge", "--add-label", "status:merged", "--remove-label", "attention:needs-human"], gh.Edits.First());
        Assert.DoesNotContain("attention:needs-human", gh.Edits.ElementAt(1));   // not on the issue: nothing to remove
    }

    [Fact]
    public async Task An_issue_a_stage_runs_on_waits_for_the_next_round()
    {
        var gh = Gh();

        var steps = await new MergeWatch(gh, Rules, new EventLog(EventsPath)).RunAsync("o/shop", apply: true, new HashSet<int> { 11 }, CancellationToken.None);

        Assert.Equal([7, 10], steps.Select(s => s.Issue));
        Assert.DoesNotContain(gh.Calls, c => c[0] == "issue" && c[2] == "11");
    }

    [Fact]
    public async Task Without_apply_nothing_moves()
    {
        var gh = Gh();

        var steps = await new MergeWatch(gh, Rules, new EventLog(EventsPath)).RunAsync("o/shop", apply: false, new HashSet<int>(), CancellationToken.None);

        Assert.Equal(3, steps.Count);
        Assert.Empty(gh.Edits);
        Assert.False(File.Exists(EventsPath));
    }

    [Fact]
    public void A_merge_moves_from_every_status_a_factory_pr_can_be_in()
    {
        Assert.True(Rules.Check("in-review", "merged", "system", MergeWatch.On).Allowed);
        Assert.True(Rules.Check("ready-to-merge", "merged", "system", MergeWatch.On).Allowed);
        Assert.True(Rules.Check("in-dev", "merged", "system", MergeWatch.On).Allowed);   // merged after a review sent it back (ADR-045)
        Assert.False(Rules.Check("refining", "merged", "system", MergeWatch.On).Allowed);   // no factory PR exists before in-dev
        Assert.False(Rules.Check("ready", "merged", "system", MergeWatch.On).Allowed);
        Assert.True(Rules.Check("needs-human", "merged", "system", MergeWatch.On).Allowed);   // Daniel merged it while it waited for him (ADR-044)
        Assert.False(Rules.Check("needs-human", "in-dev", "system", MergeWatch.On).Allowed);
        Assert.False(Rules.Check("needs-human", "merged", "human", MergeWatch.On, origin: "in-review").Allowed);   // never a command
    }

    [Fact]
    public void Approve_after_a_review_escalation_never_marks_an_unmerged_pr_merged()
    {
        Assert.False(Rules.Check("needs-human", "merged", "human", "approve", origin: "in-review").Allowed);
        Assert.True(Rules.Check("needs-human", "merged", "human", "approve", origin: "ready-to-merge").Allowed);   // unchanged
    }
    // ADR-034: one tick loops, and runs stages on different issues at once

    private IReadOnlyList<TickStep> PlanWhile(TickState state, params OpenIssue[] issues) =>
        Tick.Plan("o/shop", issues, Rules, Models, new EventReader(EventsPath), state);

    private static TickState State(int parallel, Dictionary<int, string>? running = null, Dictionary<int, string>? ranAt = null) =>
        new(running ?? [], ranAt ?? [], parallel);

    [Fact]
    public void An_issue_labelled_priority_high_takes_a_slot_before_lower_numbers()
    {
        // ADR-123: Daniel put the offer sources ahead of older milestones
        var steps = PlanWhile(State(1), Issue(1, "status:refining"), Issue(2, "status:refining"), Issue(3, "status:refining", OpenIssue.PriorityLabel));

        Assert.Equal([3], steps.Where(s => s.Role is not null).Select(s => s.Issue));
        Assert.Equal([3, 1, 2], steps.Select(s => s.Issue));
    }

    [Fact]
    public void Stages_on_different_issues_start_together_up_to_the_parallel_cap()
    {
        var steps = PlanWhile(State(2), Issue(1, "status:refining"), Issue(2, "status:critique"), Issue(3, "status:refining"));

        Assert.Equal([1, 2], steps.Where(s => s.Role is not null).Select(s => s.Issue));
        var waits = Assert.Single(steps, s => s.Issue == 3);
        Assert.Null(waits.Role);
        Assert.Contains("tick_parallel", waits.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Running_stages_count_against_the_cap()
    {
        var steps = PlanWhile(State(2, running: new() { [9] = "refiner" }), Issue(1, "status:refining"), Issue(2, "status:refining"), Issue(9, "status:refining"));

        Assert.Equal([1], steps.Where(s => s.Role is not null).Select(s => s.Issue));
        Assert.Contains("still going", Assert.Single(steps, s => s.Issue == 9).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void An_issue_a_stage_started_outside_the_tick_runs_on_waits()
    {
        var steps = PlanWhile(State(2) with { Elsewhere = new HashSet<int> { 10 } }, Issue(10, "status:refining"), Issue(11, "status:refining"));

        Assert.Equal([11], steps.Where(s => s.Role is not null).Select(s => s.Issue));
        var waits = Assert.Single(steps, s => s.Issue == 10);
        Assert.Null(waits.Role);
        Assert.Contains("issue lock is held", waits.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void An_issue_lock_is_held_by_one_run_and_free_once_it_ends()
    {
        var dir = Path.Combine(_tmp, "locks");
        using (var first = IssueLock.TryTake(dir, "o/shop", 10))
        {
            Assert.NotNull(first);
            Assert.Null(IssueLock.TryTake(dir, "o/shop", 10));
            using (var other = IssueLock.TryTake(dir, "o/shop", 11))
            {
                Assert.NotNull(other);   // another issue is free
            }

            Assert.Equal([10], IssueLock.Held(dir, "o/shop", new HashSet<int>()));
            Assert.Empty(IssueLock.Held(dir, "o/shop", new HashSet<int> { 10 }));   // the tick's own runs are left out
            Assert.Empty(IssueLock.Held(dir, "o/other", new HashSet<int>()));
        }

        using (var again = IssueLock.TryTake(dir, "o/shop", 10))
        {
            Assert.NotNull(again);
        }

        Assert.Empty(IssueLock.Held(dir, "o/shop", new HashSet<int>()));
        Assert.Empty(IssueLock.Held(Path.Combine(_tmp, "none"), "o/shop", new HashSet<int>()));
    }

    [Fact]
    public void An_issue_runs_one_stage_at_a_time()
    {
        var step = Assert.Single(PlanWhile(State(5, running: new() { [4] = "refiner" }), Issue(4, "status:critique")));

        Assert.Null(step.Role);
    }

    [Fact]
    public void A_running_developer_counts_against_tick_max()
    {
        var steps = PlanWhile(State(5, running: new() { [5] = "developer", [6] = "developer", [7] = "developer" }), Issue(5, "status:in-dev"), Issue(6, "status:in-dev"), Issue(7, "status:in-dev"), Issue(8, "status:in-dev"), Issue(9, "status:refining"));

        Assert.Equal([(9, "refiner")], steps.Where(s => s.Role is not null).Select(s => (s.Issue, s.Role)));
        Assert.Contains("tick_max", Assert.Single(steps, s => s.Issue == 8).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void The_next_stage_starts_in_the_same_tick_once_the_status_moved()
    {
        // the refiner ran from refining and moved the issue to critique: the critic goes on at once
        var step = Assert.Single(PlanWhile(State(3, ranAt: new() { [4] = "refining" }), Issue(4, "status:critique")));

        Assert.Equal("spec_critic", step.Role);
    }

    [Fact]
    public void A_run_that_moved_nothing_doesnt_run_again_in_the_same_tick()
    {
        var step = Assert.Single(PlanWhile(State(3, ranAt: new() { [4] = "refining" }), Issue(4, "status:refining")));

        Assert.Null(step.Role);
        Assert.Contains("next tick", step.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void The_configured_parallel_cap_is_read_and_leaves_room_beside_development()
    {
        var budgets = BudgetsConfig.Load(Path.Combine(Paths.Config, "budgets.yml"));

        Assert.InRange(budgets.RateLimits.TickParallel, 2, 5);
        Assert.True(Models.Roles["developer"].TickMax < budgets.RateLimits.TickParallel);   // development never takes every slot (ADR-077)
    }

    [Fact]
    public async Task Events_appended_at_once_stay_whole_lines()
    {
        var log = new EventLog(EventsPath);

        await Task.WhenAll(Enumerable.Range(1, 40).Select(i => Task.Run(() => log.Append(new StageEvent
        {
            Ts = DateTimeOffset.UtcNow,
            Repo = "o/shop",
            Issue = i,
            Stage = "refiner",
            Actor = "refiner",
            Outcome = "done",
        }))));

        var lines = File.ReadAllLines(EventsPath);
        Assert.Equal(40, lines.Length);
        Assert.All(lines, l => Assert.NotNull(JsonNode.Parse(l)));
    }

    [Fact]
    public async Task Git_setup_runs_one_at_a_time()
    {
        var inside = 0;
        var most = 0;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => SandboxGit.SerialAsync(async () =>
        {
            most = Math.Max(most, Interlocked.Increment(ref inside));
            await Task.Delay(5);
            Interlocked.Decrement(ref inside);
        }, CancellationToken.None))));

        Assert.Equal(1, most);
    }

    [Fact]
    public async Task Each_stage_line_names_its_issue_and_other_lines_stay_as_they_are()
    {
        var lines = new IssueLines();
        using var text = new StringWriter();
        var writer = lines.Wrap(text);

        writer.WriteLine("tick line");
        await Task.WhenAll(
            Task.Run(() =>
            {
                using var mark = lines.For(9);
                writer.WriteLine("refiner done\nsecond line");
            }),
            Task.Run(() =>
            {
                using var mark = lines.For(12);
                writer.WriteLine("critic done");
            }));

        var written = text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal("tick line", written[0]);
        Assert.Contains("#9 refiner done", written);
        Assert.Contains("#9 second line", written);
        Assert.Contains("#12 critic done", written);
    }
}
