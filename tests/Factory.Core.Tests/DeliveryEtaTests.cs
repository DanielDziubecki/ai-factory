using System.Text.Json.Nodes;
using Factory.Core.Notify;
using Factory.Core.Ui;

namespace Factory.Core.Tests;

public sealed class DeliveryEtaTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    private const string Shop = "o/shop";
    private const string Blog = "o/blog";

    private static readonly DashboardLimits Roomy = new(0, 3, 0, 0) { WipRefining = 3, WipInDev = 3 };

    private static JsonObject Move(double hoursAgo, int issue, string from, string to, string repo = Shop, string stage = "system", string outcome = "done") => new()
    {
        ["ts"] = (Now - TimeSpan.FromHours(hoursAgo)).ToString("O"),
        ["repo"] = repo,
        ["issue"] = issue,
        ["stage"] = stage,
        ["actor"] = stage,
        ["outcome"] = outcome,
        ["from_status"] = from,
        ["to_status"] = to,
    };

    /// <summary>A ticket merged <paramref name="endHoursAgo"/> ago: spec (refining → critique → ready) took specHours, dev (in-dev → in-review → merged) devHours.</summary>
    private static IEnumerable<JsonObject> Merged(int issue, double specHours, double devHours, double endHoursAgo = 24, string repo = Shop)
    {
        var start = endHoursAgo + devHours + 1 + specHours;
        yield return Move(start, issue, "planned", "refining", repo);
        yield return Move(start - specHours / 2, issue, "refining", "critique", repo);
        yield return Move(start - specHours, issue, "critique", "ready", repo);
        yield return Move(endHoursAgo + devHours, issue, "ready", "in-dev", repo);
        yield return Move(endHoursAgo + devHours / 2, issue, "in-dev", "in-review", repo);
        yield return Move(endHoursAgo, issue, "in-review", "merged", repo);
    }

    /// <summary>Every spec 4 h and every build 7 h, so a ticket is 11 h whatever is drawn.</summary>
    private static List<JsonObject> History(string repo = Shop) =>
        [.. Merged(101, 4, 7, repo: repo), .. Merged(102, 4, 7, repo: repo), .. Merged(103, 4, 7, repo: repo)];

    /// <summary>Spec 2, 4, 6 h and dev 5, 7, 9 h: a ticket is 7 to 15 h.</summary>
    private static List<JsonObject> Uneven() => [.. Merged(101, 2, 5), .. Merged(102, 4, 7), .. Merged(103, 6, 9)];

    private static StatusIssue Issue(int n, string status, params string[] labels) => new(n, $"#{n}", [$"status:{status}", .. labels]);

    private static DeliveryEtaView Eta(IReadOnlyList<JsonObject> events, IReadOnlyList<StatusIssue> issues, DashboardLimits? limits = null,
        Dictionary<int, IReadOnlyList<int>>? deps = null, HashSet<int>? unclaimed = null) =>
        DeliveryEta.Product(events, new EtaScope(Shop, issues) { Dependencies = deps ?? [], Unclaimed = unclaimed ?? [] }, limits ?? Roomy, Now);

    [Fact]
    public void One_planned_ticket_takes_the_spec_lane_and_the_dev_lane_at_p50_and_at_p75()
    {
        var eta = Eta(History(), [Issue(1, "planned")]);

        Assert.True(eta.Sufficient);
        Assert.False(eta.CrossProductFallback);
        Assert.Equal(1, eta.TicketsCounted);
        Assert.Equal(3, eta.SampleSize);
        Assert.Equal(11.0, eta.P50Hours);
        Assert.Equal(11.0, eta.P75Hours);
    }

    [Fact]
    public void Uneven_samples_give_a_range_and_the_slowest_of_many_tickets_decides_the_end()
    {
        var limits = new DashboardLimits(0, 8, 0, 0) { WipRefining = 8, WipInDev = 8 };

        var one = Eta(Uneven(), [Issue(1, "planned")], limits);
        var eight = Eta(Uneven(), [.. Enumerable.Range(1, 8).Select(n => Issue(n, "planned"))], limits);

        Assert.InRange(one.P50Hours!.Value, 9, 13);
        Assert.True(one.P75Hours > one.P50Hours);
        Assert.True(eight.P50Hours > one.P50Hours, $"{eight.P50Hours} after {one.P50Hours}");   // all medians side by side would say the same
    }

    [Fact]
    public void The_same_inputs_in_any_event_order_give_the_same_estimate()
    {
        var events = Uneven();
        var issues = new[] { Issue(1, "planned"), Issue(2, "in-dev"), Issue(3, "needs-human") };

        var first = Eta(events, issues);
        var again = Eta(events, issues);
        var reordered = Eta([.. Enumerable.Reverse(events)], issues);

        Assert.Equal(first, again);
        Assert.Equal(first, reordered);
        Assert.True(first.P50Hours <= first.P75Hours);
    }

    [Fact]
    public void The_time_a_ticket_waited_for_Daniel_is_part_of_how_long_tickets_take()
    {
        // every build stood 10 h in needs-human: 7 h of work took 17 h
        var history = Enumerable.Range(101, 3).SelectMany(n => (JsonObject[])
        [
            Move(46, n, "planned", "refining"), Move(42, n, "critique", "ready"), Move(41, n, "ready", "in-dev"),
            Move(38, n, "in-dev", "needs-human", stage: "developer", outcome: "escalate"),
            Move(28, n, "needs-human", "in-dev", stage: "command", outcome: "answer"),
            Move(24, n, "in-review", "merged"),
        ]).ToList();

        Assert.Equal(21.0, Eta(history, [Issue(1, "planned")]).P50Hours);
    }

    [Fact]
    public void Two_independent_tickets_run_side_by_side()
    {
        var limits = new DashboardLimits(0, 2, 0, 0) { WipRefining = 2, WipInDev = 2 };

        var eta = Eta(History(), [Issue(1, "planned"), Issue(2, "planned")], limits);

        Assert.Equal(11.0, eta.P50Hours);
    }

    [Fact]
    public void A_ticket_that_depends_on_another_starts_its_spec_once_that_is_built_and_its_build_once_that_is_merged()
    {
        // #1: spec 0–4, dev 4–11; #2: spec from 4 (ADR-091) to 8, dev from 11 (ADR-155) to 18
        var limits = new DashboardLimits(0, 2, 0, 0) { WipRefining = 2, WipInDev = 2 };

        var eta = Eta(History(), [Issue(1, "planned"), Issue(2, "planned")], limits, deps: new() { [2] = [1] });

        Assert.Equal(18.0, eta.P50Hours);
    }

    [Fact]
    public void A_wait_from_the_issue_text_orders_the_tickets_like_a_plan_dependency()
    {
        // what UiCommand passes: the plan's depends_on and the text's WaitsFor (ADR-079) in one map
        var limits = new DashboardLimits(0, 2, 0, 0) { WipRefining = 2, WipInDev = 2 };
        var waitsFor = new StatusIssue(2, "#2", ["status:planned"]) { WaitsFor = [1] };

        var eta = Eta(History(), [Issue(1, "planned"), waitsFor], limits, deps: new() { [2] = waitsFor.WaitsFor });

        Assert.Equal(18.0, eta.P50Hours);
    }

    [Fact]
    public void With_one_tick_slot_three_tickets_run_one_after_another()
    {
        var eta = Eta(History(), [Issue(1, "planned"), Issue(2, "planned"), Issue(3, "planned")], new DashboardLimits(0, 1, 0, 0) { WipRefining = 3, WipInDev = 3 });

        Assert.Equal(33.0, eta.P50Hours);
    }

    [Fact]
    public void With_three_slots_and_room_in_both_lanes_three_tickets_take_as_long_as_one()
    {
        var eta = Eta(History(), [Issue(1, "planned"), Issue(2, "planned"), Issue(3, "planned")]);

        Assert.Equal(11.0, eta.P50Hours);
    }

    [Fact]
    public void A_spec_lane_of_one_writes_one_spec_at_a_time()
    {
        // specs 0–4, 4–8, 8–12; the last one's build 12–19
        var eta = Eta(History(), [Issue(1, "planned"), Issue(2, "planned"), Issue(3, "planned")], Roomy with { WipRefining = 1 });

        Assert.Equal(19.0, eta.P50Hours);
    }

    [Fact]
    public void A_ticket_that_waits_for_you_and_what_depends_on_it_still_have_their_work_counted()
    {
        List<JsonObject> events = [.. History(), Move(4, 1, "in-dev", "needs-human", stage: "developer", outcome: "escalate")];

        var eta = Eta(events, [Issue(1, "needs-human"), Issue(2, "ready"), Issue(3, "ready-to-merge", "attention:needs-human")], deps: new() { [2] = [1] });

        Assert.Equal((3, 2, 0), (eta.TicketsCounted, eta.WaitingForYou, eta.Blocked));
        Assert.Equal(14.0, eta.P50Hours);   // #1's build, then #2's
    }

    [Fact]
    public void Tickets_held_by_an_issue_no_lane_works_on_are_named_not_counted()
    {
        // #88 is a decision with no status; #5 no lane will take; #30 is a plan waiting for its approval
        var issues = new[]
        {
            new StatusIssue(88, "Decide: which mailbox", []), Issue(30, "needs-human"),
            Issue(3, "planned"), Issue(4, "planned"), Issue(5, "planned"), Issue(6, "ready"), Issue(7, "in-dev"), Issue(9, "ready"),
            Issue(8, "idea"), Issue(10, "plan-review"), Issue(11, "merged"), Issue(12, "rejected"),
        };
        List<JsonObject> events = [.. History(), Move(4, 30, "plan-review", "needs-human", stage: "plan_critic", outcome: "approve")];

        var eta = Eta(events, issues, deps: new() { [3] = [88], [4] = [3], [6] = [5], [9] = [11] }, unclaimed: [5]);

        Assert.Equal((3, "#5, #88"), (eta.Blocked, eta.BlockedBy));
        Assert.Equal((2, 1, 1), (eta.TicketsCounted, eta.Unclaimed, eta.WaitingForYou));
    }

    [Fact]
    public void The_whole_factory_names_the_product_of_what_holds_a_ticket()
    {
        var scope = new EtaScope(Shop, [new StatusIssue(88, "Decide", []), Issue(3, "planned")]) { Dependencies = new Dictionary<int, IReadOnlyList<int>> { [3] = [88] } };

        Assert.Equal("shop#88", DeliveryEta.Whole(History(), [scope, new EtaScope(Blog, [])], Roomy, Now).BlockedBy);
    }

    [Fact]
    public void Time_already_spent_comes_off_and_a_ticket_past_every_sample_is_not_done_now()
    {
        var two = Eta([.. History(), Move(2, 1, "ready", "in-dev")], [Issue(1, "in-dev")]);
        var nine = Eta([.. History(), Move(9, 1, "ready", "in-dev")], [Issue(1, "in-dev")]);

        Assert.Equal(5.0, two.P50Hours);
        Assert.Equal(7.0, nine.P50Hours);
    }

    [Fact]
    public void Only_the_samples_longer_than_the_time_already_spent_say_what_is_left()
    {
        // builds of 5, 7 and 9 h, 8 h in: only the 9 h one fits
        Assert.Equal(1.0, Eta([.. Uneven(), Move(8, 1, "ready", "in-dev")], [Issue(1, "in-dev")]).P75Hours);
    }

    [Fact]
    public void A_planned_ticket_gets_no_elapsed_time_subtracted()
    {
        var eta = Eta([.. History(), Move(50, 1, "idea", "planned")], [Issue(1, "planned")]);

        Assert.Equal(11.0, eta.P50Hours);
    }

    [Fact]
    public void A_product_with_too_short_a_history_borrows_every_products()
    {
        List<JsonObject> events = [.. Merged(101, 2, 5), .. Merged(102, 4, 7), .. Merged(201, 6, 9, repo: Blog), .. Merged(202, 8, 11, repo: Blog)];

        var eta = Eta(events, [Issue(1, "planned")]);

        Assert.True(eta.Sufficient);
        Assert.True(eta.CrossProductFallback);
        Assert.Equal(4, eta.SampleSize);
        Assert.NotNull(eta.P50Hours);
    }

    [Fact]
    public void One_merge_is_too_little_to_estimate()
    {
        var eta = Eta([.. Merged(101, 2, 5)], [Issue(1, "planned")]);

        Assert.False(eta.Sufficient);
        Assert.Null(eta.P50Hours);
        Assert.Null(eta.P75Hours);
        Assert.Equal(1, eta.SampleSize);
    }

    [Fact]
    public void Merges_older_than_thirty_days_and_no_merges_at_all_are_no_history()
    {
        List<JsonObject> old = [.. Merged(101, 2, 5, endHoursAgo: 31 * 24), .. Merged(102, 4, 7, endHoursAgo: 32 * 24), .. Merged(103, 6, 9, endHoursAgo: 33 * 24)];

        var stale = Eta(old, [Issue(1, "planned")]);
        var none = Eta([], [Issue(1, "planned")]);

        Assert.Equal((false, 0, (double?)null), (stale.Sufficient, stale.SampleSize, stale.P50Hours));
        Assert.Equal((false, 0, (double?)null), (none.Sufficient, none.SampleSize, none.P50Hours));
    }

    [Fact]
    public void No_ticket_in_the_automated_queue_is_zero_hours()
    {
        var eta = Eta(History(), [Issue(1, "idea")]);

        Assert.Equal((0, 0.0, 0.0), (eta.TicketsCounted, eta.P50Hours!.Value, eta.P75Hours!.Value));
    }

    [Fact]
    public void An_active_limit_reset_is_a_note_and_changes_no_hours()
    {
        var reset = Move(1, 0, "x", "y");
        reset.Remove("to_status");
        reset.Remove("from_status");
        reset["limit_resets"] = new JsonObject { ["qwen"] = Now.AddHours(3).ToString("o") };

        var with = Eta([.. History(), reset], [Issue(1, "planned")]);
        var without = Eta(History(), [Issue(1, "planned")]);

        Assert.Equal("qwen's usage limit resets in 3h 00m: throughput may be slower until then", with.LimitResetNote);
        Assert.Equal((without.P50Hours, without.P75Hours), (with.P50Hours, with.P75Hours));
        Assert.Null(without.LimitResetNote);
    }

    [Fact]
    public void A_reset_the_provider_answered_after_or_one_already_past_is_no_note()
    {
        JsonObject Reset(double inHours)
        {
            var e = new JsonObject { ["ts"] = Now.AddHours(-2).ToString("o"), ["repo"] = Shop };
            e["limit_resets"] = new JsonObject { ["qwen"] = Now.AddHours(inHours).ToString("o") };
            return e;
        }

        var answered = new JsonObject { ["ts"] = Now.AddHours(-1).ToString("o"), ["repo"] = Shop, ["model"] = "qwen/m", ["family"] = "qwen", ["outcome"] = "done" };

        Assert.Null(Eta([.. History(), Reset(3), answered], [Issue(1, "planned")]).LimitResetNote);
        Assert.Null(Eta([.. History(), Reset(-1)], [Issue(1, "planned")]).LimitResetNote);
    }

    [Fact]
    public void A_limit_blocked_for_longer_than_any_usage_window_is_no_note()
    {
        var reset = new JsonObject { ["ts"] = Now.AddHours(-1).ToString("o"), ["repo"] = Shop, ["limit_resets"] = new JsonObject { ["qwen"] = Now.AddDays(22).ToString("o") } };

        Assert.Null(Eta([.. History(), reset], [Issue(1, "planned")]).LimitResetNote);
    }

    [Fact]
    public void A_dependency_cycle_ends_and_is_named()
    {
        var eta = Eta(History(), [Issue(8, "planned"), Issue(9, "planned")], deps: new() { [8] = [9], [9] = [8] });

        Assert.Equal((0, 2, "#8, #9"), (eta.TicketsCounted, eta.Blocked, eta.BlockedBy));
    }

    [Fact]
    public void A_ui_ticket_whose_design_is_approved_gets_no_design_time()
    {
        var runs = Enumerable.Range(0, 3).Select(i => new JsonObject
        {
            ["ts"] = Now.AddHours(-30 - i).ToString("o"),
            ["repo"] = Shop,
            ["issue"] = 200 + i,
            ["stage"] = "ux_designer",
            ["model"] = "m",
            ["outcome"] = "done",
            ["duration_ms"] = 2L * 3_600_000,
        });
        List<JsonObject> events = [.. History(), .. runs];

        var undesigned = Eta(events, [Issue(1, "ready", "area:ui")]);
        var approved = Eta([.. events, Move(10, 1, "ready", "design"), Move(8, 1, "design", "needs-human", stage: "ux_designer"), Move(5, 1, "needs-human", "ready", stage: "command", outcome: "approve")],
            [Issue(1, "ready", "area:ui")]);

        Assert.Equal(9.0, undesigned.P50Hours);   // design 2 h (its runs' p50), then dev 7 h
        Assert.Equal(7.0, approved.P50Hours);
    }
}
