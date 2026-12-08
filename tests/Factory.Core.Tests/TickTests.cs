using System.Text.Json.Nodes;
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
    public void Only_the_spec_loop_runs_on_its_own()
    {
        var roles = Models.Roles.Where(r => r.Value.Tick).Select(r => r.Key).Order(StringComparer.Ordinal);

        Assert.Equal(["refiner", "spec_critic"], roles);
    }

    [Fact]
    public void Each_issue_gets_the_role_that_leaves_its_status()
    {
        var steps = Plan(
            Issue(3, "status:refining", "type:feature"),
            Issue(4, "status:critique"),
            Issue(5, "status:planned"),        // the scheduler's, not a role's
            Issue(6, "status:needs-human"),    // a human's
            Issue(7, "status:in-dev"),         // developer: not tick yet
            Issue(8, "status:proposed"),       // triage: not tick yet
            Issue(9, "type:chore"));           // no status

        Assert.Equal([(3, "refiner"), (4, "spec_critic")], steps.Select(s => (s.Issue, s.Role)));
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
}
