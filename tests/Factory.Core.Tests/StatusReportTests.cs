using System.Text.Json.Nodes;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Xunit;

namespace Factory.Core.Tests;

// `factory status`: where the pipeline stands, from open issues and the event log. No GitHub.
public sealed class StatusReportTests
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly IReadOnlyList<string> Order = [.. TransitionRules.Load(Paths).All.SelectMany(t => new[] { t.From, t.To }).Distinct(StringComparer.Ordinal)];

    private static JsonObject Event(int? issue, string stage, string outcome, TimeSpan ago, string? model = null, string? error = null,
        string? from = null, string? to = null, string repo = "o/shop")
    {
        var e = new JsonObject { ["ts"] = (Now - ago).ToString("o"), ["repo"] = repo, ["stage"] = stage, ["outcome"] = outcome, ["actor"] = stage };
        if (issue is { } n) { e["issue"] = n; }
        if (model is not null) { e["model"] = model; }
        if (error is not null) { e["error"] = error; }
        if (from is not null) { e["from_status"] = from; e["to_status"] = to; }
        return e;
    }

    private static string Report(IReadOnlyList<StatusIssue> issues, IReadOnlyList<JsonObject> events, bool running = false, int limit = 40) =>
        StatusReport.Build("o/shop", issues, events, Order, Now, limit, running).Replace("\r\n", "\n", StringComparison.Ordinal);

    [Fact]
    public void Issues_are_grouped_by_status_in_pipeline_order_with_their_last_event()
    {
        var report = Report(
            [new(9, "Review me", ["status:in-review"]), new(8, "Spec me", ["status:refining", "type:feature"]), new(3, "No status", ["type:chore"])],
            [Event(8, "refiner", "done", TimeSpan.FromMinutes(12), model: "m"), Event(9, "developer", "pr_opened", TimeSpan.FromHours(3.5))]);

        Assert.True(report.IndexOf("  refining (1)", StringComparison.Ordinal) < report.IndexOf("  in-review (1)", StringComparison.Ordinal));
        Assert.Contains("#8 Spec me  (refiner done, 12m ago)", report, StringComparison.Ordinal);
        Assert.Contains("#9 Review me  (developer pr_opened, 3h 30m ago)", report, StringComparison.Ordinal);
        Assert.DoesNotContain("#3 ", report, StringComparison.Ordinal);   // no status: not the pipeline's
    }

    [Fact]
    public void Needs_human_and_an_approved_review_wait_for_daniel()
    {
        var report = Report(
            [new(7, "Stuck", ["status:needs-human"]), new(9, "Approved", ["status:in-review"]), new(10, "Reviewing", ["status:in-review"])],
            [Event(7, "developer", "needs_human", TimeSpan.FromMinutes(5), model: "m", error: "pi's provider stopped: 429"),
             Event(9, "reviewer", Tick.Approved, TimeSpan.FromMinutes(1))]);

        var waits = report[report.IndexOf("waits for you:", StringComparison.Ordinal)..report.IndexOf("last 10 events", StringComparison.Ordinal)];
        Assert.Contains("#7 Stuck: pi's provider stopped: 429", waits, StringComparison.Ordinal);
        Assert.Contains("#9 Approved: the review approved its PR: merge it", waits, StringComparison.Ordinal);
        Assert.DoesNotContain("#10", waits, StringComparison.Ordinal);
    }

    [Fact]
    public void Todays_runs_count_against_the_limit_and_moves_dont()
    {
        var report = Report([], [
            Event(8, "refiner", "done", TimeSpan.FromHours(1), model: "m"),
            Event(8, "spec_critic", "budget_exceeded", TimeSpan.FromMinutes(30), model: "m"),   // refused, not a run
            Event(8, "schedule", "picked", TimeSpan.FromMinutes(20), from: "planned", to: "refining"),
            Event(8, "refiner", "done", TimeSpan.FromHours(13), model: "m"),                    // yesterday
        ]);

        Assert.Contains("stage runs today: 1 of 40", report, StringComparison.Ordinal);
        Assert.Contains("#8 schedule picked planned → refining", report, StringComparison.Ordinal);
    }

    [Fact]
    public void A_running_tick_and_the_last_event_are_shown()
    {
        var report = Report([], [Event(1, "refiner", "done", TimeSpan.FromSeconds(40), model: "m")], running: true);

        Assert.Contains("tick: running now; last event 40s ago", report, StringComparison.Ordinal);
        Assert.Contains("issues by status:\n  none open", report, StringComparison.Ordinal);
        Assert.Contains("waits for you:\n  nothing", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Another_repos_events_are_left_out()
    {
        var report = Report([new(7, "Mine", ["status:in-dev"])], [Event(7, "developer", "done", TimeSpan.FromMinutes(2), model: "m", repo: "o/other")]);

        Assert.Contains("tick: idle; last event never", report, StringComparison.Ordinal);
        Assert.Contains("stage runs today: 0 of 40", report, StringComparison.Ordinal);
        Assert.DoesNotContain("developer done", report, StringComparison.Ordinal);
    }

    [Fact]
    public void A_title_or_error_stays_on_one_short_line_and_secrets_are_masked()
    {
        var token = "gh" + "p_" + new string('a', 36);
        var report = Report(
            [new(7, "Line one\nline two\u001b[31m" + new string('x', 100), ["status:needs-human"])],
            [Event(7, "developer", "needs_human", TimeSpan.FromMinutes(1), model: "m", error: $"push failed with {token}")]);

        var line = report.Split('\n').Single(l => l.StartsWith("  #7 ", StringComparison.Ordinal));
        Assert.DoesNotContain("\u001b", line, StringComparison.Ordinal);
        Assert.Contains("Line one line two", line, StringComparison.Ordinal);
        Assert.Contains("…", line, StringComparison.Ordinal);
        Assert.DoesNotContain(token, report, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(45, "45s")]
    [InlineData(12 * 60, "12m")]
    [InlineData(3 * 3600 + 5 * 60, "3h 05m")]
    [InlineData(2 * 86400 + 4 * 3600, "2d 04h")]
    [InlineData(-5, "0s")]
    public void Spans_read_at_a_glance(int seconds, string expected) => Assert.Equal(expected, StatusReport.Span(TimeSpan.FromSeconds(seconds)));
}
