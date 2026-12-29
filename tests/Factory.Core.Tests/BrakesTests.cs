using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Xunit;

namespace Factory.Core.Tests;

// The spending, failure-rate and stall brakes (ADR-040): what the factory spent and how its runs
// went, read from its own event log, and the pushes that come once per hold. No GitHub, no model.

public sealed class SpendTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    internal static JsonObject Event(DateTimeOffset ts, int issue = 7, string stage = "refiner", string outcome = "done", double? cost = null,
        string? model = "m", string repo = "o/shop", string? to = null, string? error = null)
    {
        var e = new JsonObject { ["ts"] = ts.ToString("O"), ["repo"] = repo, ["issue"] = issue, ["stage"] = stage, ["actor"] = stage, ["outcome"] = outcome };
        if (model is not null)
        {
            e["model"] = model;
        }

        if (cost is not null)
        {
            e["cost_usd"] = cost;
        }

        if (to is not null)
        {
            e["to_status"] = to;
        }

        if (error is not null)
        {
            e["error"] = error;
        }

        return e;
    }

    [Fact]
    public void An_event_without_cost_usd_costs_nothing()
    {
        Assert.Equal(0, Spend.Cost(Event(Now)));
        Assert.Equal(0, Spend.Cost(Event(Now, cost: -3)));
        Assert.Equal(1.25, Spend.Cost(Event(Now, cost: 1.25)));
        Assert.Equal(0, Spend.Cost(JsonNode.Parse("""{"cost_usd":"lots"}""")!.AsObject()));
    }

    [Fact]
    public void The_month_is_the_utc_month_of_every_product()
    {
        JsonObject[] events =
        [
            Event(new DateTimeOffset(2026, 11, 30, 23, 59, 0, TimeSpan.Zero), cost: 100),   // last month
            Event(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), cost: 2),
            Event(Now, cost: 3, repo: "o/other"),
            Event(new DateTimeOffset(2026, 12, 1, 0, 30, 0, TimeSpan.FromHours(1)), cost: 50),  // 23:30 UTC on Nov 30
            Event(Now),
        ];

        Assert.Equal(5, Spend.Month(events, Now));
    }

    [Fact]
    public void A_ticket_counts_its_own_spend_since_its_last_budget_stop()
    {
        JsonObject[] events =
        [
            Event(Now, cost: 9),
            Event(Now, issue: 8, cost: 40),
            Event(Now, repo: "o/other", cost: 40),
            Event(Now, cost: 7),
        ];

        Assert.Equal(16, Spend.Ticket(events, "o/shop", 7));

        // the stop moved it to needs-human; a human sent it back, and the count starts again
        var after = events.Append(Event(Now, stage: "refiner", outcome: Spend.TicketOutcome, model: null, to: "needs-human"))
            .Append(Event(Now, stage: "human", outcome: "answer", model: null, to: "refining"))
            .Append(Event(Now, cost: 2));
        Assert.Equal(2, Spend.Ticket(after, "o/shop", 7));

        // the daily-limit refusal shares a word but moves nothing: not a stop
        Assert.Equal(16, Spend.Ticket(events.Append(Event(Now, outcome: "budget_exceeded")), "o/shop", 7));
    }

    [Fact]
    public void A_usage_limit_on_the_fallback_too_does_not_trip_the_breaker()
    {
        // ADR-127: 2026-12-21 00:48, Qwen and then Codex out of quota; four reviewer runs stopped and the breaker tripped
        const string limit = "pi's provider stopped with error: Codex error: The usage limit has been reached";
        JsonObject[] events =
        [
            Event(Now - TimeSpan.FromMinutes(30), issue: 116, outcome: Tick.FailedRun, error: limit),
            Event(Now - TimeSpan.FromMinutes(20), issue: 145, outcome: Tick.FailedRun, error: limit),
            Event(Now - TimeSpan.FromMinutes(10), issue: 163, outcome: Tick.FailedRun, error: limit),
            Event(Now - TimeSpan.FromMinutes(5), issue: 9, outcome: Tick.FailedRun, error: "no valid output after 3 attempts"),
        ];

        Assert.Equal(new FailureRate(4, 1), Spend.LastHour(events, Now));
    }

    [Fact]
    public void The_last_hour_counts_stage_runs_and_crashes_and_which_failed()
    {
        JsonObject[] events =
        [
            Event(Now - TimeSpan.FromMinutes(61), outcome: Tick.FailedRun),                 // older than an hour
            Event(Now - TimeSpan.FromMinutes(50)),                                          // a run that worked
            Event(Now - TimeSpan.FromMinutes(40), outcome: Tick.FailedRun, error: "status 429"),   // throttled: a run, not a failure (ADR-127)
            Event(Now - TimeSpan.FromMinutes(30), issue: 8, outcome: Tick.Crashed, model: null),      // a crash names no model
            Event(Now - TimeSpan.FromMinutes(20), outcome: "escalate"),                     // a question is a run that worked
            Event(Now - TimeSpan.FromMinutes(15), outcome: "budget_exceeded"),              // the daily limit refused: nothing ran
            Event(Now - TimeSpan.FromMinutes(10), stage: "tick", outcome: "waits"),         // the tick's own line (ADR-041)
            Event(Now - TimeSpan.FromMinutes(9), stage: StatusRepair.Stage, outcome: "repaired"),
            Event(Now - TimeSpan.FromMinutes(5), stage: "refiner", outcome: "done", model: null, to: "critique"),   // a move, not a run
        ];

        var rate = Spend.LastHour(events, Now);

        Assert.Equal(new FailureRate(4, 1), rate);
        Assert.Equal(0.25, rate.Rate);
        Assert.Equal(0, Spend.LastHour([], Now).Rate);
    }

    [Fact]
    public void One_issues_failures_count_once_and_other_issues_each_count()
    {
        JsonObject[] events =
        [
            Event(Now - TimeSpan.FromMinutes(50), issue: 57, outcome: Tick.FailedRun),
            Event(Now - TimeSpan.FromMinutes(40), issue: 57, outcome: Tick.FailedRun),   // the same issue again: already with Daniel
            Event(Now - TimeSpan.FromMinutes(35), issue: 57, outcome: Tick.Crashed, model: null),
            Event(Now - TimeSpan.FromMinutes(30), issue: 57, outcome: Tick.FailedRun, repo: "o/blog"),   // another repo's 57
            Event(Now - TimeSpan.FromMinutes(20), issue: 9, outcome: Tick.FailedRun),
            Event(Now - TimeSpan.FromMinutes(10), issue: 9),
        ];

        Assert.Equal(new FailureRate(6, 3), Spend.LastHour(events, Now));
    }

    [Fact]
    public void Daniels_reset_starts_the_breakers_hour_again()
    {
        JsonObject[] failures =
        [
            Event(Now - TimeSpan.FromMinutes(40), issue: 57, outcome: Tick.Crashed, model: null),
            Event(Now - TimeSpan.FromMinutes(35), issue: 125, outcome: Tick.Crashed, model: null),
            Event(Now - TimeSpan.FromMinutes(25), issue: 9),
        ];
        var reset = Event(Now - TimeSpan.FromMinutes(20), stage: Tick.Ui, outcome: Spend.BreakerReset, model: null);

        Assert.Equal(new FailureRate(3, 2), Spend.LastHour(failures, Now));
        Assert.Equal(new FailureRate(0, 0), Spend.LastHour([.. failures, reset], Now));   // ADR-082: what came before it no longer counts

        // a failure after the reset counts as before; a reset from the future or over an hour ago changes nothing
        Assert.Equal(new FailureRate(1, 1), Spend.LastHour([.. failures, reset, Event(Now - TimeSpan.FromMinutes(5), issue: 8, outcome: Tick.FailedRun)], Now));
        Assert.Equal(new FailureRate(3, 2), Spend.LastHour([.. failures, Event(Now + TimeSpan.FromMinutes(5), stage: Tick.Ui, outcome: Spend.BreakerReset, model: null)], Now));
        Assert.Equal(new FailureRate(3, 2), Spend.LastHour([.. failures, Event(Now - TimeSpan.FromMinutes(90), stage: Tick.Ui, outcome: Spend.BreakerReset, model: null)], Now));
    }
}

