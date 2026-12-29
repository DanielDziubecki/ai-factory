using System.Text.Json.Nodes;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Factory.Core.Ui;

namespace Factory.Core.Tests;

// ADR-043: `factory ui`. The tick reads Daniel's run requests and stops; the page's data is built
// purely from the issues, the events, the plan and the run files; everything shown is masked text.

public sealed class TickUiTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private static readonly ModelsConfig Models = ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml"));
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-ui-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private EventLog Log => new(Path.Combine(_tmp, "events.jsonl"));

    private void Add(string stage, string outcome, string actor, string? model = null, string? error = null, int minutes = 0) => Log.Append(new StageEvent
    {
        Ts = T0.AddMinutes(minutes),
        Repo = "o/shop",
        Issue = 12,
        Stage = stage,
        Actor = actor,
        Model = model,
        Outcome = outcome,
        Error = error,
    });

    private TickStep Step(string status = "in-dev") =>
        Assert.Single(Tick.Plan("o/shop", [new OpenIssue(12, [$"status:{status}"])], Rules, Models, new EventReader(Log.Path),
            TickState.Idle with { Now = T0.AddMinutes(5) }));

    [Fact]
    public void A_run_request_runs_a_stage_whose_last_run_failed()
    {
        Add("developer", Tick.FailedRun, "developer", "m/x", "the answer didn't match the schema");
        Assert.Null(Step().Role);

        Add(Tick.Ui, Tick.RunRequested, Tick.Ui, minutes: 1);
        var step = Step();
        Assert.Equal("developer", step.Role);
        Assert.Contains("from the UI", step.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_request_skips_the_pause_after_a_throttled_run()
    {
        Add("developer", Tick.FailedRun, "developer", "m/x", "status 429");
        Assert.Null(Step().Role);

        Add(Tick.Ui, Tick.RunRequested, Tick.Ui, minutes: 1);
        Assert.Equal("developer", Step().Role);
    }

    [Fact]
    public void A_run_request_reviews_again_after_an_approval()
    {
        Add("reviewer", Tick.Approved, "reviewer", "m/y");
        Assert.Null(Step("in-review").Role);

        Add(Tick.Ui, Tick.RunRequested, Tick.Ui, minutes: 1);
        Assert.Equal("reviewer", Step("in-review").Role);
    }

    [Fact]
    public void The_run_that_follows_the_request_is_the_last_word_again()
    {
        Add(Tick.Ui, Tick.RunRequested, Tick.Ui);
        Add("developer", Tick.FailedRun, "developer", "m/x", "no valid output", minutes: 1);
        Assert.Null(Step().Role);
    }

    [Theory]
    [InlineData("stop_requested")]
    [InlineData("paused")]
    [InlineData("resumed")]
    public void Other_ui_events_never_release_a_failed_run(string outcome)
    {
        Add("developer", Tick.FailedRun, "developer", "m/x", "no valid output");
        Add(Tick.Ui, outcome, Tick.Ui, minutes: 1);

        var step = Step();
        Assert.Null(step.Role);
        Assert.Contains("by hand", step.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_ticks_note_that_an_issue_waits_is_not_its_last_word()
    {
        Add("developer", Tick.FailedRun, "developer", "m/x", "no valid output");
        Add("tick", "waits", "system", minutes: 1);
        Assert.Null(Step().Role);
    }

    [Fact]
    public void A_stopped_run_waits_until_Daniel_runs_it_again()
    {
        Add("developer", Tick.Stopped, Tick.Ui);
        var step = Step();
        Assert.Null(step.Role);
        Assert.Contains("stopped from the UI", step.Reason, StringComparison.Ordinal);

        Add(Tick.Ui, Tick.RunRequested, Tick.Ui, minutes: 1);
        Assert.Equal("developer", Step().Role);
    }

    [Fact]
    public void A_run_request_still_waits_for_a_running_stage_and_the_parallel_limit()
    {
        Add(Tick.Ui, Tick.RunRequested, Tick.Ui);
        var busy = new TickState(new Dictionary<int, string> { [12] = "developer" }, new Dictionary<int, string>(), 3);
        Assert.Null(Assert.Single(Tick.Plan("o/shop", [new OpenIssue(12, ["status:in-dev"])], Rules, Models, new EventReader(Log.Path), busy)).Role);

        var full = new TickState(new Dictionary<int, string> { [1] = "refiner" }, new Dictionary<int, string>(), 1);
        var step = Assert.Single(Tick.Plan("o/shop", [new OpenIssue(12, ["status:in-dev"])], Rules, Models, new EventReader(Log.Path), full));
        Assert.Null(step.Role);
        Assert.Contains("tick_parallel", step.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_request_on_a_status_no_tick_role_leaves_starts_nothing()
    {
        Add(Tick.Ui, Tick.RunRequested, Tick.Ui);
        Assert.Empty(Tick.Plan("o/shop", [new OpenIssue(12, ["status:needs-human"])], Rules, Models, new EventReader(Log.Path), TickState.Idle));
    }

    [Fact]
    public void Ui_events_are_no_stage_runs_against_the_daily_limit()
    {
        Add(Tick.Ui, Tick.RunRequested, Tick.Ui);
        Add(Tick.Ui, "paused", Tick.Ui);
        Assert.True(new EventReader(Log.Path).WithinDailyRuns(1, T0));
    }
}

public sealed class FactoryControlTests : IDisposable
{
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-control-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private FactoryControl Control => new(Path.Combine(_tmp, "control"));

    [Fact]
    public void Pause_and_resume_leave_and_remove_one_file()
    {
        Assert.False(Control.Paused);
        Control.Resume();   // nothing to resume: no error
        Control.Pause();
        Assert.True(Control.Paused);
        Control.Resume();
        Assert.False(Control.Paused);
    }

    [Fact]
    public void A_stop_request_is_read_once()
    {
        Assert.Empty(Control.TakeStops());
        Control.RequestStop(12);
        Control.RequestStop(9);
        Control.RequestStop(12);
        Assert.Equal([new StopRequest("", 9), new StopRequest("", 12)], Control.TakeStops());
        Assert.Empty(Control.TakeStops());
    }

    [Fact]
    public void A_stop_names_its_product_and_products_with_dashes_keep_them()
    {
        Control.RequestStop("job-radar", 12);
        Control.RequestStop("shop", 12);
        Control.RequestStop(3);
        Assert.Equal([new StopRequest("", 3), new StopRequest("job-radar", 12), new StopRequest("shop", 12)], Control.TakeStops());
        Assert.Throws<ArgumentException>(() => Control.RequestStop("../x", 1));
    }

    [Fact]
    public void A_stop_file_with_a_bad_product_name_is_dropped()
    {
        Directory.CreateDirectory(Control.Directory);
        File.WriteAllText(Path.Combine(Control.Directory, "stop-Shop-4"), "");
        File.WriteAllText(Path.Combine(Control.Directory, "stop-x-4"), "");   // one letter: no product name
        Assert.Empty(Control.TakeStops());
    }

    [Fact]
    public void A_product_pause_holds_that_product_only_and_the_factory_pause_holds_all()
    {
        Assert.False(Control.PausedFor("job-radar"));
        Control.Pause("job-radar");
        Assert.True(Control.ProductPaused("job-radar"));
        Assert.True(Control.PausedFor("job-radar"));
        Assert.False(Control.PausedFor("shop"));
        Assert.False(Control.Paused);

        Control.Pause();
        Assert.True(Control.PausedFor("shop"));
        Assert.False(Control.ProductPaused("shop"));

        Control.Resume();
        Control.Resume("job-radar");
        Assert.False(Control.PausedFor("job-radar"));
        Assert.Throws<ArgumentException>(() => Control.Pause("../etc"));
    }

    [Fact]
    public void The_running_list_carries_each_stages_product_and_an_old_file_reads_as_none()
    {
        var since = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
        Control.WriteRunning([new RunningStage(9, "developer", since, "job-radar"), new RunningStage(9, "refiner", since, "shop")]);
        Assert.Equal([new RunningStage(9, "developer", since, "job-radar"), new RunningStage(9, "refiner", since, "shop")], Control.ReadRunning());

        File.WriteAllText(Path.Combine(Control.Directory, "running.json"), """[{"issue":4,"role":"reviewer","since":"2026-12-14T10:00:00+00:00"}]""");
        Assert.Equal([new RunningStage(4, "reviewer", since)], Control.ReadRunning());
    }

    [Fact]
    public void A_stop_file_that_names_no_issue_is_dropped()
    {
        Directory.CreateDirectory(Control.Directory);
        File.WriteAllText(Path.Combine(Control.Directory, "stop-abc"), "");
        File.WriteAllText(Path.Combine(Control.Directory, "stop--1"), "");
        Assert.Empty(Control.TakeStops());
        Assert.Empty(Directory.GetFiles(Control.Directory, "stop-*"));
        Assert.Throws<ArgumentOutOfRangeException>(() => Control.RequestStop(0));
    }

    [Fact]
    public void The_running_list_goes_through_a_file()
    {
        Assert.Empty(Control.ReadRunning());
        var since = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
        Control.WriteRunning([new RunningStage(9, "developer", since), new RunningStage(12, "reviewer", since.AddMinutes(3))]);
        Assert.Equal([new RunningStage(9, "developer", since), new RunningStage(12, "reviewer", since.AddMinutes(3))], Control.ReadRunning());

        Control.WriteRunning([]);
        Assert.Empty(Control.ReadRunning());
    }

    [Fact]
    public void A_broken_running_file_reads_as_nothing_running()
    {
        Directory.CreateDirectory(Control.Directory);
        File.WriteAllText(Path.Combine(Control.Directory, "running.json"), "{not json");
        Assert.Empty(Control.ReadRunning());
    }
}

public sealed class DashboardTests
{
    private const string Repo = "o/shop";
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private static readonly DashboardLimits Limits = new(40, 3, 15, 150);
    private static readonly IReadOnlyList<string> Order = ["planned", "refining", "critique", "ready", "in-dev", "in-review", "ready-to-merge", "needs-human"];

    private static JsonObject E(int issue, string stage, string outcome, int minutesAgo, string? from = null, string? to = null, string? model = null,
        double? cost = null, string? error = null, string? reason = null, string? langfuse = null, int? pr = null, string repo = Repo)
    {
        var e = new JsonObject
        {
            ["ts"] = Now.AddMinutes(-minutesAgo).ToString("O"),
            ["repo"] = repo,
            ["issue"] = issue,
            ["stage"] = stage,
            ["actor"] = stage,
            ["outcome"] = outcome,
        };
        void Set(string key, JsonNode? value)
        {
            if (value is not null)
            {
                e[key] = value;
            }
        }

        Set("from_status", from);
        Set("to_status", to);
        Set("model", model);
        Set("cost_usd", cost);
        Set("error", error);
        Set("reason", reason);
        Set("langfuse_url", langfuse);
        Set("pr", pr);
        return e;
    }

    internal static DashboardView Build(IReadOnlyList<StatusIssue> issues, IReadOnlyList<JsonObject> events, IReadOnlyList<TickStep>? plan = null,
        IReadOnlyList<RunningStage>? running = null, bool tickRunning = true, bool paused = false, IReadOnlyList<OpenPr>? prs = null,
        IReadOnlyList<LiveRun>? runs = null, IReadOnlyList<StatusIssue>? closed = null, bool mergeGate = false,
        Dictionary<int, IReadOnlyList<int>>? planDeps = null) =>
        Dashboard.Build(new DashboardInput
        {
            Repo = Repo,
            Now = Now,
            Issues = issues,
            Closed = closed ?? [],
            PlanDependencies = planDeps ?? [],
            MergeGate = mergeGate,
            Events = events,
            Plan = plan ?? [],
            Running = running ?? [],
            TickRunning = tickRunning,
            Paused = paused,
            Prs = prs ?? [],
            Runs = runs ?? [],
            StatusOrder = Order,
            Limits = Limits,
        });

    private static StatusIssue I(int n, string status, string title = "a ticket", params string[] more) =>
        new(n, title, [$"status:{status}", .. more]);

    [Fact]
    public void Each_open_issue_is_a_work_row_running_due_for_you_or_waiting()
    {
        var view = Build(
            [I(1, "in-dev"), I(2, "refining"), I(3, "needs-human"), I(4, "planned"), I(5, "critique")],
            [E(3, "spec_critic", "escalate", 30, "critique", "needs-human")],
            plan: [new TickStep(2, "refiner", "status:refining"), new TickStep(5, null, "its last spec_critic run crashed; it runs again after 12:20 UTC")],
            running: [new RunningStage(1, "developer", Now.AddMinutes(-12))]);

        var rows = view.Pipeline.ToDictionary(r => r.Issue);
        Assert.Equal(("running", "developer"), (rows[1].State, rows[1].Role));
        Assert.Contains("12m", rows[1].Why, StringComparison.Ordinal);
        Assert.True(rows[1].CanStop);
        Assert.False(rows[1].CanRun);
        Assert.Equal("due", rows[2].State);
        Assert.True(rows[2].CanRun);
        Assert.Equal("you", rows[3].State);
        Assert.False(rows[3].CanRun);
        Assert.Equal("waiting", rows[4].State);
        Assert.Contains("scheduler", rows[4].Why, StringComparison.Ordinal);
        Assert.Equal("waiting", rows[5].State);
        Assert.Contains("crashed", rows[5].Why, StringComparison.Ordinal);
        Assert.True(rows[5].CanRun);   // "retry now" past ADR-038's pause
    }

    [Theory]
    [InlineData(true)]    // ADR-079: a "Waits for: #5" line in its body
    [InlineData(false)]   // ADR-155: its plan depends_on resolves to #5
    public void An_in_dev_issue_that_waits_for_an_unmerged_one_is_a_waiting_row_that_names_it(bool bodyLine)
    {
        var paths = FactoryPaths.Discover(AppContext.BaseDirectory);
        var models = ModelsConfig.Load(Path.Combine(paths.Config, "models.yml"));
        var issues = new[] { I(8, "in-dev") with { WaitsFor = bodyLine ? [5] : [] }, I(5, "in-review") };
        var open = issues.Select(i => new OpenIssue(i.Number, i.Labels) { WaitsFor = i.WaitsFor, PlanDependsOn = bodyLine ? [] : i.Number == 8 ? [5] : [] }).ToList();
        var plan = Tick.Plan(Repo, open, TransitionRules.Load(paths), models, new EventReader(Path.Combine(AppContext.BaseDirectory, "no-events.jsonl")));

        var view = Build(issues, [], plan: plan);

        var row = view.Pipeline.Single(r => r.Issue == 8);
        Assert.Equal("waiting", row.State);
        Assert.Contains("waits for #5", row.Why, StringComparison.Ordinal);
        Assert.Empty(view.WaitsForYou);
    }

    [Fact]
    public void An_issue_no_lane_will_move_says_so_in_its_row_and_in_a_warning()
    {
        // ADR-154: with two products too, since the page puts the products' views together
        DashboardInput Input(string product, params int[] unclaimed) => new()
        {
            Repo = "o/" + product,
            Product = product,
            Now = Now,
            Issues = [I(4, "planned"), I(5, "planned")],
            Events = [],
            Unclaimed = unclaimed.ToHashSet(),
            StatusOrder = Order,
            Limits = Limits,
        };

        var view = Dashboard.BuildAll([Input("shop", 5), Input("blog")]);

        Assert.Equal(Dashboard.UnclaimedWhy, view.Pipeline.Single(r => r.Product == "shop" && r.Issue == 5).Why);
        Assert.All(view.Pipeline.Where(r => r.Product != "shop" || r.Issue != 5), r => Assert.Contains("waits for the scheduler", r.Why, StringComparison.Ordinal));
        Assert.Equal("nothing picks up shop #5: in no plan and never accepted by triage", Assert.Single(view.Overall.Warnings, w => w.StartsWith("nothing picks up", StringComparison.Ordinal)));
        Assert.DoesNotContain(Dashboard.BuildAll([Input("shop")]).Overall.Warnings, w => w.StartsWith("nothing picks up", StringComparison.Ordinal));
    }

    [Fact]
    public void Each_product_gets_its_own_eta_and_the_page_the_whole_factorys()
    {
        // ADR-159: shop's three merges each took a 2 h spec and a 3 h build; blog has none, so it borrows shop's
        JsonObject Move(double hoursAgo, int issue, string from, string to) => new()
        {
            ["ts"] = Now.AddHours(-hoursAgo).ToString("O"),
            ["repo"] = "o/shop",
            ["issue"] = issue,
            ["stage"] = "system",
            ["outcome"] = "done",
            ["from_status"] = from,
            ["to_status"] = to,
        };
        List<JsonObject> events = [.. Enumerable.Range(100, 3).SelectMany(n => new[]
        {
            Move(30, n, "planned", "refining"), Move(28, n, "critique", "ready"), Move(27, n, "ready", "in-dev"), Move(24, n, "in-review", "merged"),
        })];
        var oneSlot = new DashboardLimits(40, 1, 15, 150);
        DashboardInput Input(string product, IReadOnlyList<StatusIssue> issues, Dictionary<int, IReadOnlyList<int>> deps) => new()
        {
            Repo = "o/" + product,
            Product = product,
            Now = Now,
            Issues = issues,
            Dependencies = deps,
            Events = events,
            StatusOrder = Order,
            Limits = oneSlot,
        };
        var shop = Input("shop", [I(4, "planned")], []);
        var blog = Input("blog", [I(5, "planned"), I(6, "planned")], new() { [6] = [5] });

        var view = Dashboard.BuildAll([shop, blog]);
        var single = Dashboard.Build(shop);

        Assert.Equal(5.0, view.Products.Single(p => p.Name == "shop").Eta!.P50Hours);
        Assert.Equal((10.0, true), (view.Products.Single(p => p.Name == "blog").Eta!.P50Hours!.Value, view.Products.Single(p => p.Name == "blog").Eta!.CrossProductFallback));
        Assert.Equal((15.0, 3), (view.Eta!.P50Hours!.Value, view.Eta.TicketsCounted));
        Assert.Equal(single.Eta, Assert.Single(single.Products).Eta);
        Assert.Equal(5.0, single.Eta!.P50Hours);
    }

    [Fact]
    public void Rows_follow_the_pipeline_order_and_issues_without_a_status_are_left_out()
    {
        var view = Build([I(7, "needs-human"), new StatusIssue(8, "an idea", ["type:feature"]), I(9, "planned"), I(3, "in-dev")], []);
        Assert.Equal([9, 3, 7], view.Pipeline.Select(r => r.Issue));
    }

    [Fact]
    public void A_stale_running_list_counts_only_while_a_tick_runs()
    {
        var view = Build([I(1, "in-dev")], [], plan: [new TickStep(1, "developer", "status:in-dev")],
            running: [new RunningStage(1, "developer", Now.AddMinutes(-5))], tickRunning: false);
        var row = Assert.Single(view.Pipeline);
        Assert.Equal("due", row.State);
        Assert.False(row.CanStop);
        Assert.Equal(0, view.Health.Running);
    }

    [Fact]
    public void A_paused_factory_says_a_due_stage_starts_after_resume()
    {
        var view = Build([I(2, "refining")], [], plan: [new TickStep(2, "refiner", "status:refining")], paused: true);
        Assert.True(view.Paused);
        Assert.Contains("resumed", Assert.Single(view.Pipeline).Why, StringComparison.Ordinal);
    }

    [Fact]
    public void The_time_in_a_status_is_since_the_move_into_it()
    {
        var view = Build([I(2, "critique")],
            [E(2, "refiner", "done", 50, "refining", "critique"), E(2, "spec_critic", Tick.Crashed, 10)]);
        Assert.Equal(Now.AddMinutes(-50), Assert.Single(view.Pipeline).Since);
        Assert.Null(Build([I(2, "critique")], []).Pipeline[0].Since);
    }

    [Fact]
    public void An_escalation_waits_for_you_with_its_reason_and_what_to_type()
    {
        var view = Build([I(3, "needs-human", "Salary filter") with { Author = "ddagents-ai" }],
            [E(3, "developer", "needs_human", 5, "in-dev", "needs-human", model: "m/x", error: "make check failed")]);
        var wait = Assert.Single(view.WaitsForYou);
        Assert.Equal(("escalation", "Salary filter", "make check failed"), (wait.Kind, wait.Title, wait.Why));
        Assert.Equal("ddagents-ai", wait.Author);   // who opened it, so the inbox brief can trust a writer's title (ADR-161)
        Assert.Contains("/answer", wait.Hint, StringComparison.Ordinal);
        Assert.Equal("https://github.com/o/shop/issues/3", wait.IssueUrl);
    }

    [Fact]
    public void After_the_spec_critic_escalated_approve_accepts_the_spec()
    {
        var view = Build([I(3, "needs-human")], [E(3, "spec_critic", "escalate", 5, "critique", "needs-human")]);
        Assert.StartsWith("/approve", Assert.Single(view.WaitsForYou).Hint, StringComparison.Ordinal);
        Assert.Equal("spec_critic escalated from critique: see the issue's last comment", view.WaitsForYou[0].Why);
    }

    [Fact]
    public void Without_a_recorded_origin_only_reject_is_hinted()
    {
        var wait = Assert.Single(Build([I(3, "needs-human")], []).WaitsForYou);
        Assert.StartsWith("/reject", wait.Hint, StringComparison.Ordinal);
        Assert.Null(wait.Author);   // the list gave no author
    }

    [Fact]
    public void A_closed_issue_nothing_depends_on_does_not_wait_for_you()
    {
        // a text wait ends when the issue is closed, and a ticket already being built waits for nothing
        var view = Build([I(12, "planned") with { WaitsFor = [9] }, I(13, "in-dev")], [], closed: [I(9, "ready"), I(8, "needs-human")], planDeps: new() { [13] = [8] });

        Assert.Empty(view.WaitsForYou);
    }

    [Fact]
    public void A_closed_issue_left_in_flight_waits_for_you_while_a_ticket_needs_it()
    {
        var view = Build([I(12, "planned")], [], planDeps: new() { [12] = [9, 7, 4] }, closed: [I(9, "in-dev", "OpenTelemetry baseline") with { Author = "ddagents-ai" }, I(7, "merged"), I(3, "proposed"), I(4, "rejected"), new StatusIssue(5, "no status", [])]);

        var wait = Assert.Single(view.WaitsForYou);
        Assert.Equal((9, "closed", "OpenTelemetry baseline"), (wait.Issue, wait.Kind, wait.Title));
        Assert.Equal("ddagents-ai", wait.Author);
        Assert.Contains("status:in-dev", wait.Why, StringComparison.Ordinal);
        Assert.Contains("status:merged", wait.Hint, StringComparison.Ordinal);
        Assert.Equal("https://github.com/o/shop/issues/9", wait.IssueUrl);
        Assert.Contains("#12", wait.Why, StringComparison.Ordinal);
        Assert.Equal(12, Assert.Single(view.Pipeline).Issue);   // a closed issue is no work row
    }

    [Fact]
    public void A_plan_waits_for_approve()
    {
        var wait = Assert.Single(Build([I(20, "needs-human", "Plan for shop: M1")], []).WaitsForYou);
        Assert.Equal("plan", wait.Kind);
        Assert.StartsWith("/approve", wait.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public void An_ideas_plan_the_critic_approved_waits_for_approve_or_answer()
    {
        var view = Build([I(30, "needs-human", "Saved searches")],
            [E(30, "idea_planner", "done", 20, "idea", "plan-review"), E(30, "plan_critic", "approve", 5, "plan-review", "needs-human")]);

        var wait = Assert.Single(view.WaitsForYou);
        Assert.Equal("plan", wait.Kind);
        Assert.Equal("/approve · /answer <what to change> · /reject <reason>", wait.Hint);
        Assert.Contains("approved the plan for your idea", wait.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void An_idea_the_planner_escalated_waits_for_an_answer()
    {
        var wait = Assert.Single(Build([I(31, "needs-human", "Dark mode")], [E(31, "idea_planner", "escalate", 5, "idea", "needs-human")]).WaitsForYou);
        Assert.Equal("escalation", wait.Kind);
        Assert.StartsWith("/answer", wait.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public void An_idea_and_its_plan_review_are_due_for_their_roles()
    {
        var view = Build([I(32, "idea"), I(33, "plan-review")], [],
            plan: [new TickStep(32, "idea_planner", "status:idea"), new TickStep(33, "plan_critic", "status:plan-review")]);

        Assert.All(view.Pipeline, r => Assert.Equal("due", r.State));
    }

    [Fact]
    public void An_approved_review_waits_for_your_merge_of_its_pr()
    {
        var view = Build([I(9, "in-review")], [E(9, "reviewer", Tick.Approved, 5, model: "m/y")],
            prs: [new OpenPr(27, "factory/9-dedup-offers"), new OpenPr(30, "someone/else")]);
        var wait = Assert.Single(view.WaitsForYou);
        Assert.Equal(("merge", 27, "https://github.com/o/shop/pull/27"), (wait.Kind, wait.Pr, wait.PrUrl));
        Assert.Contains("PR #27", wait.Hint, StringComparison.Ordinal);
        Assert.Equal(27, Assert.Single(view.Pipeline).Pr);
    }

    [Fact]
    public void An_approved_pr_the_merge_gate_covers_doesnt_wait_for_you() =>   // ADR-151: its CI may still run
        Assert.Empty(Build([I(9, "in-review")], [E(9, "reviewer", Tick.Approved, 5, model: "m/y")], mergeGate: true).WaitsForYou);

    [Fact]
    public void A_pr_the_merge_gate_held_waits_for_you_with_its_reason()
    {
        var view = Build([I(9, "ready-to-merge", "t", "attention:needs-human")],
            [E(9, "merge_gate", "held", 5, reason: "tier high: src/Auth.cs")]);
        Assert.Contains("tier high", Assert.Single(view.WaitsForYou).Why, StringComparison.Ordinal);
    }

    [Fact]
    public void The_pr_comes_from_the_events_when_no_factory_branch_is_open()
    {
        Assert.Equal(41, Build([I(9, "in-dev")], [E(9, "developer", "pr_opened", 5, pr: 41)]).Pipeline[0].Pr);
    }

    [Theory]
    [InlineData("factory/9-dedup", 9)]
    [InlineData("factory/12", 12)]
    [InlineData("factory/x-1", null)]
    [InlineData("feature/9-x", null)]
    [InlineData("factory/0-x", null)]
    public void A_factory_branch_names_its_issue(string branch, int? issue) => Assert.Equal(issue, new OpenPr(1, branch).Issue);

    [Fact]
    public void Cost_adds_up_per_ticket_today_and_this_month()
    {
        var events = new[]
        {
            E(1, "refiner", "done", 60 * 24 * 20, model: "m", cost: 9.0),   // last month (2026-11-24)
            E(1, "refiner", "done", 60 * 13, model: "m", cost: 1.5),         // this month, yesterday
            E(1, "spec_critic", "done", 30, model: "m", cost: 0.25),
            E(2, "refiner", "done", 20, model: "m", cost: 0.5),
            E(2, "refiner", "done", 10, model: "m", cost: 0.5, repo: "o/other"),
        };
        var view = Build([I(1, "critique"), I(2, "critique")], events);
        Assert.Equal(10.75, view.Pipeline.Single(r => r.Issue == 1).CostUsd, 6);
        Assert.Equal(0.75, view.Health.CostToday, 6);
        Assert.Equal(2.25, view.Health.CostMonth, 6);
        Assert.Equal((15.0, 150.0), (view.Health.PerTicketUsd, view.Health.MonthlyUsd));
    }

    [Fact]
    public void Health_counts_runs_today_crashes_throttles_and_failures()
    {
        var events = new[]
        {
            E(1, "refiner", "done", 30, model: "m"),
            E(1, "refiner", "needs_human", 20, model: "m", error: "status 429 rate limit"),
            E(2, "developer", "needs_human", 15, model: "m", error: "no valid output"),
            E(2, "developer", Tick.Crashed, 10),
            E(2, Tick.Ui, Tick.RunRequested, 5),
            E(0, Tick.Ui, "paused", 4),
            E(3, "refiner", "done", 60 * 30, model: "m"),
        };
        var h = Build([], events).Health;
        Assert.Equal((3, 40), (h.RunsToday, h.RunsPerDay));
        Assert.Equal((1, 1, 1), (h.Crashes24h, h.Throttled24h, h.Failed24h));
        Assert.Equal(Now.AddMinutes(-4), h.LastEvent);
    }

    [Fact]
    public void Untrusted_text_is_masked_on_one_line_and_cut()
    {
        var secret = "ghp_" + new string('a', 36);
        var view = Build([I(3, "needs-human", "Fix \u001b[31mred\u001b[0m\nnow " + secret)],
            [E(3, "developer", "needs_human", 5, "in-dev", "needs-human", model: "m", error: "boom " + secret + "\r\n" + new string('x', 2000))]);
        var title = Assert.Single(view.Pipeline).Title;
        Assert.DoesNotContain(secret, title, StringComparison.Ordinal);
        Assert.Contains("[masked]", title, StringComparison.Ordinal);
        Assert.DoesNotContain(title, char.IsControl);
        var why = Assert.Single(view.WaitsForYou).Why;
        Assert.DoesNotContain(secret, why, StringComparison.Ordinal);
        Assert.True(why.Length <= Dashboard.TextMax);
        var detail = view.Events[0].Detail!;
        Assert.DoesNotContain(secret, detail, StringComparison.Ordinal);
        Assert.DoesNotContain(detail, char.IsControl);
    }

    [Theory]
    [InlineData("https://cloud.langfuse.com/project/p/traces/abc", true)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("http://cloud.langfuse.com/x", false)]
    [InlineData("/relative", false)]
    [InlineData("https://ok.example/\nx", false)]
    public void Only_https_links_the_factory_recorded_are_shown(string url, bool shown)
    {
        var view = Build([I(2, "critique")], [E(2, "refiner", "done", 5, langfuse: url)]);
        Assert.Equal(shown, view.Pipeline[0].LangfuseUrl is not null);
        Assert.Equal(shown, view.Events[0].LangfuseUrl is not null);
    }

    [Fact]
    public void Events_show_newest_first_for_this_repo_only_and_tolerate_odd_lines()
    {
        var odd = new JsonObject { ["repo"] = Repo, ["stage"] = "tick", ["outcome"] = "waits" };   // no issue, no ts (the audit's records may differ)
        var view = Build([], [E(1, "refiner", "done", 9), E(1, "refiner", "done", 8, repo: "o/other"), odd, E(2, "scheduler", "picked", 1, "planned", "refining")]);
        Assert.Equal([2, null, 1], view.Events.Select(e => e.Issue));
        Assert.Equal("planned → refining", view.Events[0].Move);
    }

    [Fact]
    public void A_live_run_is_one_the_tick_runs_or_one_written_lately()
    {
        LiveRun Run(int issue, int startedAgo, int writtenAgo, bool ended = false) => new()
        {
            Issue = issue,
            Role = "developer",
            Started = Now.AddMinutes(-startedAgo),
            LastWrite = Now.AddMinutes(-writtenAgo),
            Ended = ended,
        };
        var view = Build([], [], running: [new RunningStage(1, "developer", Now.AddMinutes(-30))],
            runs: [Run(1, 30, 10), Run(2, 5, 0), Run(3, 60, 40), Run(4, 3, 0, ended: true)]);
        var agents = view.Agents.ToDictionary(a => a.Issue!.Value);
        Assert.True(agents[1].Running);
        Assert.Equal(30, agents[1].Minutes);
        Assert.True(agents[2].Running);
        Assert.False(agents[3].Running);
        Assert.Equal(20, agents[3].Minutes);
        Assert.False(agents[4].Running);
        Assert.Equal([4, 2, 1, 3], view.Agents.Select(a => a.Issue!.Value));
    }

    [Fact]
    public void A_failed_github_read_is_said_masked()
    {
        var view = Dashboard.Build(new DashboardInput
        {
            Repo = Repo,
            Now = Now,
            Issues = [],
            Events = [],
            Limits = Limits,
            GitHubError = "gh failed: bad token ghp_" + new string('b', 36),
        });
        Assert.Contains("[masked]", view.GitHubError, StringComparison.Ordinal);
    }

    [Fact]
    public void The_limits_come_from_budgets_yml_and_a_missing_key_is_no_limit()
    {
        var paths = FactoryPaths.Discover(AppContext.BaseDirectory);
        var limits = DashboardLimits.Parse(File.ReadAllText(Path.Combine(paths.Config, "budgets.yml")));
        Assert.Equal((1000, 4, 100.0, 5000.0), (limits.StageRunsPerDay, limits.TickParallel, limits.PerTicketUsd, limits.MonthlyUsd));
        Assert.Equal((3, 5), (limits.WipRefining, limits.WipInDev));
        Assert.Equal(new DashboardLimits(0, 1, 0, 0) { WipInDev = 2 }, DashboardLimits.Parse("rate_limits:\n  wip_in_dev: 2\n"));
        Assert.Equal((0, 0), (DashboardLimits.Parse("rate_limits:\n  tick_parallel: 2\n").WipRefining, DashboardLimits.Parse("").WipInDev));
        Assert.True(limits.FailureRate1h > 0);
        Assert.True(limits.MinRuns1h > 0);
        Assert.Equal(0.8, limits.MonthlyAlertAt, 6);
        Assert.Equal(TimeSpan.FromMinutes(30), limits.RetryAfter);
    }

    [Fact]
    public void A_stage_with_a_growing_run_file_counts_as_running_though_the_ticks_list_leaves_it_out()
    {
        // ADR-089: the tick before a pull finishes #63 and #70 but no longer lists them; the panel said 1/4 with 3 agents at work
        LiveRun Run(int issue, int quietMinutes, bool ended = false) => new()
        {
            Issue = issue,
            Role = "developer",
            Model = "m",
            Started = Now.AddMinutes(-20),
            LastWrite = Now.AddMinutes(-quietMinutes),
            Ended = ended,
            Product = "shop",
        };
        var view = Dashboard.Build(new DashboardInput
        {
            Repo = Repo,
            Product = "shop",
            Now = Now,
            Issues = [I(62, "in-review"), I(63, "in-dev"), I(70, "in-dev"), I(71, "in-dev"), I(72, "in-dev")],
            Events = [],
            Plan = [],
            Running = [new RunningStage(62, "reviewer", Now.AddMinutes(-1), "shop")],
            Runs = [Run(63, 0), Run(70, 1), Run(71, 5), Run(72, 0, ended: true)],   // 71 went quiet, 72 ended
            TickRunning = true,
            StatusOrder = Order,
            Limits = Limits,
            TickLogWritten = Now.AddMinutes(-1),
        });

        Assert.Equal(3, view.Health.Running);
        Assert.Equal([62, 63, 70], view.Pipeline.Where(r => r.State == "running").Select(r => r.Issue).Order());
    }

    [Fact]
    public void A_stage_whose_issue_lock_is_held_counts_as_running_though_no_tick_lists_it_and_its_run_file_is_quiet()
    {
        // ADR-119: #72 and #115 ran their checks under ticks that no longer listed them; the panel said "Idle, 0/4" with 4 at work
        LiveRun Run(int issue, string role) => new()
        {
            Issue = issue,
            Role = role,
            Model = "m",
            Started = Now.AddMinutes(-30),
            LastWrite = Now.AddMinutes(-20),
            Product = "shop",
        };
        var view = Dashboard.Build(new DashboardInput
        {
            Repo = Repo,
            Product = "shop",
            Now = Now,
            Issues = [I(72, "in-dev"), I(115, "in-dev"), I(116, "in-dev")],
            Events = [],
            Plan = [],
            Running = [],
            Runs = [Run(72, "developer"), Run(116, "developer")],   // 116 is quiet and its lock is free: done
            Locked = new HashSet<int> { 72, 115 },
            TickRunning = false,
            StatusOrder = Order,
            Limits = Limits,
            TickLogWritten = Now.AddMinutes(-1),
        });

        Assert.Equal(2, view.Health.Running);
        Assert.Equal([72, 115], view.Pipeline.Where(r => r.State == "running").Select(r => r.Issue).Order());
    }

    private static Overall Overall(IReadOnlyList<JsonObject> events, bool paused = false, IReadOnlyList<RunningStage>? running = null,
        IReadOnlyList<StatusIssue>? issues = null, IReadOnlyList<TickStep>? plan = null, DashboardLimits? limits = null,
        DateTimeOffset? tickLog = null, string? githubError = null, bool noTickLog = false) =>
        Dashboard.Build(new DashboardInput
        {
            Repo = Repo,
            Now = Now,
            Issues = issues ?? [],
            Events = events,
            Plan = plan ?? [],
            Running = running ?? [],
            TickRunning = true,
            Paused = paused,
            StatusOrder = Order,
            Limits = limits ?? Limits,
            TickLogWritten = noTickLog ? null : tickLog ?? Now.AddMinutes(-1),
            GitHubError = githubError,
        }).Overall;

    [Fact]
    public void An_idle_factory_says_what_starts_next_and_what_waits_for_you()
    {
        var o = Overall([E(3, "spec_critic", "escalate", 5, "critique", "needs-human")],
            issues: [I(2, "refining"), I(3, "needs-human")], plan: [new TickStep(2, "refiner", "status:refining")]);
        Assert.Equal("idle", o.State);
        Assert.Equal("Idle: 1 stage starts at the next round; 1 waits for you", o.Headline);
        Assert.Empty(o.Holds);

        Assert.Equal("Idle: nothing to run", Overall([]).Headline);
    }

    [Fact]
    public void Idle_with_free_slots_says_what_each_issue_waits_for_you_first()
    {
        var o = Overall([E(3, "spec_critic", "escalate", 5, "critique", "needs-human")],
            issues: [I(57, "plan-review"), I(3, "needs-human")],
            plan: [new TickStep(57, null, "its last plan_critic run was throttled by the provider; it runs again after 19:45 UTC")]);

        Assert.Equal("idle", o.State);
        Assert.Equal("3 of 3 slots free: every issue in the pipeline waits for something", o.Why[0]);
        Assert.StartsWith("#3 (needs-human): waits for you: ", o.Why[1], StringComparison.Ordinal);
        Assert.Equal("#57 (plan-review): its last plan_critic run was throttled by the provider; it runs again after 19:45 UTC", o.Why[2]);
        Assert.Equal(3, o.Why.Count);
    }

    [Fact]
    public void No_reasons_while_stages_are_due_or_every_slot_runs_and_an_empty_pipeline_says_so()
    {
        Assert.Empty(Overall([], issues: [I(2, "refining")], plan: [new TickStep(2, "refiner", "status:refining")]).Why);
        Assert.Empty(Overall([], issues: [I(1, "in-dev"), I(2, "in-dev"), I(4, "in-dev")],
            running: [new RunningStage(1, "developer", Now), new RunningStage(2, "developer", Now), new RunningStage(4, "developer", Now)]).Why);

        Assert.Equal(["3 of 3 slots free and no issue in the pipeline: new work starts from an idea or an approved plan"], Overall([]).Why);
    }

    [Fact]
    public void Working_below_the_limit_names_what_the_free_slots_wait_for()
    {
        var o = Overall([], issues: [I(1, "in-dev"), I(58, "planned")], running: [new RunningStage(1, "developer", Now)]);
        Assert.Equal("working", o.State);
        Assert.Equal("2 of 3 slots free: every issue in the pipeline waits for something", o.Why[0]);
        Assert.Contains(o.Why, w => w.StartsWith("#58 (planned): ", StringComparison.Ordinal));
    }

    [Fact]
    public void A_long_list_names_the_first_issues_and_counts_the_rest()
    {
        var rows = Enumerable.Range(1, Dashboard.WhyMax + 3)
            .Select(n => new PipelineRow(n, "t", "planned", "waiting", "w", null, null, "u", null, null, null, 0, false, false)).ToList();
        var why = Dashboard.IdleWhy(rows, running: 0, parallel: 4);
        Assert.Equal(Dashboard.WhyMax + 2, why.Count);
        Assert.Equal("and 3 more", why[^1]);
    }

    [Fact]
    public void A_rejected_issue_is_no_reason_for_free_slots()
    {
        var rows = new List<PipelineRow>
        {
            new(110, "t", "rejected", "waiting", "no stage leaves status:rejected", null, null, "u", null, null, null, 0, false, false),
            new(58, "t", "planned", "waiting", "w", null, null, "u", null, null, null, 0, false, false),
        };
        var why = Dashboard.IdleWhy(rows, running: 0, parallel: 4);
        Assert.DoesNotContain(why, w => w.Contains("#110", StringComparison.Ordinal));
        Assert.Contains(why, w => w.StartsWith("#58 ", StringComparison.Ordinal));
    }

    [Fact]
    public void A_running_stage_makes_it_working()
    {
        var o = Overall([], issues: [I(1, "in-dev"), I(2, "refining")], running: [new RunningStage(1, "developer", Now.AddMinutes(-3))],
            plan: [new TickStep(2, "refiner", "status:refining")]);
        Assert.Equal(("working", "Working: 1 stage running, 1 due next"), (o.State, o.Headline));
    }

    [Fact]
    public void Paused_wins_over_everything_and_says_running_stages_finish()
    {
        var o = Overall([], paused: true, issues: [I(1, "in-dev")], running: [new RunningStage(1, "developer", Now.AddMinutes(-3))],
            tickLog: Now.AddHours(-1));
        Assert.Equal("paused", o.State);
        Assert.Contains("1 running stage finishes", o.Headline, StringComparison.Ordinal);
        Assert.Single(o.Holds);   // the silent tick is still said
    }

    [Fact]
    public void The_daily_limit_blocks_and_warns_when_near()
    {
        var limits = new DashboardLimits(5, 3, 0, 0);
        var runs = Enumerable.Range(1, 5).Select(i => E(1, "refiner", "done", i, model: "m")).ToList();
        var blocked = Overall(runs, limits: limits);
        Assert.Equal("blocked", blocked.State);
        Assert.Contains("5 of 5 stage runs today", Assert.Single(blocked.Holds), StringComparison.Ordinal);

        // another product's runs count too: the limit is the factory's, not the repo's
        var near = Overall([.. runs.Take(3), E(1, "refiner", "done", 1, model: "m", repo: "o/other")], limits: limits);
        Assert.Equal("idle", near.State);
        Assert.Contains("daily limit is near", Assert.Single(near.Warnings), StringComparison.Ordinal);

        // refusals and the tick's own lines are no runs
        Assert.Equal("idle", Overall([.. runs.Take(4), E(1, "refiner", "budget_exceeded", 1, model: "m")], limits: limits with { StageRunsPerDay = 5 }).State);
    }

    [Fact]
    public void The_monthly_budget_blocks_at_100_percent_and_warns_at_the_alert_share()
    {
        var limits = new DashboardLimits(0, 3, 0, 10);
        Assert.Equal("blocked", Overall([E(1, "refiner", "done", 30, model: "m", cost: 10.5)], limits: limits).State);
        var warned = Overall([E(1, "refiner", "done", 30, model: "m", cost: 8.5)], limits: limits);
        Assert.Equal("idle", warned.State);
        Assert.Contains("$8.50 of $10.00", Assert.Single(warned.Warnings), StringComparison.Ordinal);
        Assert.Empty(Overall([E(1, "refiner", "done", 30, model: "m", cost: 5)], limits: limits).Warnings);
    }

    [Fact]
    public void The_failure_breaker_blocks_only_on_enough_runs()
    {
        var limits = new DashboardLimits(0, 3, 0, 0) { FailureRate1h = 0.5, MinRuns1h = 3 };
        var failing = new[]
        {
            E(1, "refiner", Tick.FailedRun, 10, model: "m"),
            E(2, "developer", Tick.Crashed, 20),
            E(3, "refiner", "done", 30, model: "m"),
        };
        Assert.Contains("runs on 2 issue(s) failed or crashed in the last hour's 3", Assert.Single(Overall(failing, limits: limits).Holds), StringComparison.Ordinal);
        Assert.Empty(Overall(failing[..2], limits: limits).Holds);
        Assert.True(Overall(failing, limits: limits).BreakerHolds);   // the page offers the reset (ADR-082)
        Assert.False(Overall(failing[..2], limits: limits).BreakerHolds);

        // after Daniel's reset the page counts from it, as the tick does, and the event says what he did
        var reset = E(0, Tick.Ui, Spend.BreakerReset, 5);
        Assert.False(Overall([.. failing, reset], limits: limits).BreakerHolds);
        Assert.Contains("reset the failure-rate breaker", Dashboard.Say(reset), StringComparison.Ordinal);
    }

    [Fact]
    public void A_silent_tick_blocks_and_a_failed_github_read_warns()
    {
        var silent = Overall([], tickLog: Now.AddMinutes(-25));
        Assert.Equal("blocked", silent.State);
        Assert.Contains("25m", Assert.Single(silent.Holds), StringComparison.Ordinal);
        Assert.Equal("idle", Overall([], tickLog: Now.AddMinutes(-3)).State);
        Assert.Contains("no tick.log", Assert.Single(Overall([], noTickLog: true).Warnings), StringComparison.Ordinal);

        var gh = Overall([], githubError: "gh failed: token ghp_" + new string('c', 36));
        Assert.Contains("[masked]", Assert.Single(gh.Warnings), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("refiner", "done", "refining", "critique", null, "the refiner finished (refining → critique)")]
    [InlineData("spec_critic", "escalate", "critique", "needs-human", null, "the spec critic asked you a question (critique → needs-human)")]
    [InlineData("developer", "pr_opened", "in-dev", "in-review", null, "the developer opened its PR (in-dev → in-review)")]
    [InlineData("developer", "needs_human", null, null, "make check failed", "the developer failed: make check failed")]
    [InlineData("developer", "crashed", null, null, null, "the developer crashed")]
    [InlineData("reviewer", "changes", "in-review", "in-dev", null, "the reviewer asked for changes (in-review → in-dev)")]
    [InlineData("injection_gate", "clean", null, null, "Jev found nothing", "the injection gate found nothing")]
    [InlineData("schedule", "picked", "planned", "refining", null, "the scheduler picked it up (planned → refining)")]
    [InlineData("ui", "run_requested", null, null, null, "you asked to run it now (UI)")]
    [InlineData("developer", "stopped", null, null, null, "the developer was stopped from the UI")]
    [InlineData("developer", "something_new", null, null, null, "the developer: something new")]
    public void An_event_is_said_in_plain_words(string stage, string outcome, string? from, string? to, string? error, string said) =>
        Assert.Equal(said, Dashboard.Say(E(1, stage, outcome, 1, from, to, error: error)));

    [Fact]
    public void A_command_and_a_merge_name_who_and_which_pr()
    {
        var command = E(1, "command", "approve", 1, "needs-human", "ready");
        command["actor"] = "DanielDziubecki";
        Assert.Equal("DanielDziubecki typed /approve (needs-human → ready)", Dashboard.Say(command));
        Assert.Equal("PR #26 was merged (in-review → merged)", Dashboard.Say(E(8, "merge", "pr_merged", 1, "in-review", "merged", pr: 26)));
    }

    [Fact]
    public void A_row_says_its_last_event_skipping_a_clean_injection_gate_and_events_say_theirs()
    {
        var view = Build([I(2, "critique")],
            [E(2, "refiner", "done", 20, "refining", "critique"), E(2, "injection_gate", "clean", 10), E(2, "tick", "waits", 5)]);
        var row = Assert.Single(view.Pipeline);
        Assert.Equal("the refiner finished (refining → critique)", row.Last);
        Assert.Equal(Now.AddMinutes(-20), row.LastAt);
        Assert.Equal("the injection gate found nothing", view.Events[1].Text);

        Assert.Null(Build([I(3, "planned")], []).Pipeline[0].Last);
    }

    [Fact]
    public void Plain_words_are_masked_and_on_one_line()
    {
        var said = Dashboard.Say(E(1, "developer", "needs_human", 1, error: "boom\nghp_" + new string('d', 36)));
        Assert.Contains("[masked]", said, StringComparison.Ordinal);
        Assert.DoesNotContain(said, char.IsControl);
    }
}

public sealed class LiveRunTests
{
    private static readonly DateTimeOffset Written = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_run_file_gives_its_issue_last_tool_tokens_and_cost_never_its_prompt()
    {
        var secret = "sk-ant-" + new string('c', 30);
        string[] lines =
        [
            """{"type":"factory_run","ts":"2026-12-14T11:40:00Z","product":"shop","issue":9,"role":"developer","model":"claude/x","attempt":2,"trace_id":"t1"}""",
            """{"type":"message_end","message":{"role":"user","content":[{"type":"text","text":"THE PROMPT: secret instructions"}]}}""",
            """{"type":"tool_execution_start","toolName":"bash","args":{"command":"make check"}}""",
            """{"type":"tool_execution_end","durationMs":1500,"result":{"content":[{"type":"text","text":"ok"}]}}""",
            """{"type":"message_end","message":{"role":"assistant","content":[{"type":"text","text":"Done, key """ + secret + """\u001b[2J"}],"usage":{"input":100,"cacheRead":900,"cacheWrite":0,"output":50,"cost":{"total":0.25}}}}""",
            """{"type":"tool_execution_start","toolName":"read","args":{"path":"src/A.cs"}}""",
            """{"type":"message_end","message":{"role":"assistant","content":[],"usage":{"input":10,"output":5,"cost":{"total":0.05}}}}""",
            """{"type":"message_end","message":{"role":"assist""",
        ];
        var run = LiveRun.Parse(lines, Written);

        Assert.Equal((9, "developer", "claude/x", 2, "t1"), (run.Issue, run.Role, run.Model, run.Attempt, run.TraceId));
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 11, 40, 0, TimeSpan.Zero), run.Started);
        Assert.Equal("read: src/A.cs", run.LastTool);
        Assert.Equal((1010L, 55L), (run.TokensIn, run.TokensOut));
        Assert.Equal(0.30, run.CostUsd, 6);
        Assert.False(run.Ended);
        var tail = string.Join("\n", run.Tail);
        Assert.DoesNotContain("THE PROMPT", tail, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, tail, StringComparison.Ordinal);
        Assert.DoesNotContain(tail, c => char.IsControl(c) && c != '\n');
        Assert.Contains("make check", tail, StringComparison.Ordinal);
    }

    [Fact]
    public void The_end_of_the_model_ends_the_run_and_the_tail_keeps_the_last_lines()
    {
        var lines = Enumerable.Range(0, 50).Select(i => "{\"type\":\"tool_execution_start\",\"toolName\":\"read\",\"args\":{\"path\":\"f" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"}}")
            .Append("""{"type":"agent_end"}""");
        var run = LiveRun.Parse(lines, Written);
        Assert.True(run.Ended);
        Assert.Equal(LiveRun.Lines, run.Tail.Count);
        Assert.Contains("f49", run.Tail[^2], StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_file_is_no_run() => Assert.Null(LiveRun.Read(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".jsonl")));
}

public sealed class UiGuardTests
{
    [Theory]
    [InlineData("localhost:7700", true)]
    [InlineData("LOCALHOST:7700", true)]
    [InlineData("127.0.0.1:7700", true)]
    [InlineData("localhost", false)]
    [InlineData("localhost:7701", false)]
    [InlineData("evil.example:7700", false)]
    [InlineData("localhost.evil.example:7700", false)]
    [InlineData("127.0.0.1.nip.io:7700", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_localhost_on_its_port_is_served(string? host, bool allowed) => Assert.Equal(allowed, UiGuard.HostAllowed(host, 7700));

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("http://localhost:7700", true)]
    [InlineData("http://127.0.0.1:7700", true)]
    [InlineData("https://evil.example", false)]
    [InlineData("http://localhost:7701", false)]
    [InlineData("null", false)]
    public void An_action_from_another_origin_is_refused(string? origin, bool allowed) => Assert.Equal(allowed, UiGuard.OriginAllowed(origin, 7700));

    private const string Tailnet = "ai-factory.tail1234.ts.net";

    [Theory]
    [InlineData("ai-factory.tail1234.ts.net", true)]
    [InlineData("AI-FACTORY.tail1234.ts.net", true)]
    [InlineData("localhost:7700", true)]
    [InlineData("ai-factory.tail1234.ts.net:7700", false)]
    [InlineData("other.tail1234.ts.net", false)]
    [InlineData("ai-factory.tail1234.ts.net.evil.example", false)]
    public void The_tailnet_name_is_served_only_when_given(string host, bool allowed)
    {
        Assert.Equal(allowed, UiGuard.HostAllowed(host, 7700, Tailnet));
        if (host.Contains("ts.net", StringComparison.Ordinal))
        {
            Assert.False(UiGuard.HostAllowed(host, 7700));
        }
    }

    [Theory]
    [InlineData("https://ai-factory.tail1234.ts.net", true)]
    [InlineData("http://ai-factory.tail1234.ts.net", false)]
    [InlineData("https://other.tail1234.ts.net", false)]
    [InlineData("http://localhost:7700", true)]
    public void An_action_from_the_tailnet_page_is_allowed(string origin, bool allowed)
    {
        Assert.Equal(allowed, UiGuard.OriginAllowed(origin, 7700, Tailnet));
        Assert.Equal(origin == "http://localhost:7700", UiGuard.OriginAllowed(origin, 7700));
    }

    [Theory]
    [InlineData("ai-factory.tail1234.ts.net", "ai-factory.tail1234.ts.net")]
    [InlineData(" AI-Factory.tail1234.ts.net. ", "ai-factory.tail1234.ts.net")]
    public void A_tailnet_name_is_normalized(string name, string expected) => Assert.Equal(expected, UiGuard.TailnetHost(name));

    [Theory]
    [InlineData("example.com")]
    [InlineData("evil.ts.net")]
    [InlineData("tail1234.ts.net")]
    [InlineData("a..tail1234.ts.net")]
    [InlineData("-a.tail1234.ts.net")]
    [InlineData("a_b.tail1234.ts.net")]
    [InlineData("a.tail1234.ts.net.evil.example")]
    [InlineData("a.tail1234.ts.net:443")]
    [InlineData("")]
    public void Anything_but_a_tailnet_name_is_refused(string name) => Assert.Throws<ArgumentException>(() => UiGuard.TailnetHost(name));

    [Fact]
    public void Each_start_has_its_own_token_and_only_it_matches()
    {
        var token = UiGuard.NewToken();
        Assert.Equal(64, token.Length);
        Assert.NotEqual(token, UiGuard.NewToken());
        Assert.True(UiGuard.TokenMatches(token, token));
        Assert.False(UiGuard.TokenMatches(token, token[..^1] + (token[^1] == 'a' ? 'b' : 'a')));
        Assert.False(UiGuard.TokenMatches(token, null));
        Assert.False(UiGuard.TokenMatches(token, ""));
        Assert.False(UiGuard.TokenMatches("", ""));
    }
}

// #125: the panel's restyle keeps the page's contract: its ids, its requests, no outside asset, and no motion under reduced motion.
public sealed class UiPageTests
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);

    private static string Ui(string file) => File.ReadAllText(Path.Combine(Paths.Root, "src", "Factory.Cli", "ui", file)).ReplaceLineEndings("\n");

    // Every id the page script looks up, as on main (#146): each must be on exactly one live element.
    private static readonly string[] PageIds =
    [
        "repo", "pill", "conn", "product-filter", "idea-open", "pause-product", "pause", "status", "headline", "holds", "idle-why", "warnings", "stats",
        "idea", "idea-form", "idea-product-row", "idea-product", "idea-title", "idea-description", "idea-note", "idea-send", "idea-draft", "idea-cancel",
        "you-h", "you-count", "inbox-open", "inbox-brief", "you", "agents-h", "agents-count", "agents", "board-h", "tickets-count", "board",
        "recent-box", "recent-sum", "recent", "logs-box", "issue-filter", "log", "metrics-box", "metrics-sum", "metrics",
        "friction-box", "friction-sum", "friction", "health-box", "health-sum", "health",
        "chat", "chat-issue", "chat-name", "chat-new", "chat-close", "chat-facts", "chat-log", "chat-form", "chat-input", "chat-send",
        "inbox", "inbox-name", "inbox-new", "inbox-close", "inbox-facts", "inbox-log", "inbox-form", "inbox-input", "inbox-send",
        "draft", "draft-repo", "draft-product-row", "draft-product", "draft-manual", "draft-discard", "draft-close", "draft-facts", "draft-log",
        "draft-form", "draft-input", "draft-send",
    ];

    [Fact]
    public void The_page_keeps_every_element_id_exactly_once()
    {
        var html = Ui("index.html");

        Assert.DoesNotContain("id=\"draft-open\"", html, StringComparison.Ordinal);
        var problems = PageContractProblems(html);
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Theory]
    [InlineData("<ul id=\"idle-why\" class=\"notes idle-why\"></ul>", "", "idle-why")]
    [InlineData("<details id=\"metrics-box\" class=\"box\">", "<details class=\"box\">", "metrics-box")]
    [InlineData("</body>", "<span id=\"inbox-send\"></span></body>", "inbox-send")]
    [InlineData("</body>", "<span id='idle-why'></span></body>", "idle-why")]
    [InlineData("</body>", "<span id=idle-why></span></body>", "idle-why")]
    [InlineData("</body>", "<i id = \"extra-one\"></i><b ID=\t'extra-one'></b></body>", "extra-one")]
    [InlineData("<ul id=\"idle-why\" class=\"notes idle-why\"></ul>", "<template><ul id=\"idle-why\" class=\"notes idle-why\"></ul></template>", "idle-why")]
    [InlineData("<ul id=\"idle-why\" class=\"notes idle-why\"></ul>", "<textarea><ul id=\"idle-why\"></ul></textarea>", "idle-why")]
    [InlineData("<ul id=\"idle-why\" class=\"notes idle-why\"></ul>", "<!-- <ul id=\"idle-why\"></ul> -->", "idle-why")]
    [InlineData("</body>", "<button id=\"draft-open\" type=\"button\"></button></body>", "draft-open")]
    [InlineData("<button type=\"button\" class=\"tab\" data-tab=\"events\" role=\"tab\">Events</button>", "<span class=\"tab\" data-tab=\"events\" role=\"tab\">Events</span>", "events")]
    [InlineData("<button type=\"button\" class=\"tab\" data-tab=\"tick\" role=\"tab\">tick.log</button>", "<button type=\"button\" class=\"tabs\" data-tab=\"tick\" role=\"tab\">tick.log</button>", "tick")]
    [InlineData("<button type=\"button\" class=\"tab\" data-tab=\"tick\" role=\"tab\">tick.log</button>", "<button type=\"button\" class=\"x\u00A0tab\" data-tab=\"tick\" role=\"tab\">tick.log</button>", "tick")]
    [InlineData("<button type=\"button\" class=\"tab\" data-tab=\"events\" role=\"tab\">Events</button>", "<template><button type=\"button\" class=\"tab\" data-tab=\"events\" role=\"tab\">Events</button></template>", "events")]
    [InlineData("</body>", "<button class=\"tab\" data-tab='tick'>again</button></body>", "tick")]
    public void The_id_and_tab_check_rejects_a_broken_page(string find, string replace, string named)
    {
        var html = Ui("index.html");
        Assert.Contains(find, html, StringComparison.Ordinal);
        var broken = html.Replace(find, replace, StringComparison.Ordinal);

        var problems = PageContractProblems(broken);

        Assert.Contains(problems, p => p.Contains($"\"{named}\"", StringComparison.Ordinal));
    }

    [Fact]
    public void The_id_check_ignores_a_data_id_attribute()
    {
        var html = Ui("index.html").Replace("</body>", "<span data-id=\"idle-why\" aria-id=\"idle-why\"></span></body>", StringComparison.Ordinal);

        var problems = PageContractProblems(html);

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    // Reads the page the way a browser builds its live tree: comments, raw-text bodies (script, style, textarea, title)
    // and template contents hold no live elements, so their ids and markers do not count.
    private static List<string> PageContractProblems(string html)
    {
        var tags = LiveOpeningTags(html);
        var problems = new List<string>();
        var ids = tags.SelectMany(t => t.Attributes.Where(a => a.Name == "id").Select(a => a.Value)).ToList();

        foreach (var id in PageIds)
        {
            var n = ids.Count(i => i == id);
            if (n != 1)
            {
                problems.Add($"id \"{id}\" should be on exactly one element, found {n}");
            }
        }

        foreach (var repeated in ids.GroupBy(i => i, StringComparer.Ordinal).Where(g => g.Count() > 1 && !PageIds.Contains(g.Key)))
        {
            problems.Add($"id \"{repeated.Key}\" appears {repeated.Count()} times");
        }

        if (ids.Contains("draft-open"))
        {
            problems.Add("id \"draft-open\" should be gone from the page");
        }

        foreach (var tab in new[] { "events", "tick" })
        {
            var marked = tags.Where(t => t.Attributes.Any(a => a.Name == "data-tab" && a.Value == tab)).ToList();
            var onTabButtons = marked.Count(t => t.Name == "button"
                && t.Attributes.Where(a => a.Name == "class").Any(a => a.Value.Split([' ', '\t', '\n', '\f', '\r'], StringSplitOptions.RemoveEmptyEntries).Contains("tab")));
            if (marked.Count != 1 || onTabButtons != 1)
            {
                problems.Add($"data-tab \"{tab}\" should be on exactly one <button class=\"tab\">, found {marked.Count} marker(s), {onTabButtons} on a tab button");
            }
        }

        return problems;
    }

    private sealed record HtmlTag(string Name, IReadOnlyList<(string Name, string Value)> Attributes);

    private static readonly System.Text.RegularExpressions.Regex TagPattern = new(
        "<!--.*?-->|<(?<close>/)?(?<name>[a-zA-Z][^\\s/>]*)(?<attrs>(?:[^>\"']|\"[^\"]*\"|'[^']*')*)>",
        System.Text.RegularExpressions.RegexOptions.Singleline);

    private static readonly System.Text.RegularExpressions.Regex AttributePattern = new(
        "(?<name>[^\\s\"'>/=]+)(?:\\s*=\\s*(?:\"(?<v>[^\"]*)\"|'(?<v>[^']*)'|(?<v>[^\\s\"'=<>`]+)))?");

    private static List<HtmlTag> LiveOpeningTags(string html)
    {
        var tags = new List<HtmlTag>();
        var templateDepth = 0;
        var at = 0;
        while (TagPattern.Match(html, at) is { Success: true } m)
        {
            at = m.Index + m.Length;
            if (!m.Groups["name"].Success)
            {
                continue;
            }

            var name = m.Groups["name"].Value.ToLowerInvariant();
            if (m.Groups["close"].Success)
            {
                if (name == "template" && templateDepth > 0)
                {
                    templateDepth--;
                }

                continue;
            }

            if (templateDepth == 0)
            {
                var attributes = AttributePattern.Matches(m.Groups["attrs"].Value)
                    .Select(a => (a.Groups["name"].Value.ToLowerInvariant(), a.Groups["v"].Value)).ToList();
                tags.Add(new HtmlTag(name, attributes));
            }

            if (name == "template")
            {
                templateDepth++;
            }
            else if (name is "script" or "style" or "textarea" or "title")
            {
                var end = System.Text.RegularExpressions.Regex.Match(html[at..], $"</{name}[\\s>/]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                at = end.Success ? at + end.Index : html.Length;
            }
        }

        return tags;
    }

    [Fact]
    public void The_log_filter_shrinks_inside_its_bar_and_status_notes_wrap_long_words()
    {
        var css = System.Text.RegularExpressions.Regex.Replace(Ui("app.css"), "/\\*.*?\\*/", "", System.Text.RegularExpressions.RegexOptions.Singleline);
        var rules = Rules(css, "", []).Where(r => r.Media.Length == 0).ToList();

        bool Declares(string[] selectors, params (string Name, string Value)[] wanted) =>
            rules.Any(r => r.Selectors.Any(selectors.Contains) && wanted.All(w => Has(r.Body, w.Name, w.Value)));

        Assert.True(Declares([".logbar label"], ("min-width", "0"), ("max-width", "100%")), ".logbar label should shrink inside the log bar");
        Assert.True(Declares([".logbar select", "#issue-filter"], ("min-width", "0"), ("max-width", "100%")), "the issue filter should shrink inside its label");
        Assert.True(Declares([".notes li"], ("overflow-wrap", "anywhere")), "status notes should wrap long unbroken text");
    }

    [Fact]
    public void The_script_calls_the_same_endpoints_with_two_token_posts_and_writes_no_html()
    {
        var js = Ui("app.js");

        foreach (var path in new[] { "\"/api/stream\"", "\"/api/pause\"", "\"/api/resume\"", "`/api/p/${encodeURIComponent(product)}" })
        {
            Assert.Contains(path, js, StringComparison.Ordinal);
        }

        Assert.Equal(2, js.Split("X-Factory-Token").Length - 1);
        foreach (var sink in new[] { "innerHTML", "outerHTML", "insertAdjacentHTML", "document.write", "eval(" })
        {
            Assert.DoesNotContain(sink, js, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_page_and_its_styles_reach_nothing_outside_the_panel()
    {
        var html = Ui("index.html");
        var css = Ui("app.css");

        foreach (var text in new[] { html, css })
        {
            foreach (var outside in new[] { "http://", "https://", "@import", "@font-face", "url(" })
            {
                Assert.DoesNotContain(outside, text, StringComparison.OrdinalIgnoreCase);
            }
        }

        var links = System.Text.RegularExpressions.Regex.Matches(html, "<link\\b[^>]*>").Select(m => m.Value).ToList();
        var scripts = System.Text.RegularExpressions.Regex.Matches(html, "<script\\b[^>]*>").Select(m => m.Value).ToList();
        Assert.Equal("<link rel=\"stylesheet\" href=\"/app.css\">", Assert.Single(links));
        Assert.Equal("<script src=\"/app.js\">", Assert.Single(scripts));
    }

    [Fact]
    public void Reduced_motion_stops_every_animation_and_transition()
    {
        var css = System.Text.RegularExpressions.Regex.Replace(Ui("app.css"), "/\\*.*?\\*/", "", System.Text.RegularExpressions.RegexOptions.Singleline);
        var keyframes = new List<string>();
        var rules = Rules(css, "", keyframes).ToList();
        Assert.NotEmpty(keyframes);

        var reduced = rules.Where(r => r.Media.Contains("prefers-reduced-motion: reduce", StringComparison.Ordinal)).ToList();
        var stopsAnimation = reduced.Where(r => Has(r.Body, "animation", "none")).SelectMany(r => r.Selectors).ToHashSet();
        var stopsTransition = reduced.Where(r => Has(r.Body, "transition", "none") || Has(r.Body, "transition-duration", "0.01s"))
            .SelectMany(r => r.Selectors).ToHashSet();

        foreach (var rule in rules.Except(reduced))
        {
            var decls = Declarations(rule.Body).ToList();
            if (decls.Any(d => (d.Name is "animation" or "animation-name") && keyframes.Any(k => System.Text.RegularExpressions.Regex.IsMatch(d.Value, $"(^|\\s){k}(\\s|$|,)"))))
            {
                Assert.All(rule.Selectors, s => Assert.True(stopsAnimation.Contains(s), $"reduced motion should stop the animation on {s}"));
            }

            if (decls.Any(d => d.Name.StartsWith("transition", StringComparison.Ordinal) && d.Value != "none"))
            {
                Assert.All(rule.Selectors, s => Assert.True(stopsTransition.Contains(s), $"reduced motion should stop the transition on {s}"));
            }
        }
    }

    // #168: the violet Railway-style look. These read app.css as text, the same way the checks above do.
    private static string Css() =>
        System.Text.RegularExpressions.Regex.Replace(Ui("app.css"), "/\\*.*?\\*/", "", System.Text.RegularExpressions.RegexOptions.Singleline);

    private static List<CssRule> CssRules(string css) => Rules(css, "", []).ToList();

    private static Dictionary<string, string> Custom(CssRule rule) =>
        Declarations(rule.Body).Where(d => d.Name.StartsWith("--", StringComparison.Ordinal)).GroupBy(d => d.Name).ToDictionary(g => g.Key, g => g.Last().Value);

    private static Dictionary<string, string> Tokens(List<CssRule> rules) =>
        Custom(rules.Single(r => r.Media.Length == 0 && r.Selectors.SequenceEqual([":root"]) && r.Body.Contains("--color-bg:", StringComparison.Ordinal)));

    private static Dictionary<string, string> DarkAliases(List<CssRule> rules) =>
        Custom(rules.Single(r => r.Media.Length == 0 && r.Selectors.SequenceEqual([":root"]) && r.Body.Contains("--bg:", StringComparison.Ordinal)));

    private static Dictionary<string, string> LightAliases(List<CssRule> rules) =>
        Custom(rules.Single(r => r.Media.Contains("prefers-color-scheme: light", StringComparison.Ordinal) && r.Selectors.SequenceEqual([":root"])));

    private static (double R, double G, double B) Rgb(string hex)
    {
        Assert.Matches("^#[0-9a-fA-F]{6}$", hex);
        return (Convert.ToInt32(hex[1..3], 16), Convert.ToInt32(hex[3..5], 16), Convert.ToInt32(hex[5..7], 16));
    }

    private static double Luminance(string hex)
    {
        static double Channel(double c)
        {
            c /= 255;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        var (r, g, b) = Rgb(hex);
        return 0.2126 * Channel(r) + 0.7152 * Channel(g) + 0.0722 * Channel(b);
    }

    private static double Contrast(string a, string b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Hue(string hex)
    {
        var (r, g, b) = Rgb(hex);
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        if (max == min)
        {
            return 0;
        }

        var h = max == r ? (g - b) / (max - min) % 6 : max == g ? (b - r) / (max - min) + 2 : (r - g) / (max - min) + 4;
        return (h * 60 + 360) % 360;
    }

    private static bool VioletTinted(string hex)
    {
        var (r, g, b) = Rgb(hex);
        return b > r && b > g;
    }

    [Fact]
    public void The_grounds_are_violet_tinted_near_black_and_near_white_and_the_run_colour_is_violet()
    {
        var tokens = Tokens(CssRules(Css()));

        Assert.NotEqual("#0e1013", tokens["--color-bg"], StringComparer.OrdinalIgnoreCase);
        Assert.True(VioletTinted(tokens["--color-bg"]), $"--color-bg {tokens["--color-bg"]} should be violet-tinted");
        Assert.True(Luminance(tokens["--color-bg"]) < 0.02, "--color-bg should be a near-black");
        Assert.True(VioletTinted(tokens["--color-panel"]), "--color-panel should carry the same tint");
        Assert.True(Luminance(tokens["--color-panel"]) > Luminance(tokens["--color-bg"]), "--color-panel should be lifted above --color-bg");
        Assert.True(VioletTinted(tokens["--color-light-bg"]), $"--color-light-bg {tokens["--color-light-bg"]} should be violet-tinted");
        foreach (var run in new[] { "--color-run", "--color-light-run" })
        {
            var hue = Hue(tokens[run]);
            Assert.True(hue is >= 250 and <= 290, $"{run} {tokens[run]} has hue {hue:0}, not a violet between 250 and 290");
        }
    }

    [Fact]
    public void The_light_theme_declares_every_alias_again_from_its_light_token()
    {
        var rules = CssRules(Css());
        var dark = DarkAliases(rules);
        var light = LightAliases(rules);
        var special = new Dictionary<string, string>
        {
            ["--on-fill"] = "var(--color-light-panel)",
            ["--well"] = "var(--color-light-bg)",
            ["--glow"] = "var(--shadow-light-raised)",
        };

        Assert.Contains("--grid", dark.Keys);
        foreach (var alias in dark.Keys.Where(a => a != "--ease"))
        {
            var expected = special.TryGetValue(alias, out var s) ? s : $"var(--color-light-{alias[2..]})";
            Assert.True(light.TryGetValue(alias, out var got) && got == expected, $"the light block should map {alias} to {expected}, not {got ?? "nothing"}");
        }
    }

    private static Dictionary<string, string> Resolved(Dictionary<string, string> tokens, Dictionary<string, string> aliases) =>
        aliases.Where(a => a.Value.StartsWith("var(--color-", StringComparison.Ordinal))
            .ToDictionary(a => a.Key[2..], a => tokens[a.Value[4..^1]]);

    [Fact]
    public void Every_text_pair_reaches_4_5_to_1_in_both_themes()
    {
        var rules = CssRules(Css());
        var tokens = Tokens(rules);
        var dark = DarkAliases(rules);
        var light = new Dictionary<string, string>(dark);
        foreach (var (name, value) in LightAliases(rules))
        {
            light[name] = value;
        }

        var pairs = new List<(string Fore, string Back, double Least)>();
        string[] grounds = ["bg", "grid", "panel"];
        foreach (var fore in new[] { "ink", "muted", "run", "ok", "bad", "accent" })
        {
            pairs.AddRange(grounds.Select(back => (fore, back, 4.5)));
        }

        pairs.AddRange([("muted", "well", 4.5), ("ink", "well", 4.5), ("run", "run-bg", 4.5), ("accent", "accent-bg", 4.5),
            ("on-fill", "run", 4.5), ("on-fill", "accent", 4.5), ("bg", "ink", 4.5), ("edge", "bg", 3), ("edge", "panel", 3)]);

        var problems = new List<string>();
        foreach (var (theme, aliases) in new[] { ("dark", dark), ("light", light) })
        {
            var colour = Resolved(tokens, aliases);
            foreach (var (fore, back, least) in pairs)
            {
                var ratio = Contrast(colour[fore], colour[back]);
                if (ratio < least)
                {
                    problems.Add($"{theme}: {fore} on {back} is {ratio.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}:1, below {least}:1");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void Placeholders_are_muted_at_full_opacity_on_the_fields_bg()
    {
        var rules = CssRules(Css()).Where(r => r.Media.Length == 0).ToList();
        string[] placeholders = [".idea-form input::placeholder", ".idea-form textarea::placeholder", ".chat-form textarea::placeholder"];

        Assert.Contains(rules, r => placeholders.All(r.Selectors.Contains) && Has(r.Body, "color", "var(--muted)") && Has(r.Body, "opacity", "1"));
        Assert.Contains(rules, r => r.Selectors.Contains(".idea-form input") && r.Selectors.Contains(".idea-form textarea") && Has(r.Body, "background", "var(--bg)"));
        Assert.Contains(rules, r => r.Selectors.SequenceEqual([".chat-form textarea"]) && Has(r.Body, "background", "var(--bg)"));
    }

    [Fact]
    public void Links_primary_buttons_the_selected_tab_and_live_runs_use_the_violet_accent()
    {
        var raw = Ui("app.css");
        var rules = CssRules(Css());
        string[] violet = [".tab.active", "a", ":focus-visible", "button.primary", ".linkbtn", ".agent.live", ".dot", ".badge.running", ".pill.working",
            ".status.working::before", ".msg.live", ".stream .call", ".m-link", ".m-now", ".bar i"];

        foreach (var selector in violet)
        {
            Assert.True(rules.Any(r => r.Selectors.Contains(selector) && (r.Body.Contains("var(--run)", StringComparison.Ordinal) || r.Body.Contains("var(--run-bg)", StringComparison.Ordinal))),
                $"{selector} should take its accent from var(--run)");
        }

        Assert.True(rules.Any(r => r.Selectors.Contains(".tab.active") && (Has(r.Body, "color", "var(--run)") || Has(r.Body, "border-color", "var(--run)"))),
            ".tab.active should set its text or border to var(--run)");
        foreach (var blue in new[] { "#6ea8ff", "#14233a", "#1d5fd1", "#e7effd" })
        {
            Assert.DoesNotContain(blue, raw, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static readonly HashSet<string> AmberAllowed =
    [
        ".you-tray", ".you-tray h2", ".wait", ".kind", ".count.hot", ".inbox-open", ".wait .talk",
        ".ticket.you", ".ticket.you .talk", ".badge.you", ".proposal:not(.done):has(> .actions)", ".proposal:not(.done):has(> .actions) .k",
    ];

    private static readonly System.Text.RegularExpressions.Regex Amber = new("var\\(\\s*--(accent|accent-bg|glow)\\s*[,)]");

    private static List<string> AmberOutsideWaits(string css) =>
        CssRules(css).Where(r => Amber.IsMatch(r.Body)).SelectMany(r => r.Selectors).Where(s => !AmberAllowed.Contains(s)).Distinct().ToList();

    [Fact]
    public void Amber_is_used_only_on_what_waits_for_Daniel()
    {
        var css = Css();
        var outside = AmberOutsideWaits(css);
        Assert.True(outside.Count == 0, "amber outside the waits on: " + string.Join(", ", outside));

        foreach (var selector in new[] { ".mark::after", ".talk", ".proposal", ".proposal .k", ".inbox-brief", ".inbox-brief .k" })
        {
            Assert.DoesNotContain(CssRules(css), r => r.Selectors.Contains(selector) && Amber.IsMatch(r.Body));
        }
    }

    // The other half of AC5: what waits must still be amber, and the states around it stay neutral or green.
    private static List<string> WaitStateProblems(string css)
    {
        var rules = CssRules(css);
        bool Base(string m) => m.Length == 0;
        var problems = new List<string>();
        void Expect(string selector, string name, string value)
        {
            var actual = Last(Decls(rules, selector, Base), name);
            if (actual != value)
            {
                problems.Add($"{selector} {name} should be {value}, not {actual ?? "unset"}");
            }
        }

        Expect(".you-tray", "background", "var(--accent-bg)");
        Expect(".you-tray h2", "color", "var(--accent)");
        Expect(".you-tray.quiet", "background", "var(--bg)");
        Expect(".you-tray.quiet", "border-color", "var(--line)");
        Expect(".you-tray.quiet h2", "color", "var(--ink)");
        Expect(".wait", "border", "1px solid var(--accent)");
        Expect(".kind", "background", "var(--accent)");
        Expect(".wait .talk", "background", "var(--accent)");
        Expect(".ticket.you .talk", "color", "var(--accent)");
        Expect(".count.hot", "background", "var(--accent)");
        Expect(".inbox-open", "color", "var(--accent)");
        Expect(".talk", "color", "var(--ink)");
        Expect(".proposal", "border", "1px solid var(--line)");
        Expect(".proposal .k", "color", "var(--muted)");
        Expect(".proposal:not(.done):has(> .actions)", "border-color", "var(--accent)");
        Expect(".proposal:not(.done):has(> .actions) .k", "color", "var(--accent)");
        Expect(".proposal.done", "border-color", "var(--ok)");
        Expect(".proposal.done .k", "color", "var(--ok)");
        Expect(".inbox-brief .k", "color", "var(--muted)");
        return problems;
    }

    [Fact]
    public void What_waits_stays_amber_and_quiet_earlier_and_applied_states_do_not()
    {
        var problems = WaitStateProblems(Css());
        Assert.True(problems.Count == 0, string.Join("\n", problems));

        // the markup these rules rely on: open proposals and the draft card carry a direct .actions child, applied ones are .proposal.done
        var js = Ui("app.js");
        Assert.Contains("class: applied ? \"proposal done\" : \"proposal\"", js, StringComparison.Ordinal);
        Assert.Contains("el(\"div\", { class: \"proposal draft-card\" },", js, StringComparison.Ordinal);
        Assert.Contains("toggle(\"quiet\", !items.length)", js, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".proposal:not(.done):has(> .actions) { border-color: var(--line); }")]
    [InlineData(".proposal:not(.done):has(> .actions) .k { color: var(--muted); }")]
    [InlineData(".wait { border: 1px solid var(--line); }")]
    [InlineData(".count.hot { background: var(--well); }")]
    [InlineData(".you-tray.quiet { background: var(--accent-bg); }")]
    [InlineData(".proposal.done { border-color: var(--accent); }")]
    public void The_wait_state_check_rejects_lost_amber_and_amber_on_a_settled_state(string rule) =>
        Assert.NotEmpty(WaitStateProblems(Css() + "\n" + rule + "\n"));

    [Fact]
    public void The_amber_check_rejects_amber_on_an_agent_card() =>
        Assert.Equal([".agent"], AmberOutsideWaits(Css() + "\n.agent { color: var(--accent) }\n"));

    [Theory]
    [InlineData(".agent { color: var( --accent ) }", ".agent")]
    [InlineData(".agent { background: var(--accent-bg, #000) }", ".agent")]
    [InlineData(".inbox-brief { border-color: var(--accent); }", ".inbox-brief")]
    [InlineData(".inbox-brief .k { color: var(--accent); }", ".inbox-brief .k")]
    public void The_amber_check_rejects_spaced_amber_and_an_amber_inbox_brief(string rule, string selector) =>
        Assert.Equal([selector], AmberOutsideWaits(Css() + "\n" + rule + "\n"));

    private static List<(string Name, string Value)> Decls(List<CssRule> rules, string selector, Func<string, bool> media) =>
        rules.Where(r => media(r.Media) && r.Selectors.Contains(selector)).SelectMany(r => Declarations(r.Body)).ToList();

    private static string? Last(List<(string Name, string Value)> decls, string name) =>
        decls.LastOrDefault(d => d.Name == name).Value;

    [Fact]
    public void Cards_have_a_thin_border_larger_corners_and_a_soft_shadow()
    {
        var rules = CssRules(Css());
        var tokens = Tokens(rules);
        bool Base(string m) => m.Length == 0;
        bool Wide(string m) => m.Contains("min-width: 760px", StringComparison.Ordinal);

        Assert.True(int.Parse(tokens["--radius-lg"].TrimEnd('p', 'x'), System.Globalization.CultureInfo.InvariantCulture) > 14, "--radius-lg should be above 14px");
        Assert.True(int.Parse(tokens["--radius-md"].TrimEnd('p', 'x'), System.Globalization.CultureInfo.InvariantCulture) > 10, "--radius-md should be above 10px");
        Assert.NotEqual("0 1px 2px #00000066", tokens["--shadow-card"]);
        Assert.True(tokens["--shadow-card"].Split(',').Length >= 2, "--shadow-card should have at least two layers");

        foreach (var (selector, media, radii) in new (string, Func<string, bool>, string[])[]
        {
            (".card", Base, ["var(--radius-lg)", "var(--radius-xl)"]),
            (".col", Base, ["var(--radius-lg)", "var(--radius-xl)"]),
            (".proposal", Base, ["var(--radius-lg)", "var(--radius-xl)"]),
            (".box", Wide, ["var(--radius-lg)", "var(--radius-xl)"]),
            (".ticket", Base, ["var(--radius-md)", "var(--radius-lg)", "var(--radius-xl)"]),
        })
        {
            var decls = Decls(rules, selector, media);
            Assert.Contains(Last(decls, "border-radius"), radii);
            Assert.StartsWith("1px ", Last(decls, "border") ?? "", StringComparison.Ordinal);
            Assert.Equal("var(--shadow-card)", Last(decls, "box-shadow"));
        }

        Assert.Equal("var(--glow)", Last(Decls(rules, ".wait", Base), "box-shadow"));
        Assert.Equal("var(--glow)", Last(Decls(rules, ".proposal:not(.done):has(> .actions)", Base), "box-shadow"));
        Assert.Equal("none", Last(Decls(rules, ".proposal.done", Base), "box-shadow"));
    }

    [Fact]
    public void Informational_sections_stay_flat_and_neutral()
    {
        var rules = CssRules(Css());
        foreach (var selector in new[] { ".status", ".stat", ".m-tile", ".stream", ".tool", ".notes li", ".cmd" })
        {
            var decls = Decls(rules, selector, _ => true);
            Assert.DoesNotContain(decls, d => d.Name == "box-shadow");
            Assert.DoesNotContain(decls, d => d.Name.StartsWith("background", StringComparison.Ordinal)
                && System.Text.RegularExpressions.Regex.IsMatch(d.Value, "var\\(--(accent|accent-bg|run|run-bg)\\)"));
        }
    }

    [Fact]
    public void Desktop_panes_round_their_left_corners_and_the_phone_pane_stays_square()
    {
        var rules = CssRules(Css());
        var wide = Decls(rules, ".chat", m => m.Contains("min-width: 900px", StringComparison.Ordinal));
        var phone = Decls(rules, ".chat", m => m.Length == 0);
        string[] radii = ["var(--radius-lg)", "var(--radius-xl)"];

        Assert.Equal("auto", Last(wide, "left"));
        Assert.Equal("min(560px, 46vw)", Last(wide, "width"));
        Assert.Equal("1px solid var(--line)", Last(wide, "border-left"));
        Assert.Equal("var(--shadow-pane)", Last(wide, "box-shadow"));
        Assert.Equal("hidden", Last(wide, "overflow"));
        Assert.True(radii.Contains(Last(wide, "border-radius"))
            || (radii.Contains(Last(wide, "border-top-left-radius")) && radii.Contains(Last(wide, "border-bottom-left-radius"))),
            "the desktop pane should round its top-left and bottom-left corners");

        Assert.Equal("fixed", Last(phone, "position"));
        Assert.Equal("0", Last(phone, "inset"));
        Assert.Equal("100dvh", Last(phone, "height"));
        Assert.DoesNotContain(phone, d => d.Name.Contains("radius", StringComparison.Ordinal));
    }

    // The ground is a dot grid only while the gradient is tiled: one small dot in a token-sized tile that repeats.
    private static List<string> GridProblems(string css)
    {
        var body = Decls(CssRules(css), "body", m => m.Length == 0);
        var image = Last(body, "background-image") ?? "";
        var size = Last(body, "background-size") ?? "";
        var repeat = Last(body, "background-repeat") ?? "repeat";
        var problems = new List<string>();
        if (!image.Contains("radial-gradient(", StringComparison.Ordinal) || !image.Contains("var(--grid)", StringComparison.Ordinal))
        {
            problems.Add($"body background-image should be a radial-gradient in var(--grid), not '{image}'");
        }

        if (size != "var(--space-xl) var(--space-xl)")
        {
            problems.Add($"body background-size should tile the dots every var(--space-xl), not '{size}'");
        }

        if (repeat != "repeat")
        {
            problems.Add($"body background-repeat should repeat the tile, not '{repeat}'");
        }

        return problems;
    }

    [Fact]
    public void The_page_ground_is_a_dot_grid_drawn_with_a_gradient()
    {
        var problems = GridProblems(Css());
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Theory]
    [InlineData("background-size: var(--space-xl) var(--space-xl);", "")]
    [InlineData("background-size: var(--space-xl) var(--space-xl);", "background-size: auto;")]
    [InlineData("background-size: var(--space-xl) var(--space-xl);", "background-size: var(--space-xl) var(--space-xl); background-repeat: no-repeat;")]
    [InlineData("var(--grid) 1px", "var(--line) 1px")]
    public void The_grid_check_rejects_a_ground_that_is_not_a_tiled_dot_grid(string declaration, string replacement)
    {
        var css = Css();
        Assert.Contains(declaration, css, StringComparison.Ordinal);
        Assert.NotEmpty(GridProblems(css.Replace(declaration, replacement, StringComparison.Ordinal)));
    }

    // Each dot with the rule that lays out its host: a ::before is inline (so its width and height do nothing) unless its host is a flex box.
    private static readonly (string Selector, string Colour, string Host)[] StatusDots =
    [
        (".badge.running::before", "var(--run)", ".badge"), (".pill.working::before", "var(--run)", ".pill"), (".dot", "var(--run)", ""),
        (".msg.live .meta::before", "var(--run)", ".msg.live .meta"),
        (".run > summary .meta::before", "var(--ok)", ".run > summary .meta"), (".pill.idle::before", "var(--ok)", ".pill"),
        (".run > summary .meta.warn::before", "var(--bad)", ".run > summary .meta"), (".pill.blocked::before", "var(--bad)", ".pill"),
        (".pill.paused::before", "var(--muted)", ".pill"), (".badge.due::before", "var(--muted)", ".badge"), (".badge.waiting::before", "var(--muted)", ".badge"),
    ];

    // A dot shows only when it is generated (a pseudo-element needs content), has a box (an element .dot needs a non-inline display)
    // and a small square size, so it is round; the base rules decide, as no media block may hide it.
    private static List<string> DotProblems(string css)
    {
        var rules = CssRules(css);
        string[] small = ["var(--space-sm)", "var(--space-xs)", "var(--space-xxs)"];
        var problems = new List<string>();
        string[] flex = ["flex", "inline-flex"];
        string[] boxed = ["inline-block", "block", "flex", "inline-flex"];
        foreach (var (selector, colour, host) in StatusDots)
        {
            var decls = Decls(rules, selector, _ => true);
            var width = Last(decls, "width");
            var height = Last(decls, "height");
            if (Last(decls, "border-radius") != "var(--radius-pill)")
            {
                problems.Add($"{selector} should be round");
            }

            if (Last(decls, "background") != colour)
            {
                problems.Add($"{selector} should be {colour}, not {Last(decls, "background")}");
            }

            if (!small.Contains(width) || height != width)
            {
                problems.Add($"{selector} should be a square dot at most var(--space-sm) wide, not {width ?? "no width"} by {height ?? "no height"}");
            }

            if (selector.EndsWith("::before", StringComparison.Ordinal) ? Last(decls, "content") != "\"\"" : Last(decls, "display") is null or "none" or "inline" or "contents")
            {
                problems.Add($"{selector} should generate its dot box");
            }

            if (host.Length > 0 && !boxed.Contains(Last(decls, "display")))
            {
                var hostDisplays = Decls(rules, host, _ => true).Where(d => d.Name == "display").Select(d => d.Value).ToList();
                if (hostDisplays.Count == 0 || !hostDisplays.All(flex.Contains))
                {
                    problems.Add($"{selector} needs its host {host} laid out as a flex box (in every media block), or the dot has no size; host display is {string.Join(", ", hostDisplays.DefaultIfEmpty("unset"))}");
                }
            }

            if (Last(decls, "display") == "none" || Last(decls, "visibility") == "hidden" || Last(decls, "opacity") == "0")
            {
                problems.Add($"{selector} should stay visible");
            }
        }

        return problems;
    }

    [Fact]
    public void Run_and_ticket_states_show_a_small_round_dot_before_their_label()
    {
        var problems = DotProblems(Css());
        Assert.True(problems.Count == 0, string.Join("\n", problems));

        Assert.DoesNotContain(CssRules(Css()), r => r.Selectors.Contains(".pill::before"));
        var js = Ui("app.js");
        Assert.Contains("const stateLabel = { running: \"running\", due: \"next round\", you: \"waits for you\", waiting: \"waiting\" };", js, StringComparison.Ordinal);
        Assert.Contains("el(\"span\", { class: a.ended ? \"meta\" : \"meta warn\" }, `${a.ended ? \"done\" : \"cut off\"}", js, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".badge.running::before { content: none; }")]
    [InlineData(".pill.idle::before { height: 0; }")]
    [InlineData(".run > summary .meta.warn::before { width: 0; }")]
    [InlineData(".dot { display: inline; }")]
    [InlineData(".dot { height: 0; }")]
    [InlineData("@media (min-width: 760px) { .pill.paused::before { display: none; } }")]
    public void The_dot_check_rejects_a_dot_that_is_not_generated_or_has_no_size(string rule) =>
        Assert.NotEmpty(DotProblems(Css() + "\n" + rule + "\n"));

    [Theory]
    [InlineData(".run > summary .meta { display: inline-flex; align-items: center; gap: var(--space-sm); }", ".run > summary .meta { align-items: center; gap: var(--space-sm); }")]
    [InlineData(".msg.live .meta { display: flex;", ".msg.live .meta {")]
    public void The_dot_check_rejects_a_dot_whose_label_loses_its_flex_layout(string rule, string withoutLayout)
    {
        var css = Css();
        Assert.Contains(rule, css, StringComparison.Ordinal);
        Assert.NotEmpty(DotProblems(css.Replace(rule, withoutLayout, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(".badge { display: inline; }")]
    [InlineData("@media (min-width: 760px) { .pill { display: block; } }")]
    public void The_dot_check_rejects_a_dot_whose_host_is_not_a_flex_box(string rule) =>
        Assert.NotEmpty(DotProblems(Css() + "\n" + rule + "\n"));

    [Fact]
    public void Phone_tap_targets_stay_44px_and_desktop_controls_only_shrink_from_760px()
    {
        var css = Css();
        var rules = CssRules(css);
        var phone = rules.Where(r => r.Media.Length == 0).ToList();

        Assert.Equal("44px", Tokens(rules)["--space-tap"]);
        foreach (var group in new[]
        {
            new[] { "button", "select", ".linkbtn" },
            [".title a", ".links a", ".run .meta a", ".ev .detail a", ".chat-title a", ".agent .head a", "#friction .run a", ".proposal .k a"],
            ["details > summary"],
            [".idea-form input", ".idea-form textarea"],
            [".chat-form textarea"],
        })
        {
            Assert.True(phone.Any(r => group.All(r.Selectors.Contains) && Has(r.Body, "min-height", "var(--space-tap)")),
                $"{string.Join(", ", group)} should keep min-height var(--space-tap) on a phone");
        }

        Assert.Contains(phone, r => r.Selectors.Contains(".mic") && Has(r.Body, "width", "var(--space-tap)"));
        Assert.All(rules.Where(r => r.Body.Contains("var(--space-control)", StringComparison.Ordinal)),
            r => Assert.Contains("min-width: 760px", r.Media, StringComparison.Ordinal));
    }

    private sealed record CssRule(string Media, IReadOnlyList<string> Selectors, string Body);

    private static IEnumerable<CssRule> Rules(string css, string media, List<string> keyframes)
    {
        var i = 0;
        while (true)
        {
            var open = css.IndexOf('{', i);
            if (open < 0)
            {
                yield break;
            }

            var close = open;
            for (var depth = 0; close < css.Length; close++)
            {
                if (css[close] == '{')
                {
                    depth++;
                }
                else if (css[close] == '}' && --depth == 0)
                {
                    break;
                }
            }

            var prelude = css[i..open].Trim();
            var body = css[(open + 1)..close];
            i = close + 1;
            if (prelude.StartsWith("@keyframes", StringComparison.Ordinal))
            {
                keyframes.Add(prelude["@keyframes".Length..].Trim());
            }
            else if (prelude.StartsWith('@'))
            {
                foreach (var inner in Rules(body, prelude, keyframes))
                {
                    yield return inner;
                }
            }
            else
            {
                var selectors = prelude.Split(',').Select(s => System.Text.RegularExpressions.Regex.Replace(s.Trim(), "\\s+", " ")).ToList();
                yield return new CssRule(media, selectors, body);
            }
        }
    }

    private static IEnumerable<(string Name, string Value)> Declarations(string body) =>
        body.Split(';').Select(d => d.Split(':', 2)).Where(p => p.Length == 2).Select(p => (p[0].Trim(), p[1].Trim()));

    private static bool Has(string body, string name, string value) => Declarations(body).Any(d => d.Name == name && d.Value == value);
}
