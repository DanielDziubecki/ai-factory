using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Xunit;

namespace Factory.Core.Tests;

// ADR-037: a half-done label move is put back the way the factory's event log recorded it.

public sealed class StatusRepairTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private static readonly ModelsConfig Models = ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml"));
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-repair-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private string EventsPath => Path.Combine(_tmp, "events.jsonl");

    private sealed class Gh(int exit = 0) : IGh
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add(args);
            return Task.FromResult(new AgentResult(exit, "", exit == 0 ? "" : "GraphQL: Something went wrong", false, TimeSpan.Zero));
        }
    }

    private void Moved(int issue, string from, string to, string repo = "o/shop", string stage = "spec_critic") => new EventLog(EventsPath).Append(new StageEvent
    {
        Ts = DateTimeOffset.UtcNow,
        Repo = repo,
        Issue = issue,
        Stage = stage,
        Actor = stage,
        Outcome = "approve",
        FromStatus = from,
        ToStatus = to,
    });

    private static OpenIssue Issue(int number, params string[] labels) => new(number, labels);

    private StatusRepair Repair(IGh gh) => new(gh, Rules, new EventLog(EventsPath));

    private IReadOnlyList<JsonObject> History => new EventReader(EventsPath).All();

    [Fact]
    public async Task An_issue_that_lost_its_status_gets_the_recorded_one_back()
    {
        Moved(12, "critique", "ready");
        var gh = new Gh();

        var step = Assert.Single(await Repair(gh).RunAsync("o/shop", [Issue(12, "source:plan", "type:feature")], apply: true, CancellationToken.None));

        Assert.Equal("ready", step.To);
        var edit = Assert.Single(gh.Calls);
        Assert.Equal(["issue", "edit", "12", "--repo", "o/shop", "--add-label", "status:ready"], edit);
        var repaired = History[^1];
        Assert.Equal(StatusRepair.Stage, repaired["stage"]?.ToString());
        Assert.Equal("system", repaired["actor"]?.ToString());
        Assert.Equal("ready", repaired["to_status"]?.ToString());
        Assert.Null(repaired["model"]);   // not a stage run against the daily limit
    }

    [Fact]
    public async Task Extra_status_labels_go_when_one_of_them_is_the_recorded_one()
    {
        Moved(12, "critique", "ready");
        var gh = new Gh();

        var step = Assert.Single(await Repair(gh).RunAsync("o/shop", [Issue(12, "status:critique", "status:ready")], apply: true, CancellationToken.None));

        Assert.False(step.Add);
        Assert.Equal(["issue", "edit", "12", "--repo", "o/shop", "--remove-label", "status:critique"], Assert.Single(gh.Calls));
    }

    [Fact]
    public void One_status_label_is_left_alone_even_when_it_differs_from_the_log()
    {
        Moved(12, "critique", "ready");

        Assert.Empty(Repair(new Gh()).Plan("o/shop", [Issue(12, "status:needs-human")], History));   // a human moved it
    }

    [Fact]
    public void Several_labels_without_the_recorded_one_wait_for_a_human()
    {
        Moved(12, "critique", "ready");

        Assert.Empty(Repair(new Gh()).Plan("o/shop", [Issue(12, "status:in-dev", "status:refining")], History));
    }

    [Fact]
    public void Issues_the_factory_never_moved_and_other_repos_are_not_its_to_repair()
    {
        Moved(12, "critique", "ready", repo: "o/other");

        Assert.Empty(Repair(new Gh()).Plan("o/shop", [Issue(12), Issue(13)], History));
    }

    [Fact]
    public void The_last_recorded_move_wins()
    {
        Moved(12, "refining", "critique");
        Moved(12, "critique", "ready");

        Assert.Equal("ready", Assert.Single(Repair(new Gh()).Plan("o/shop", [Issue(12)], History)).To);
    }

    [Fact]
    public void An_unknown_status_in_the_log_is_never_put_on_an_issue()
    {
        Moved(12, "critique", "bogus");

        Assert.Empty(Repair(new Gh()).Plan("o/shop", [Issue(12)], History));
    }

    [Fact]
    public async Task Without_apply_nothing_changes()
    {
        Moved(12, "critique", "ready");
        var gh = new Gh();
        var before = History.Count;

        Assert.Single(await Repair(gh).RunAsync("o/shop", [Issue(12)], apply: false, CancellationToken.None));

        Assert.Empty(gh.Calls);
        Assert.Equal(before, History.Count);
    }

    [Fact]
    public async Task A_failed_edit_records_nothing()
    {
        Moved(12, "critique", "ready");
        var before = History.Count;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Repair(new Gh(exit: 1)).RunAsync("o/shop", [Issue(12)], apply: true, CancellationToken.None));

        Assert.Equal(before, History.Count);
    }

    [Fact]
    public async Task A_repair_isnt_the_stages_last_word_in_the_tick_plan()
    {
        // the review approved, then the labels broke and were repaired: it still waits for the merge
        new EventLog(EventsPath).Append(new StageEvent
        {
            Ts = DateTimeOffset.UtcNow,
            Repo = "o/shop",
            Issue = 10,
            Stage = "reviewer",
            Actor = "reviewer",
            Outcome = Tick.Approved,
        });
        Moved(10, "in-dev", "in-review", stage: "developer");
        new EventLog(EventsPath).Append(new StageEvent
        {
            Ts = DateTimeOffset.UtcNow,
            Repo = "o/shop",
            Issue = 10,
            Stage = "reviewer",
            Actor = "reviewer",
            Outcome = Tick.Approved,
        });
        await Repair(new Gh()).RunAsync("o/shop", [Issue(10)], apply: true, CancellationToken.None);

        var step = Assert.Single(Tick.Plan("o/shop", [Issue(10, "status:in-review")], Rules, Models, new EventReader(EventsPath)));

        Assert.Null(step.Role);
        Assert.Contains("human's merge", step.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_repair_event_matches_the_event_schema()
    {
        new EventLog(EventsPath).Append(new StageEvent
        {
            Ts = DateTimeOffset.UtcNow,
            Repo = "o/shop",
            Issue = 12,
            Stage = StatusRepair.Stage,
            Actor = TransitionRules.SystemActor,
            Outcome = StatusRepair.Outcome,
            ToStatus = "ready",
            Error = "it has no status label",
        });

        Assert.Empty(new SchemaValidator(Paths.Schemas).Validate("event.schema.json", History[^1]));
    }
}
