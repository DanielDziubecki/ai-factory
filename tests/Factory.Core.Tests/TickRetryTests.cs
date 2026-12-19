using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Xunit;

namespace Factory.Core.Tests;

// ADR-038: a throttled or crashed stage comes back by itself after a pause, and a crash is an
// event plus one push, never a silent loop.

public sealed class TickRetryTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private static readonly ModelsConfig Models = ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml"));
    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-retry-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private string EventsPath => Path.Combine(_tmp, "events.jsonl");

    private void Failed(string error, string? model = "m/x", string outcome = Tick.FailedRun, DateTimeOffset? at = null, int issue = 12, string stage = "developer") =>
        new EventLog(EventsPath).Append(new StageEvent
        {
            Ts = at ?? T0,
            Repo = "o/shop",
            Issue = issue,
            Stage = stage,
            Actor = model is null ? TransitionRules.SystemActor : stage,
            Model = model,
            Attempt = model is null ? null : 1,
            Outcome = outcome,
            Error = error,
        });

    private TickStep Step(TimeSpan after) => StepAt(T0 + after);

    private TickStep StepAt(DateTimeOffset now, TimeSpan? retryAfter = null) =>
        Assert.Single(Tick.Plan("o/shop", [new OpenIssue(12, ["status:in-dev"])], Rules, Models, new EventReader(EventsPath),
            TickState.Idle with { Now = now, RetryAfter = retryAfter ?? TimeSpan.FromMinutes(30) }));

    /// <summary>The injection gate's record StageCommand writes before each issue-stage run (outcome 'clean' when clean).</summary>
    private void Gate(DateTimeOffset at, int issue = 12, string outcome = "clean", string stage = "developer") => new EventLog(EventsPath).Append(new StageEvent
    {
        Ts = at,
        Repo = "o/shop",
        Issue = issue,
        Stage = Factory.Core.Attention.InjectionGate.EventStage,
        Actor = stage,
        Outcome = outcome,
    });

    private void Approval(DateTimeOffset at, string? fallbackFrom) => new EventLog(EventsPath).Append(new StageEvent
    {
        Ts = at,
        Repo = "o/shop",
        Issue = 12,
        Stage = "reviewer",
        Actor = "reviewer",
        Outcome = Tick.Approved,
        HeadSha = new string('a', 40),
        FallbackFrom = fallbackFrom,
    });

    private TickStep ReviewStepAt(DateTimeOffset now) =>
        Assert.Single(Tick.Plan("o/shop", [new OpenIssue(12, ["status:in-review"])], Rules, Models, new EventReader(EventsPath),
            TickState.Idle with { Now = now, RetryAfter = TimeSpan.FromMinutes(30) }));

    [Fact]
    public void A_fallback_approval_is_reviewed_again_on_the_configured_judge_after_a_doubling_pause()
    {
        // ADR-094: openai-codex hit its limit, Claude reviewed Claude's code; that approval isn't the gate's
        Approval(T0, "openai-codex");

        var waiting = ReviewStepAt(T0 + TimeSpan.FromMinutes(29));
        Assert.Null(waiting.Role);
        Assert.Contains("reviews again on openai-codex after", waiting.Reason, StringComparison.Ordinal);
        var again = ReviewStepAt(T0 + TimeSpan.FromMinutes(30));
        Assert.Equal("reviewer", again.Role);
        Assert.Contains("(ADR-094)", again.Reason, StringComparison.Ordinal);

        Approval(T0 + TimeSpan.FromMinutes(31), "openai-codex");   // still limited: the fallback approved again
        Assert.Null(ReviewStepAt(T0 + TimeSpan.FromMinutes(31 + 59)).Role);   // the pause doubles
        Assert.Equal("reviewer", ReviewStepAt(T0 + TimeSpan.FromMinutes(31 + 60)).Role);

        Approval(T0 + TimeSpan.FromMinutes(100), null);   // openai-codex approved: an ordinary approval, the gate's
        Assert.Null(ReviewStepAt(T0 + TimeSpan.FromHours(10)).Role);
    }

    private const string Throttle = "pi's provider stopped with error: Incomplete Claude Code upstream response (status 429, upstream said: This request would exceed your account's rate limit)";

    /// <summary>N runs of [clean gate, throttled developer run], 32 minutes apart; returns the newest run's time.</summary>
    private DateTimeOffset Throttles(int n, DateTimeOffset start, int issue = 12)
    {
        var at = start;
        for (var i = 0; i < n; i++)
        {
            at = start + TimeSpan.FromMinutes(32 * i);
            Gate(at - TimeSpan.FromSeconds(5), issue);
            Failed(Throttle, at: at, issue: issue);
        }

        return at;
    }

    [Theory]
    [InlineData("pi's provider stopped with error: Incomplete Claude Code upstream response (status 429, upstream said: rate limit)")]
    [InlineData("You have hit your usage limit")]
    public void A_throttled_run_waits_out_the_pause_then_runs_again(string error)
    {
        Failed(error);

        var early = Step(TimeSpan.FromMinutes(10));
        Assert.Null(early.Role);
        Assert.Contains("throttled", early.Reason, StringComparison.Ordinal);
        Assert.Equal("developer", Step(TimeSpan.FromMinutes(31)).Role);
    }

    [Fact]
    public void A_throttled_run_after_a_clean_gate_waits_the_base_pause()
    {
        Gate(T0 - TimeSpan.FromSeconds(5));
        Failed(Throttle);

        var early = Step(TimeSpan.FromMinutes(29));
        Assert.Null(early.Role);
        Assert.Contains("throttled", early.Reason, StringComparison.Ordinal);
        Assert.Equal("developer", Step(TimeSpan.FromMinutes(31)).Role);
    }

    [Theory]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(3, 120)]
    [InlineData(4, 240)]
    [InlineData(6, 240)]
    public void Consecutive_throttles_double_the_pause_up_to_eight_times_the_base(int throttles, int pauseMinutes)
    {
        var newest = Throttles(throttles, T0);

        var early = StepAt(newest + TimeSpan.FromMinutes(pauseMinutes - 1));
        Assert.Null(early.Role);
        Assert.Contains("throttled", early.Reason, StringComparison.Ordinal);
        Assert.Equal("developer", StepAt(newest + TimeSpan.FromMinutes(pauseMinutes + 1)).Role);
    }

    [Fact]
    public void The_wait_reason_names_the_doubled_retry_time()
    {
        var newest = Throttles(3, T0);

        var step = StepAt(newest + TimeSpan.FromMinutes(119));
        var again = (newest + TimeSpan.FromMinutes(120)).UtcDateTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains($"after {again} UTC", step.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("success")]
    [InlineData("crash")]
    public void Another_developer_outcome_restarts_the_streak(string between)
    {
        var earlier = Throttles(2, T0);
        var mid = earlier + TimeSpan.FromMinutes(70);
        Gate(mid - TimeSpan.FromSeconds(5));
        switch (between)
        {
            case "schema":
                Failed("the answer didn't match development.schema.json", at: mid);
                break;
            case "success":
                Failed("", outcome: "in-review", at: mid);
                break;
            default:
                Failed("boom", model: null, outcome: Tick.Crashed, at: mid);
                break;
        }

        var newest = mid + TimeSpan.FromMinutes(40);
        Gate(newest - TimeSpan.FromSeconds(5));
        Failed(Throttle, at: newest);

        Assert.Null(StepAt(newest + TimeSpan.FromMinutes(29)).Role);
        Assert.Equal("developer", StepAt(newest + TimeSpan.FromMinutes(31)).Role);
    }

    [Fact]
    public void A_gate_record_that_is_not_clean_restarts_the_streak()
    {
        var earlier = Throttles(2, T0);
        Gate(earlier + TimeSpan.FromMinutes(70), outcome: "unavailable");
        var newest = earlier + TimeSpan.FromMinutes(100);
        Gate(newest - TimeSpan.FromSeconds(5));
        Failed(Throttle, at: newest);

        Assert.Null(StepAt(newest + TimeSpan.FromMinutes(29)).Role);
        Assert.Equal("developer", StepAt(newest + TimeSpan.FromMinutes(31)).Role);
    }

    private void Repair(DateTimeOffset at) => new EventLog(EventsPath).Append(new StageEvent
    {
        Ts = at,
        Repo = "o/shop",
        Issue = 12,
        Stage = StatusRepair.Stage,
        Actor = TransitionRules.SystemActor,
        Outcome = "repaired",
    });

    private void Wait(DateTimeOffset at) => new EventLog(EventsPath).Append(new StageEvent
    {
        Ts = at,
        Repo = "o/shop",
        Issue = 12,
        Stage = Tick.WaitStage,
        Actor = TransitionRules.SystemActor,
        Outcome = Tick.Waits,
        Reason = "its last developer run was throttled by the provider; it runs again after 10:30 UTC",
    });

    [Fact]
    public void Repairs_and_journaled_waits_neither_end_nor_extend_the_streak()
    {
        var at = T0;
        for (var i = 0; i < 3; i++)
        {
            at = T0 + TimeSpan.FromMinutes(32 * i);
            Repair(at - TimeSpan.FromSeconds(10));
            Gate(at - TimeSpan.FromSeconds(5));
            Failed(Throttle, at: at);
            Wait(at + TimeSpan.FromMinutes(1));
            Repair(at + TimeSpan.FromMinutes(2));
        }

        Assert.Null(StepAt(at + TimeSpan.FromMinutes(119)).Role);
        Assert.Equal("developer", StepAt(at + TimeSpan.FromMinutes(121)).Role);
    }

    private void RunRequested(DateTimeOffset at) => new EventLog(EventsPath).Append(new StageEvent
    {
        Ts = at,
        Repo = "o/shop",
        Issue = 12,
        Stage = Tick.Ui,
        Actor = "daniel",
        Outcome = Tick.RunRequested,
    });

    [Fact]
    public void A_run_requested_from_the_ui_overrides_the_backoff()
    {
        var newest = Throttles(3, T0);
        var request = newest + TimeSpan.FromMinutes(5);
        RunRequested(request);

        var step = StepAt(request);
        Assert.Equal("developer", step.Role);
        Assert.Contains("run requested from the UI", step.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_requested_from_the_ui_ends_the_streak()
    {
        var earlier = Throttles(3, T0);
        RunRequested(earlier + TimeSpan.FromMinutes(5));
        var newest = earlier + TimeSpan.FromMinutes(6);
        Gate(newest - TimeSpan.FromSeconds(5));
        Failed(Throttle, at: newest);

        Assert.Null(StepAt(newest + TimeSpan.FromMinutes(29)).Role);
        Assert.Equal("developer", StepAt(newest + TimeSpan.FromMinutes(31)).Role);
    }

    [Theory]
    [InlineData("reviewer", true)]
    [InlineData("refiner", false)]
    public void A_run_of_another_role_ends_the_developer_streak(string other, bool throttled)
    {
        var earlier = Throttles(2, T0);
        var mid = earlier + TimeSpan.FromMinutes(40);
        Gate(mid - TimeSpan.FromSeconds(5), stage: other);
        if (throttled)
        {
            Failed(Throttle, at: mid, stage: other);
        }
        else
        {
            Failed("", outcome: "critique", at: mid, stage: other);
        }

        var newest = mid + TimeSpan.FromMinutes(40);
        Gate(newest - TimeSpan.FromSeconds(5));
        Failed(Throttle, at: newest);

        Assert.Null(StepAt(newest + TimeSpan.FromMinutes(29)).Role);
        Assert.Equal("developer", StepAt(newest + TimeSpan.FromMinutes(31)).Role);
    }

    [Fact]
    public void Crashes_in_a_row_keep_the_fixed_pause()
    {
        var at = T0;
        for (var i = 0; i < 3; i++)
        {
            at = T0 + TimeSpan.FromMinutes(32 * i);
            Gate(at - TimeSpan.FromSeconds(5));
            Failed("gh pr checks failed", model: null, outcome: Tick.Crashed, at: at);
        }

        Assert.Equal("developer", StepAt(at + TimeSpan.FromMinutes(31)).Role);
    }

    [Fact]
    public void One_issues_streak_does_not_lengthen_another_issues_pause()
    {
        var newest9 = Throttles(4, T0, issue: 9);
        var t1 = newest9 + TimeSpan.FromMinutes(1);
        Gate(t1 - TimeSpan.FromSeconds(5));
        Failed(Throttle, at: t1);

        var steps = Tick.Plan("o/shop", [new OpenIssue(9, ["status:in-dev"]), new OpenIssue(12, ["status:in-dev"])], Rules, Models,
            new EventReader(EventsPath), TickState.Idle with { Now = t1 + TimeSpan.FromMinutes(31) });
        Assert.Equal("developer", Assert.Single(steps, s => s.Issue == 12).Role);
        Assert.Null(Assert.Single(steps, s => s.Issue == 9).Role);
    }

    [Fact]
    public void The_backoff_doubles_the_configured_base_delay()
    {
        var newest = Throttles(3, T0);

        Assert.Null(StepAt(newest + TimeSpan.FromMinutes(39), TimeSpan.FromMinutes(10)).Role);
        Assert.Equal("developer", StepAt(newest + TimeSpan.FromMinutes(41), TimeSpan.FromMinutes(10)).Role);
    }

    [Theory]
    [InlineData("rate_limits:\n  retry_after_minutes: 10\n", 10)]
    [InlineData("rate_limits:\n  retry_after_minutes: 0\n", 30)]
    [InlineData("rate_limits:\n  tick_parallel: 2\n", 30)]
    public void The_tick_and_the_panel_resolve_the_same_base_delay(string yaml, int minutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(minutes), BudgetsConfig.Parse(yaml).RateLimits.RetryAfter);
        Assert.Equal(TimeSpan.FromMinutes(minutes), Factory.Core.Ui.DashboardLimits.Parse(yaml).RetryAfter);
    }

    [Fact]
    public void A_crash_waits_out_the_pause_then_runs_again()
    {
        Failed("gh pr checks failed: unknown flag: --json", model: null, outcome: Tick.Crashed);

        Assert.Contains("crashed", Step(TimeSpan.FromMinutes(1)).Reason, StringComparison.Ordinal);
        Assert.Equal("developer", Step(TimeSpan.FromMinutes(30)).Role);
    }

    [Fact]
    public void Any_other_failed_run_still_waits_for_a_human()
    {
        Failed("the answer didn't match development.schema.json");

        var step = Step(TimeSpan.FromDays(3));
        Assert.Null(step.Role);
        Assert.Contains("by hand", step.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void The_pause_comes_from_the_budgets()
    {
        Failed("status 429");

        var state = TickState.Idle with { Now = T0 + TimeSpan.FromMinutes(10), RetryAfter = TimeSpan.FromMinutes(5) };
        Assert.Equal("developer", Assert.Single(Tick.Plan("o/shop", [new OpenIssue(12, ["status:in-dev"])], Rules, Models, new EventReader(EventsPath), state)).Role);
        Assert.Equal(30, BudgetsConfig.Load(Path.Combine(Paths.Config, "budgets.yml")).RateLimits.RetryAfterMinutes);
    }

    private sealed class Phone : INotifier
    {
        public List<Notification> Sent { get; } = [];

        public Task SendAsync(Notification notification, CancellationToken cancellationToken)
        {
            Sent.Add(notification);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_crash_is_an_event_and_one_push_until_it_stops_crashing()
    {
        var phone = new Phone();
        var crashes = new CrashLog(new EventLog(EventsPath), phone, "o/shop");

        await crashes.RecordAsync(9, "reviewer", "gh pr checks failed: unknown flag: --json\nUsage: …", CancellationToken.None);
        await crashes.RecordAsync(9, "reviewer", "gh pr checks failed: unknown flag: --json", CancellationToken.None);

        var events = new EventReader(EventsPath).All();
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(Tick.Crashed, e["outcome"]?.ToString()));
        Assert.Null(events[0]["model"]);   // no model ran: not a stage run against the daily limit
        Assert.DoesNotContain("\n", events[0]["error"]?.ToString(), StringComparison.Ordinal);
        var push = Assert.Single(phone.Sent);
        Assert.Equal("#9 reviewer crashed (o/shop)", push.Title);
        Assert.Equal(Urgency.High, push.Urgency);
        Assert.Equal("https://github.com/o/shop/issues/9", push.Link?.ToString());
        Assert.Empty(new SchemaValidator(Paths.Schemas).Validate("event.schema.json", events[0]));
    }

    [Fact]
    public async Task A_crash_after_other_work_pushes_again()
    {
        var phone = new Phone();
        var crashes = new CrashLog(new EventLog(EventsPath), phone, "o/shop");

        await crashes.RecordAsync(9, "reviewer", "boom", CancellationToken.None);
        Failed("status 429");   // issue 12, unrelated
        new EventLog(EventsPath).Append(new StageEvent { Ts = T0, Repo = "o/shop", Issue = 9, Stage = "reviewer", Actor = "reviewer", Model = "m/x", Outcome = "changes" });
        await crashes.RecordAsync(9, "reviewer", "boom", CancellationToken.None);

        Assert.Equal(2, phone.Sent.Count);
    }

    [Fact]
    public async Task A_crash_masks_secrets_and_stays_short()
    {
        var crashes = new CrashLog(new EventLog(EventsPath), null, "o/shop");
        var token = string.Concat("gh", "p_", new string('a', 36));

        await crashes.RecordAsync(9, "reviewer", $"failed with {token} " + new string('x', 2000), CancellationToken.None);

        var error = new EventReader(EventsPath).All()[0]["error"]!.ToString();
        Assert.DoesNotContain(token, error, StringComparison.Ordinal);
        Assert.True(error.Length <= 601);
    }
}