public sealed class TickBrakesTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private static readonly IReadOnlySet<string> StageStatuses = Tick.StageStatuses(
        TransitionRules.Load(Paths), ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml")));

    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-brakes-").FullName;
    private readonly Phone _phone = new();
    private readonly Clock _clock = new(Now);

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private BrakeLedger Ledger => new(Path.Combine(_tmp, "brakes.json"));

    private static BudgetsConfig Budgets(double monthly = 150, double rate = 0.2, int minRuns = 5) => new()
    {
        MonthlyUsd = monthly,
        MonthlyAlertAt = 0.8,
        CircuitBreakers = new() { StageFailureRate1h = rate, MinRuns1h = minRuns },
        Stalls = new() { StatusHours = 12, HumanHours = 48 },
    };

    private TickBrakes Brakes(BudgetsConfig? budgets = null, INotifier? phone = null) =>
        new(budgets ?? Budgets(), Ledger, phone ?? _phone, TextWriter.Null, _clock);

    private sealed class Phone : INotifier
    {
        public List<Notification> Sent { get; } = [];
        public bool Down { get; set; }

        public Task SendAsync(Notification notification, CancellationToken cancellationToken)
        {
            if (Down)
            {
                throw new HttpRequestException("ntfy is down");
            }

            Sent.Add(notification);
            return Task.CompletedTask;
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static JsonObject[] Spent(double usd) => [SpendTests.Event(Now - TimeSpan.FromDays(3), cost: usd)];

    [Fact]
    public void Budgets_yml_sets_every_brake()
    {
        var b = BudgetsConfig.Load(Path.Combine(Paths.Config, "budgets.yml"));

        Assert.Equal(100, b.PerTicketUsd);
        Assert.Equal(5000, b.MonthlyUsd);
        Assert.Equal(0.8, b.MonthlyAlertAt);
        Assert.Equal(0.2, b.CircuitBreakers.StageFailureRate1h);
        Assert.Equal(10, b.CircuitBreakers.MinRuns1h);
        Assert.Equal(2, b.CircuitBreakers.ReopenLimit);
        Assert.Equal(12, b.Stalls.StatusHours);
        Assert.Equal(48, b.Stalls.HumanHours);
    }

    [Fact]
    public async Task Under_the_alert_nothing_holds_and_nothing_is_pushed()
    {
        Assert.Null(await Brakes().HoldAsync(Spent(119), apply: true, CancellationToken.None));
        Assert.Empty(_phone.Sent);
    }

    [Fact]
    public async Task At_80_percent_of_the_month_one_push_and_the_tick_goes_on()
    {
        var brakes = Brakes();

        Assert.Null(await brakes.HoldAsync(Spent(120), apply: true, CancellationToken.None));
        Assert.Null(await brakes.HoldAsync(Spent(130), apply: true, CancellationToken.None));

        var push = Assert.Single(_phone.Sent);
        Assert.Contains("80%", push.Title, StringComparison.Ordinal);
        Assert.Contains("$120.00 of $150.00", push.Body, StringComparison.Ordinal);

        // next month warns again
        _clock.Now = new DateTimeOffset(2027, 1, 20, 0, 0, 0, TimeSpan.Zero);
        await brakes.HoldAsync([SpendTests.Event(_clock.Now, cost: 125)], apply: true, CancellationToken.None);
        Assert.Equal(2, _phone.Sent.Count);
    }

    [Fact]
    public async Task At_100_percent_of_the_month_the_tick_starts_nothing_and_says_why_once()
    {
        var brakes = Brakes();

        var hold = await brakes.HoldAsync(Spent(150), apply: true, CancellationToken.None);
        await brakes.HoldAsync(Spent(151), apply: true, CancellationToken.None);

        Assert.NotNull(hold);
        Assert.Contains("budgets.yml monthly_usd", hold, StringComparison.Ordinal);
        Assert.Contains("`factory stage` by hand still runs", hold, StringComparison.Ordinal);
        var push = Assert.Single(_phone.Sent);
        Assert.Equal(Urgency.High, push.Urgency);
        Assert.Contains("monthly budget", push.Title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_monthly_limit_means_no_monthly_brake()
    {
        Assert.Null(await Brakes(Budgets(monthly: 0)).HoldAsync(Spent(10_000), apply: true, CancellationToken.None));
        Assert.Empty(_phone.Sent);
    }

    [Fact]
    public async Task Without_apply_it_says_what_holds_but_pushes_and_records_nothing()
    {
        var hold = await Brakes().HoldAsync(Spent(200), apply: false, CancellationToken.None);

        Assert.NotNull(hold);
        Assert.Empty(_phone.Sent);
        Assert.False(File.Exists(Ledger.Path));
    }

    [Fact]
    public async Task A_lost_push_is_not_recorded_so_the_next_tick_sends_it()
    {
        _phone.Down = true;
        var brakes = Brakes();
        await brakes.HoldAsync(Spent(150), apply: true, CancellationToken.None);
        _phone.Down = false;
        await brakes.HoldAsync(Spent(150), apply: true, CancellationToken.None);

        Assert.Single(_phone.Sent);
    }

    private static JsonObject[] Runs(int ok, int failed) =>
    [
        .. Enumerable.Range(0, ok).Select(i => SpendTests.Event(Now - TimeSpan.FromMinutes(10 + i))),
        .. Enumerable.Range(0, failed).Select(i => SpendTests.Event(Now - TimeSpan.FromMinutes(5 + i), issue: 100 + i, outcome: Tick.Crashed, model: null)),   // each on its own issue
    ];

    [Fact]
    public async Task Above_the_failure_rate_the_tick_pauses_with_one_push_per_episode()
    {
        var brakes = Brakes();

        var hold = await brakes.HoldAsync(Runs(ok: 3, failed: 2), apply: true, CancellationToken.None);
        await brakes.HoldAsync(Runs(ok: 3, failed: 2), apply: true, CancellationToken.None);

        Assert.NotNull(hold);
        Assert.Contains("runs on 2 issue(s) failed or crashed in the last hour's 5 stage runs (40%", hold, StringComparison.Ordinal);
        Assert.Contains("paused", Assert.Single(_phone.Sent).Title, StringComparison.Ordinal);

        // the hour moved on: the episode ends, and the next one pushes again
        Assert.Null(await brakes.HoldAsync(Runs(ok: 5, failed: 0), apply: true, CancellationToken.None));
        await brakes.HoldAsync(Runs(ok: 3, failed: 2), apply: true, CancellationToken.None);
        Assert.Equal(2, _phone.Sent.Count);
    }

    [Theory]
    [InlineData(4, 1, false)]   // exactly 20% is not above it
    [InlineData(1, 3, false)]   // 4 runs: too few to judge
    [InlineData(0, 5, true)]
    public async Task The_rate_is_judged_above_the_limit_on_enough_runs(int ok, int failed, bool holds)
    {
        var hold = await Brakes().HoldAsync(Runs(ok, failed), apply: true, CancellationToken.None);

        Assert.Equal(holds, hold is not null);
    }

    [Fact]
    public async Task The_month_s_stop_is_the_reason_given_when_both_hold()
    {
        var events = Spent(150).Concat(Runs(ok: 0, failed: 5)).ToArray();

        var hold = await Brakes().HoldAsync(events, apply: true, CancellationToken.None);

        Assert.Contains("monthly_usd", hold, StringComparison.Ordinal);
        Assert.Equal(2, _phone.Sent.Count);   // each brake still pushes its own
    }

    private static OpenIssue Issue(int number, string status, DateTimeOffset? created = null) => new(number, ["status:" + status, "type:feature"], created);

    private static JsonObject Moved(int issue, string to, TimeSpan ago, string stage = "system") =>
        SpendTests.Event(Now - ago, issue: issue, stage: stage, outcome: "picked", model: null, to: to);

    [Fact]
    public void A_stage_status_stalls_after_status_hours_counted_from_the_move_into_it()
    {
        JsonObject[] events =
        [
            Moved(12, "in-dev", TimeSpan.FromHours(70)),   // Thursday
            SpendTests.Event(Now - TimeSpan.FromHours(1), issue: 12, stage: "developer", outcome: Tick.Crashed, model: null),
            Moved(13, "refining", TimeSpan.FromHours(11)),
        ];

        var stalls = TickBrakes.Find("o/shop", [Issue(12, "in-dev"), Issue(13, "refining")], events, StageStatuses, Budgets().Stalls, Now);

        var stall = Assert.Single(stalls);
        Assert.Equal((12, "in-dev", false), (stall.Issue, stall.Status, stall.WaitsForHuman));
        Assert.Equal(Now - TimeSpan.FromHours(70), stall.Since);
    }

    [Fact]
    public void Waiting_for_a_human_stalls_only_after_human_hours()
    {
        JsonObject[] events =
        [
            Moved(1, "needs-human", TimeSpan.FromHours(47)),
            Moved(2, "needs-human", TimeSpan.FromHours(49)),
            Moved(3, "ready-to-merge", TimeSpan.FromHours(50)),
        ];
        OpenIssue[] issues = [Issue(1, "needs-human"), Issue(2, "needs-human"), Issue(3, "ready-to-merge")];

        var stalls = TickBrakes.Find("o/shop", issues, events, StageStatuses, Budgets().Stalls, Now);

        Assert.Equal([2, 3], stalls.Select(s => s.Issue));
        Assert.All(stalls, s => Assert.True(s.WaitsForHuman));
    }

    [Fact]
    public void An_approved_review_waits_for_a_human_from_the_approval()
    {
        JsonObject[] events =
        [
            Moved(5, "in-review", TimeSpan.FromHours(60)),
            SpendTests.Event(Now - TimeSpan.FromHours(30), issue: 5, stage: "reviewer", outcome: Tick.Approved, model: null),
        ];

        Assert.Empty(TickBrakes.Find("o/shop", [Issue(5, "in-review")], events, StageStatuses, Budgets().Stalls, Now));

        var later = TickBrakes.Find("o/shop", [Issue(5, "in-review")], events, StageStatuses, Budgets().Stalls, Now + TimeSpan.FromHours(20));
        var stall = Assert.Single(later);
        Assert.True(stall.WaitsForHuman);
        Assert.Equal(Now - TimeSpan.FromHours(30), stall.Since);
    }

    [Fact]
    public void Queues_and_unknown_statuses_never_stall_and_a_repair_doesn_t_restart_the_clock()
    {
        JsonObject[] events =
        [
            Moved(1, "planned", TimeSpan.FromDays(30)),
            Moved(2, "ready", TimeSpan.FromDays(30)),
            Moved(3, "critique", TimeSpan.FromHours(20)),
            Moved(3, "critique", TimeSpan.FromHours(1), stage: StatusRepair.Stage),
        ];
        OpenIssue[] issues =
        [
            Issue(1, "planned"), Issue(2, "ready"), Issue(3, "critique"),
            new(4, ["status:in-dev", "status:in-review"]),   // two statuses: the repair's business
            new(5, ["type:feature"]),
        ];

        var stall = Assert.Single(TickBrakes.Find("o/shop", issues, events, StageStatuses, Budgets().Stalls, Now));

        Assert.Equal((3, Now - TimeSpan.FromHours(20)), (stall.Issue, stall.Since));
    }

    [Fact]
    public void Without_a_recorded_move_the_clock_starts_at_the_issue_s_creation()
    {
        OpenIssue[] issues = [Issue(1, "refining", Now - TimeSpan.FromHours(13)), Issue(2, "refining")];

        var stall = Assert.Single(TickBrakes.Find("o/shop", issues, [], StageStatuses, Budgets().Stalls, Now));

        Assert.Equal(1, stall.Issue);
        Assert.Empty(TickBrakes.Find("o/shop", issues, [], StageStatuses, new StallsConfig(), Now));   // 0 hours: off
    }

    [Fact]
    public async Task A_sandbox_that_is_down_pauses_its_product_with_one_push_per_episode()
    {
        const string Down = "sandbox shop can't reach its proxy";
        Task<string?> Round(string? problem, string product = "shop") => Brakes().SandboxAsync(product, problem, apply: true, CancellationToken.None);

        Assert.Equal(Down, await Round(Down));
        Assert.Empty(_phone.Sent);            // a restart of the VPS that heals within a round pushes nothing
        Assert.Null(await Round(null));
        Assert.Equal(Down, await Round(Down));
        Assert.Empty(_phone.Sent);

        Assert.Equal(Down, await Round(Down));
        Assert.Equal(Down, await Round(Down));
        Assert.Contains("shop paused", Assert.Single(_phone.Sent).Title, StringComparison.Ordinal);
        Assert.Null(await Round(null, "other"));   // another product's health is its own

        Assert.Null(await Round(null));
        await Round(Down);
        await Round(Down);
        Assert.Equal(2, _phone.Sent.Count);
    }

    [Fact]
    public async Task A_sandbox_that_is_down_is_only_told_without_apply()
    {
        Assert.Equal("down", await Brakes().SandboxAsync("shop", "down", apply: false, CancellationToken.None));
        Assert.Equal("down", await Brakes().SandboxAsync("shop", "down", apply: false, CancellationToken.None));

        Assert.Empty(_phone.Sent);
        Assert.False(File.Exists(Ledger.Path));
    }

    [Fact]
    public async Task Each_stall_pushes_once_and_a_new_stall_of_the_issue_pushes_again()
    {
        var brakes = Brakes();
        List<JsonObject> events = [Moved(12, "in-dev", TimeSpan.FromHours(30))];

        await brakes.StallsAsync("o/shop", [Issue(12, "in-dev")], events, StageStatuses, apply: true, CancellationToken.None);
        await brakes.StallsAsync("o/shop", [Issue(12, "in-dev")], events, StageStatuses, apply: true, CancellationToken.None);

        var push = Assert.Single(_phone.Sent);
        Assert.Equal("#12 stuck in in-dev (o/shop)", push.Title);
        Assert.Contains("30 h", push.Body, StringComparison.Ordinal);
        Assert.Equal(Urgency.High, push.Urgency);
        Assert.Equal(new Uri("https://github.com/o/shop/issues/12"), push.Link);

        // it moved on and got stuck again
        events.Add(Moved(12, "in-review", TimeSpan.FromHours(20)));
        await brakes.StallsAsync("o/shop", [Issue(12, "in-review")], events, StageStatuses, apply: true, CancellationToken.None);
        Assert.Equal(2, _phone.Sent.Count);
    }

    [Fact]
    public async Task A_stall_seen_without_apply_is_listed_but_not_pushed()
    {
        var stalls = await Brakes().StallsAsync("o/shop", [Issue(12, "in-dev")], [Moved(12, "in-dev", TimeSpan.FromHours(30))], StageStatuses, apply: false, CancellationToken.None);

        Assert.Single(stalls);
        Assert.Empty(_phone.Sent);
    }

    [Fact]
    public void The_ledger_keeps_keys_survives_a_broken_file_and_forgets_old_keys()
    {
        var ledger = Ledger;
        ledger.Add("a", Now);
        ledger.Add("b", Now);
        ledger.Remove("a", Now);

        Assert.False(ledger.Has("a"));
        Assert.True(new BrakeLedger(ledger.Path).Has("b"));

        ledger.Add("c", Now + BrakeLedger.Keep);   // writing a quarter later drops "b"
        Assert.False(ledger.Has("b"));
        Assert.True(ledger.Has("c"));

        File.WriteAllText(ledger.Path, "{not json");
        Assert.False(ledger.Has("c"));
        ledger.Add("d", Now);
        Assert.True(ledger.Has("d"));
    }

    [Fact]
    public void The_stage_statuses_are_where_the_tick_s_roles_work()
    {
        Assert.Equal(["critique", "design", "idea", "in-dev", "in-review", "plan-review", "proposed", "refining"], StageStatuses.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void An_open_issue_list_carries_the_creation_time_when_gh_gives_it()
    {
        var issues = OpenIssue.ParseList("""
            [{"number":2,"labels":[],"createdAt":"2026-12-11T09:30:00Z"},{"number":1,"labels":[{"name":"status:ready"}]}]
            """);

        Assert.Null(issues[0].CreatedAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 9, 30, 0, TimeSpan.Zero), issues[1].CreatedAt);
    }
}

public sealed class TicketBudgetTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-ticket-budget-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private IssueStage Stage(IGh gh) => new(Rules, IssueStageTests.Loops, gh, new EventLog(Path.Combine(_tmp, "events.jsonl")));

    [Theory]
    [InlineData("refining")]
    [InlineData("critique")]
    [InlineData("in-dev")]
    [InlineData("in-review")]
    public void A_ticket_over_budget_goes_to_a_human_flagged_from_every_status_a_stage_works_on(string from)
    {
        var decision = Stage(new PostedCommentTests.Gh()).OverBudget(from, 15.5, 15, "refiner");

        Assert.Equal((Spend.TicketOutcome, "needs-human"), (decision.On, decision.To));
        Assert.Equal([IssueStage.BudgetLabel], decision.Flags);
        Assert.Contains("$15.50 reached budgets.yml per_ticket_usd $15.00", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_system_moves_on_the_ticket_budget_and_never_from_a_human_s_status()
    {
        Assert.Null(Stage(new PostedCommentTests.Gh()).OverBudget("needs-human", 20, 15, "refiner").To);
        Assert.Null(Rules.Resolve("refining", "refiner", Spend.TicketOutcome).To);
    }

    [Fact]
    public async Task The_stop_is_a_comment_a_flagged_move_and_an_event_the_spend_restarts_from()
    {
        var gh = new PostedCommentTests.Gh(IssueStageTestsJson("in-dev"));
        var stage = Stage(gh);
        var events = new EventLog(Path.Combine(_tmp, "events.jsonl"));
        events.Append(new StageEvent { Ts = DateTimeOffset.UtcNow, Repo = "o/shop", Issue = 7, Stage = "developer", Actor = "developer", Model = "m", Outcome = "done", CostUsd = 16 });

        var spent = Spend.Ticket(new EventReader(events.Path).All(), "o/shop", 7);
        await stage.ApplyAsync("o/shop", 7, "developer", "in-dev", stage.OverBudget("in-dev", spent, 15, "developer"), IssueStage.OverBudgetComment("developer", spent, 15),
            CancellationToken.None, actor: TransitionRules.SystemActor);

        Assert.Contains("$16.00", gh.Stdins[1], StringComparison.Ordinal);
        Assert.Equal(["--add-label", IssueStage.BudgetLabel], gh.Calls[2].Skip(9));
        Assert.Equal(0, Spend.Ticket(new EventReader(events.Path).All(), "o/shop", 7));
        Assert.Equal("in-dev", new EventReader(events.Path).OriginOf("o/shop", 7));   // /answer goes back to in-dev
    }

    internal static string IssueStageTestsJson(string status, string comments = "[]") =>
        "{\"title\":\"t\",\"body\":\"b\",\"state\":\"OPEN\",\"labels\":[{\"name\":\"status:" + status + "\"}],\"comments\":" + comments + ",\"author\":{\"login\":\"someone\"}}";
}

public sealed class NoOutputTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-no-output-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private IssueStage Stage(IGh gh) => new(Rules, IssueStageTests.Loops, gh, new EventLog(Path.Combine(_tmp, "events.jsonl")));

    [Theory]
    [InlineData("refining")]
    [InlineData("critique")]
    [InlineData("in-dev")]
    [InlineData("in-review")]
    public void A_stage_with_no_valid_output_takes_the_issue_to_a_human_from_every_status_a_stage_works_on(string from)
    {
        var decision = Stage(new PostedCommentTests.Gh()).NoOutput(from, "refiner");

        Assert.Equal((IssueStage.NoOutputOutcome, "needs-human"), (decision.On, decision.To));
        Assert.Empty(decision.Flags);
    }

    [Fact]
    public void Only_the_system_moves_on_no_output_and_never_from_a_human_s_status()
    {
        Assert.Null(Stage(new PostedCommentTests.Gh()).NoOutput("needs-human", "refiner").To);
        Assert.Null(Stage(new PostedCommentTests.Gh()).NoOutput("planned", "refiner").To);
        Assert.Null(Rules.Resolve("refining", "refiner", IssueStage.NoOutputOutcome).To);
    }

    [Theory]
    [InlineData("no valid output after 2 attempts: /problem: maxLength", false)]
    [InlineData("pi exited 1: boom", false)]
    [InlineData(null, false)]
    [InlineData("pi's provider stopped with error: status 429", true)]
    [InlineData("Rate limit reached", true)]
    [InlineData("usage limit for this month", true)]
    [InlineData("pi's provider stopped with error: 429: {\"message\":\"Allocated quota exceeded, please increase your quota limit.\"}", true)]   // Qwen, ADR-120
    [InlineData("Allocated quota exceeded", true)]
    [InlineData("You exceeded your current quota: insufficient_quota", true)]
    [InlineData("a test on line 429 failed", false)]
    public void A_throttled_run_retries_by_itself_any_other_failure_waits_for_a_human(string? error, bool throttled) =>
        Assert.Equal(throttled, Tick.IsThrottledError(error));

    [Fact]
    public void The_comment_shows_the_executor_s_error_cut_and_without_a_fence_it_could_close()
    {
        var error = "no valid output: `x`\n" + new string('a', IssueStage.NoOutputReasonLimit + 50);

        var comment = IssueStage.NoOutputComment("refiner", error);

        Assert.Contains("### ⏹️ The refiner gave no valid output", comment, StringComparison.Ordinal);
        Assert.Contains("no valid output: 'x' ", comment, StringComparison.Ordinal);
        Assert.Contains("…`", comment, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('a', IssueStage.NoOutputReasonLimit), comment, StringComparison.Ordinal);
        Assert.Contains("`/answer <what to change>`", comment, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_stop_is_a_comment_a_move_and_an_event_answer_returns_to()
    {
        var gh = new PostedCommentTests.Gh(TicketBudgetTests.IssueStageTestsJson("refining"));
        var stage = Stage(gh);
        var events = new EventLog(Path.Combine(_tmp, "events.jsonl"));

        await stage.ApplyAsync("o/shop", 10, "refiner", "refining", stage.NoOutput("refining", "refiner"),
            IssueStage.NoOutputComment("refiner", "no valid output after 2 attempts: /problem: maxLength"), CancellationToken.None, actor: TransitionRules.SystemActor);

        Assert.Contains("/problem: maxLength", gh.Stdins[1], StringComparison.Ordinal);
        Assert.Equal("refining", new EventReader(events.Path).OriginOf("o/shop", 10));   // /answer goes back to refining
    }
}

public sealed class PostedCommentTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private const string Factory = "ddagents-ai";
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-posted-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private EventLog Events => new(Path.Combine(_tmp, "events.jsonl"));

    /// <summary>Answers `issue view` and `pr view` with what it was given; records every call.</summary>
    internal sealed class Gh(string issueJson = "{}", string prJson = "{}") : IGh
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public List<string?> Stdins { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add(args);
            Stdins.Add(stdin);
            var stdout = (args[0], args[1]) switch
            {
                ("issue", "view") => issueJson,
                ("pr", "view") => prJson,
                _ => "",
            };
            return Task.FromResult(new AgentResult(0, stdout, "", false, TimeSpan.Zero));
        }
    }

    private static string Comment(string author, string body, long id, string where = "issues/7") =>
        new JsonObject
        {
            ["author"] = new JsonObject { ["login"] = author },
            ["body"] = body,
            ["url"] = $"https://github.com/o/shop/{where}#issuecomment-{id}",
        }.ToJsonString();

    [Fact]
    public void The_turn_counts_the_issue_s_recorded_moves_but_not_repairs()
    {
        JsonObject[] events =
        [
            SpendTests.Event(DateTimeOffset.UtcNow, to: "refining", model: null),
            SpendTests.Event(DateTimeOffset.UtcNow),                                              // a run: no move
            SpendTests.Event(DateTimeOffset.UtcNow, outcome: Tick.Crashed, model: null),         // a crash: no move
            SpendTests.Event(DateTimeOffset.UtcNow, stage: StatusRepair.Stage, to: "refining", model: null),
            SpendTests.Event(DateTimeOffset.UtcNow, issue: 8, to: "refining", model: null),
            SpendTests.Event(DateTimeOffset.UtcNow, repo: "o/other", to: "refining", model: null),
            SpendTests.Event(DateTimeOffset.UtcNow, to: "critique", model: null),
        ];

        Assert.Equal(2, PostedComment.Turn(events, "o/shop", 7));
        Assert.Equal("<!-- factory:post refiner issue=7 turn=2 -->", PostedComment.Marker("refiner", 7, 2));
    }

    [Fact]
    public void Only_the_factory_s_own_marked_comment_is_found()
    {
        var marker = PostedComment.Marker("refiner", 7, 1);
        IssueComment[] comments =
        [
            new(Factory, $"old\n{PostedComment.Marker("refiner", 7, 0)}", "https://github.com/o/shop/issues/7#issuecomment-1"),
            new("someone", $"copied {marker}", "https://github.com/o/shop/issues/7#issuecomment-2"),
            new("DDAGENTS-AI", $"spec\n{marker}", "https://github.com/o/shop/issues/7#issuecomment-3"),
            new(Factory, $"spec\n{marker}", null),
        ];

        Assert.Equal(3, PostedComment.Find(comments, marker, Factory));
        Assert.Null(PostedComment.Find(comments, marker, null));
        Assert.Null(PostedComment.Find(comments[..2], marker, Factory));
        Assert.Null(PostedComment.Id("https://github.com/o/shop/issues/7#issuecomment-12;rm"));
        Assert.Equal(12, PostedComment.Id("https://github.com/o/shop/pull/5#issuecomment-12"));
    }

    [Fact]
    public async Task A_retried_stage_edits_its_comment_from_this_turn_instead_of_posting_again()
    {
        var marker = PostedComment.Marker("refiner", 7, 0);
        var comments = $"[{Comment(Factory, $"first try\n\n{marker}\n", 4242)}]";
        var gh = new Gh(TicketBudgetTests.IssueStageTestsJson("refining", comments));
        var stage = new IssueStage(Rules, IssueStageTests.Loops, gh, Events, factoryLogin: Factory);

        await stage.ApplyAsync("o/shop", 7, "refiner", "refining", new("done", "critique", "test", [], null), "## Spec, second try", CancellationToken.None);

        Assert.Equal(["view", "--method", "edit"], gh.Calls.Select(c => c[1]));
        Assert.Equal(["api", "--method", "PATCH", "repos/o/shop/issues/comments/4242", "--input", "-"], gh.Calls[1]);
        Assert.Equal($"## Spec, second try\n\n{marker}\n", JsonNode.Parse(gh.Stdins[1]!)!["body"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_marker_from_another_turn_or_another_account_posts_a_new_comment()
    {
        var comments = $"[{Comment(Factory, PostedComment.Marker("refiner", 7, 5), 1)},{Comment("someone", PostedComment.Marker("refiner", 7, 0), 2)}]";
        var gh = new Gh(TicketBudgetTests.IssueStageTestsJson("refining", comments));
        var stage = new IssueStage(Rules, IssueStageTests.Loops, gh, Events, factoryLogin: Factory);

        await stage.ApplyAsync("o/shop", 7, "refiner", "refining", new("done", "critique", "test", [], null), "## Spec", CancellationToken.None);

        Assert.Equal(["view", "comment", "edit"], gh.Calls.Select(c => c[1]));
    }

    [Fact]
    public async Task A_failed_edit_stops_before_the_label_moves()
    {
        var gh = new FailingGh();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => PostedComment.PostAsync(gh, "o/shop", "issue", 7, "b", "m",
            [new IssueComment(Factory, "x m", "https://github.com/o/shop/issues/7#issuecomment-9")], Factory, CancellationToken.None));

        Assert.StartsWith("gh api (edit comment) failed", ex.Message, StringComparison.Ordinal);
    }

    private sealed class FailingGh : IGh
    {
        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken) =>
            Task.FromResult(new AgentResult(1, "", "HTTP 404", false, TimeSpan.Zero));
    }

    [Fact]
    public async Task A_retried_review_edits_its_comment_on_the_pr()
    {
        var head = new string('c', 40);
        var marker = PostedComment.Marker("reviewer", 7, 0);
        var prComments = $"[{Comment(Factory, $"old review\n\n{marker}\n", 77, "pull/12")}]";
        var gh = new Gh(TicketBudgetTests.IssueStageTestsJson("in-review"), PullRequestTests.Pr(head: head, comments: prComments));
        var run = new ReviewRun(new IssueStage(Rules, IssueStageTests.Loops, gh, Events, factoryLogin: Factory), gh, Events, Factory);
        var pr = PullRequestSnapshot.Parse(PullRequestTests.Pr(head: head, comments: prComments));
        var request = new StageRequest("reviewer", new ProductRegistration("shop", ["o/shop"]), 7, [], "/home/agent/work/shop-7");
        var review = ReviewSchemaTests.Review("approve");

        await run.FinishAsync(request, new(StageOutcome.Done, review, 1, null, null, "trace-1"), "in-review", pr, post: true, CancellationToken.None);

        Assert.Contains(gh.Calls, c => c.SequenceEqual(["api", "--method", "PATCH", "repos/o/shop/issues/comments/77", "--input", "-"]));
        Assert.DoesNotContain(gh.Calls, c => c[0] == "pr" && c[1] == "comment");
        Assert.Equal(77, PostedComment.Id(pr.Comments[0].Url));
    }
}
