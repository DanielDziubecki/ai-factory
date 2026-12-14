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

    private void Failed(string error, string? model = "m/x", string outcome = Tick.FailedRun) => new EventLog(EventsPath).Append(new StageEvent
    {
        Ts = T0,
        Repo = "o/shop",
        Issue = 12,
        Stage = "developer",
        Actor = model is null ? TransitionRules.SystemActor : "developer",
        Model = model,
        Attempt = model is null ? null : 1,
        Outcome = outcome,
        Error = error,
    });

    private TickStep Step(TimeSpan after) =>
        Assert.Single(Tick.Plan("o/shop", [new OpenIssue(12, ["status:in-dev"])], Rules, Models, new EventReader(EventsPath),
            TickState.Idle with { Now = T0 + after }));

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
