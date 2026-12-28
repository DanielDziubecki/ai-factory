using System.Text.Json.Nodes;
using Factory.Core.Stages;
using Factory.Core.Ui;

namespace Factory.Core.Tests;

public sealed class MetricsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private static JsonObject E(double hoursAgo, int issue, string stage, string outcome, double? cost = null, bool run = false,
        string? to = null, long? ms = null, string repo = "o/shop", string? from = null, string? error = null)
    {
        var e = new JsonObject
        {
            ["ts"] = (Now - TimeSpan.FromHours(hoursAgo)).ToString("O"),
            ["repo"] = repo,
            ["issue"] = issue,
            ["stage"] = stage,
            ["actor"] = stage,
            ["outcome"] = outcome,
        };
        if (run)
        {
            e["model"] = "m";
        }

        if (cost is not null)
        {
            e["cost_usd"] = cost;
        }

        if (to is not null)
        {
            e["to_status"] = to;
        }

        if (from is not null)
        {
            e["from_status"] = from;
        }

        if (ms is not null)
        {
            e["duration_ms"] = ms;
        }

        if (error is not null)
        {
            e["error"] = error;
        }

        return e;
    }

    private const string UsageLimit = "pi's provider stopped with error: Codex error: The usage limit has been reached";

    // issue 1: spec approved first time, review asked for changes once, merged; issue 2: escalated to Daniel, answered, still open
    private static readonly JsonObject[] Story =
    [
        E(50, 1, "refiner", "done", cost: 1, run: true, ms: 3_600_000),
        E(49, 1, "spec_critic", "done", cost: 0.5, run: true),
        E(49, 1, "spec_critic", "approve", to: "ready"),
        E(40, 1, "developer", "done", cost: 4, run: true, ms: 7_200_000),
        E(39, 1, "reviewer", "done", cost: 1, run: true),
        E(39, 1, "reviewer", "changes", to: "in-dev"),
        E(30, 1, "developer", "done", cost: 2, run: true, ms: 3_600_000),
        E(29, 1, "reviewer", "done", cost: 1, run: true),
        E(29, 1, "reviewer", "approve", to: "ready-to-merge"),
        E(20, 1, "merge", "pr_merged", to: "merged"),
        E(45, 2, "refiner", "done", cost: 1, run: true),
        E(44, 2, "spec_critic", "done", cost: 0.5, run: true),
        E(44, 2, "spec_critic", "escalate", to: "needs-human"),
        E(34, 2, "command", "answer", to: "refining"),
        E(33, 2, "refiner", "done", cost: 1, run: true),
        E(32, 2, "refiner", Tick.Crashed),
        E(31, 2, "refiner", "done", cost: 1, run: true),
        E(31, 2, "issue_chat", "replied", cost: 3, run: true),   // a chat turn is no stage run
    ];

    private static Dictionary<string, Metric> Numbers(IReadOnlyList<JsonObject> events, IReadOnlyList<FollowUp>? followUps = null) =>
        Metrics.Window(events, followUps ?? [], Now - TimeSpan.FromDays(7), Now).Numbers.ToDictionary(m => m.Key);

    [Fact]
    public void Roles_split_the_windows_time_and_tokens_chats_included()
    {
        // ADR-095: where the time and tokens went; the Story's runs have no tokens, so two get some
        var events = Story.Select(e => (JsonObject)e.DeepClone()).ToList();
        events[3]["tokens_in"] = 900;     // developer
        events[3]["tokens_out"] = 100;
        events[^1]["tokens_in"] = 3000;   // issue_chat

        var roles = Metrics.Window(events, [], Now - TimeSpan.FromDays(7), Now).Roles.ToDictionary(r => r.Role);

        Assert.Equal(["developer", "issue_chat", "refiner", "reviewer", "spec_critic"], roles.Keys.Order(StringComparer.Ordinal).ToList());
        Assert.Equal((2, 3.0), (roles["developer"].Runs, roles["developer"].Hours));
        Assert.Equal(0.75, roles["developer"].TimeShare);      // 3 of the window's 4 hours
        Assert.Equal(0.25, roles["refiner"].TimeShare);
        Assert.Equal(1000, roles["developer"].Tokens);
        Assert.Equal(0.25, roles["developer"].TokenShare);     // 1000 of 4000
        Assert.Equal(0.75, roles["issue_chat"].TokenShare);    // a chat spends tokens too
        Assert.Equal("developer", Metrics.Window(events, [], Now - TimeSpan.FromDays(7), Now).Roles[0].Role);   // the longest first
        Assert.DoesNotContain("command", roles.Keys);          // no model, no run
    }

    [Fact]
    public void Loops_count_each_critics_rounds_first_approvals_and_escalations()
    {
        var events = Story.ToList();
        events.Add(E(10, 3, "plan_critic", "changes"));
        events.Add(E(9, 3, "plan_critic", "changes"));
        events.Add(E(8, 3, "plan_critic", "escalate", to: "needs-human"));

        var loops = Metrics.Window(events, [], Now - TimeSpan.FromDays(7), Now).Loops.ToDictionary(l => l.Critic);

        Assert.Equal(new LoopStat("refiner", "spec_critic", 2, 1, 1, 0.5, 0.5), loops["spec_critic"]);     // #1 approved, #2 escalated
        Assert.Equal(new LoopStat("developer", "reviewer", 1, 2, 2, 0, 0), loops["reviewer"]);             // changes, then approve
        Assert.Equal(new LoopStat("idea_planner", "plan_critic", 1, 3, 3, 0, 1), loops["plan_critic"]);
        Assert.Empty(Metrics.Window(events, [], Now - TimeSpan.FromDays(14), Now - TimeSpan.FromDays(7)).Loops);   // no verdict in that window
    }

    [Fact]
    public void First_pass_counts_each_issues_first_verdict_only()
    {
        var n = Numbers(Story);
        Assert.Equal("50%", n["spec_critic_first_pass"].Value);   // 1 approved, 2 escalated
        Assert.Equal(2, n["spec_critic_first_pass"].Sample);
        Assert.Equal("0%", n["reviewer_first_pass"].Value);       // its first verdict asked for changes; the later approval doesn't count
        Assert.Equal(1, n["reviewer_first_pass"].Sample);
    }

    [Fact]
    public void Reruns_are_named_by_what_came_before_them()
    {
        var byIssue = Story.GroupBy(e => $"{e["repo"]}#{e["issue"]}").ToDictionary(g => g.Key, g => g.ToList());
        var causes = Metrics.Reruns(byIssue, _ => true).ToDictionary(c => c.Cause);

        Assert.Equal(new RerunCause("review asked for changes", 2, 3, 1), causes["review asked for changes"]);   // developer and reviewer again
        Assert.Equal(2, causes["your answer"].Runs);    // the refiner after it, and the crash
        Assert.Equal(1, causes["a failed run"].Runs);   // the refiner after the crash
        Assert.Equal(3, causes.Count);
        Assert.Equal("review asked for changes", Metrics.Reruns(byIssue, _ => true)[0].Cause);   // the costliest first
    }

    [Fact]
    public void A_run_after_your_rebuild_is_named_by_the_rebuild_not_as_an_answer()
    {
        // ADR-158: /rebuild is no answer to a question
        var events = new List<JsonObject>
        {
            E(30, 3, "developer", "done", cost: 2, run: true),
            E(20, 3, "merge_gate", "conflicts_with_main", from: "ready-to-merge", to: "in-dev"),
            E(15, 3, "command", "rebuild", from: "ready-to-merge", to: "in-dev"),
            E(10, 3, "developer", "done", cost: 2, run: true),
        };

        var causes = Metrics.Reruns(ByIssue(events), _ => true).ToDictionary(c => c.Cause);

        Assert.Equal(1, causes["your /rebuild"].Runs);
        Assert.DoesNotContain("your answer", causes.Keys);
    }

    [Theory]
    [InlineData("merge_gate", "conflicts_with_main", "a conflict with main")]
    [InlineData("merge_gate", "ci_failed", "failed checks")]
    [InlineData("developer", "checks_failed_retry", "failed checks")]
    [InlineData("developer", "checks_failed", "failed checks")]
    public void A_run_the_factory_sent_back_itself_is_not_named_by_an_earlier_answer(string stage, string outcome, string cause)
    {
        var events = new List<JsonObject>
        {
            E(40, 3, "command", "answer", from: "needs-human", to: "in-dev"),
            E(30, 3, "developer", "done", cost: 2, run: true),
            E(20, 3, stage, outcome),
            E(10, 3, "developer", "done", cost: 2, run: true),
        };

        Assert.Equal(cause, Assert.Single(Metrics.Reruns(ByIssue(events), _ => true)).Cause);
        Assert.Single(Metrics.Against(events, "reruns", Now - TimeSpan.FromDays(7), Now));
    }

    [Fact]
    public void An_answer_the_factory_took_itself_is_not_named_yours()
    {
        // ADR-112: an MVP's default is applied by the same command path, as the system
        var events = new List<JsonObject>
        {
            E(30, 3, "refiner", "done", cost: 2, run: true),
            E(20, 3, "command", "answer", from: "needs-human", to: "refining"),
            E(10, 3, "refiner", "done", cost: 2, run: true),
        };
        events[1]["actor"] = "system";

        Assert.Equal("an answer the factory took", Assert.Single(Metrics.Reruns(ByIssue(events), _ => true)).Cause);
        Assert.Single(Metrics.Against(events, "reruns", Now - TimeSpan.FromDays(7), Now));
    }

    private static Dictionary<string, List<JsonObject>> ByIssue(IEnumerable<JsonObject> events) =>
        events.GroupBy(e => $"{e["repo"]}#{e["issue"]}").ToDictionary(g => g.Key, g => g.ToList());

    [Fact]
    public void A_run_a_usage_limit_stopped_is_no_redone_run_and_names_no_rerun()
    {
        // ADR-133: the throttled run is a pause; the run after it is still the review's round
        var throttled = E(37, 1, "reviewer", Tick.FailedRun, cost: 0.5, run: true, ms: 600_000, error: UsageLimit);
        JsonObject[] events =
        [
            E(40, 1, "reviewer", "done", cost: 1, run: true),
            E(39, 1, "reviewer", "changes", to: "in-dev"),
            throttled,
            E(36, 1, "reviewer", "done", cost: 1, run: true),
        ];

        var causes = Metrics.Reruns(ByIssue(events), _ => true);
        var against = Metrics.Against(events, "reruns", Now - TimeSpan.FromDays(7), Now);

        Assert.Equal([new RerunCause("review asked for changes", 1, 1, 0)], causes);
        Assert.DoesNotContain(throttled, against);
        Assert.Single(against);
    }

    [Fact]
    public void A_rerun_after_a_usage_limit_with_no_cause_before_it_is_other()
    {
        JsonObject[] events =
        [
            E(40, 1, "reviewer", "done", cost: 1, run: true),
            E(38, 1, "reviewer", Tick.FailedRun, cost: 0.5, run: true, error: UsageLimit),
            E(36, 1, "reviewer", "done", cost: 1, run: true),
        ];

        Assert.Equal([new RerunCause("other", 1, 1, 0)], Metrics.Reruns(ByIssue(events), _ => true));
    }

    [Fact]
    public void The_first_run_after_a_usage_limit_on_a_new_stage_is_no_redone_run()
    {
        JsonObject[] events =
        [
            E(38, 1, "reviewer", Tick.FailedRun, cost: 0.5, run: true, error: UsageLimit),
            E(36, 1, "reviewer", "done", cost: 1, run: true),
        ];

        Assert.Empty(Metrics.Reruns(ByIssue(events), _ => true));
        Assert.Empty(Metrics.Against(events, "reruns", Now - TimeSpan.FromDays(7), Now));
    }

    [Fact]
    public void A_rerun_after_a_failed_run_without_a_usage_limit_is_still_a_failed_run()
    {
        JsonObject[] events =
        [
            E(40, 1, "developer", "done", cost: 1, run: true),
            E(38, 1, "developer", Tick.FailedRun, cost: 0.5, run: true, error: "no valid output after 3 attempts: missing title"),
            E(36, 1, "developer", "done", cost: 1, run: true),
        ];

        var causes = Metrics.Reruns(ByIssue(events), _ => true).ToDictionary(c => c.Cause);

        Assert.Equal(1, causes["other"].Runs);          // the failed run itself is redone
        Assert.Equal(1, causes["a failed run"].Runs);   // and names the run after it
    }

    [Fact]
    public void The_redone_runs_number_leaves_out_runs_a_usage_limit_stopped_but_failed_runs_keeps_them()
    {
        JsonObject[] events =
        [
            .. Story,
            E(15, 1, "reviewer", Tick.FailedRun, cost: 1, run: true, error: UsageLimit),
            E(14, 1, "reviewer", Tick.FailedRun, cost: 1, run: true, error: UsageLimit),
        ];

        var n = Numbers(events);

        Assert.StartsWith("45% of runs, 38% of cost", n["reruns"].Value, StringComparison.Ordinal);   // as Story alone
        Assert.Equal(Numbers(Story)["reruns"].Share, n["reruns"].Share);
        Assert.Equal(11, n["reruns"].Sample);
        Assert.Contains("usage or rate limit", n["reruns"].Definition, StringComparison.Ordinal);
        Assert.Equal("23%", n["failed_runs"].Value);   // the crash and both throttled runs, of 13
        Assert.Equal(13, n["failed_runs"].Sample);
    }

    private static JsonObject WithTokens(JsonObject e, long tokensIn, long tokensOut)
    {
        var copy = (JsonObject)e.DeepClone();
        copy["tokens_in"] = tokensIn;
        copy["tokens_out"] = tokensOut;
        return copy;
    }

    private static ClosedTicketCost Closed(IEnumerable<JsonObject> events) =>
        Metrics.ClosedTickets([.. events], Now - TimeSpan.FromDays(7), Now);

    [Fact]
    public void A_closed_ticket_sums_its_stage_runs_tokens_up_to_the_merge_chats_left_out()
    {
        // ADR-114: issue 1's runs up to its merge, in and out; a chat and a run after the merge don't count
        var events = Story.Select((e, i) => i switch
        {
            0 => WithTokens(e, 1000, 200),    // refiner
            3 => WithTokens(e, 3000, 800),    // developer
            _ => e,
        }).ToList();
        events.Add(WithTokens(E(25, 1, "issue_chat", "replied", run: true), 50_000, 1));
        events.Add(WithTokens(E(10, 1, "developer", "done", run: true, ms: 3_600_000), 70_000, 1));

        var c = Closed(events);

        Assert.Equal(1, c.Tickets);
        Assert.Equal(5000, c.MeanTokens);
        Assert.Equal(5000, c.MedianTokens);
        Assert.Equal(30, c.MeanHours);       // its first event 50 h ago, merged 20 h ago
        Assert.Equal(30, c.MedianHours);
        Assert.Equal(4, c.MeanBusyHours);    // 1 h + 2 h + 1 h of stage runs before the merge
        Assert.Equal(4, c.MedianBusyHours);
    }

    [Fact]
    public void Closed_tickets_give_a_mean_and_a_median_over_odd_and_even_counts()
    {
        // three tickets: 1, 2 and 6 thousand tokens, closed after 1, 2 and 9 hours
        List<JsonObject> events = [];
        foreach (var (issue, tokens, hours) in new[] { (11, 1000L, 1.0), (12, 2000L, 2.0), (13, 6000L, 9.0) })
        {
            events.Add(WithTokens(E(30 + hours, issue, "developer", "done", run: true), tokens, 0));
            events.Add(E(30, issue, "merge", "pr_merged", to: "merged"));
        }

        var odd = Closed(events);
        Assert.Equal((3, 3000d, 2000d), (odd.Tickets, odd.MeanTokens!.Value, odd.MedianTokens!.Value));
        Assert.Equal((4d, 2d), (odd.MeanHours!.Value, odd.MedianHours!.Value));

        // a fourth: the median is the lower middle value from the sample, as every median here (ADR-083)
        events.Add(WithTokens(E(33, 14, "developer", "done", run: true), 3000, 0));
        events.Add(E(30, 14, "merge", "pr_merged", to: "merged"));
        var even = Closed(events);
        Assert.Equal((4, 3000d, 2000d), (even.Tickets, even.MeanTokens!.Value, even.MedianTokens!.Value));
        Assert.Equal((3.75, 2d), (even.MeanHours!.Value, even.MedianHours!.Value));
    }

    [Fact]
    public void No_closed_ticket_gives_nothing_and_divides_by_nothing()
    {
        var open = Closed(Story.Where(e => e["to_status"]?.ToString() != "merged"));
        Assert.Equal(ClosedTicketCost.None, open);
        Assert.Equal("none closed (n=0)", Metrics.ClosedLine(open));
        Assert.Equal(ClosedTicketCost.None, Metrics.Window(Story, [], Now - TimeSpan.FromDays(30), Now - TimeSpan.FromDays(20)).Closed);
    }

    [Fact]
    public void Closed_tickets_keep_each_repos_issues_apart()
    {
        // the same issue number in two repos is two tickets; another issue's runs don't count
        List<JsonObject> events =
        [
            WithTokens(E(12, 7, "developer", "done", run: true), 1000, 0),
            E(10, 7, "merge", "pr_merged", to: "merged"),
            WithTokens(E(14, 7, "developer", "done", run: true, repo: "o/blog"), 3000, 0),
            E(10, 7, "merge", "pr_merged", to: "merged", repo: "o/blog"),
            WithTokens(E(11, 8, "developer", "done", run: true), 90_000, 0),   // still open
        ];

        var c = Closed(events);

        Assert.Equal((2, 2000d, 1000d), (c.Tickets, c.MeanTokens!.Value, c.MedianTokens!.Value));
        Assert.Equal((3d, 2d), (c.MeanHours!.Value, c.MedianHours!.Value));
        var scopes = Metrics.Build(events, [("shop", "o/shop"), ("blog", "o/blog")], [], Now, 7);
        Assert.Equal([2, 1, 1], scopes.Select(s => s.Now.Closed.Tickets));
        Assert.Equal(3000, scopes[2].Now.Closed.MeanTokens);
    }

    [Fact]
    public void The_report_shows_the_average_closed_ticket()
    {
        var text = Metrics.Render(Metrics.Build([.. Story.Select((e, i) => i == 3 ? WithTokens(e, 1_500_000, 0) : e)], [("shop", "o/shop")], [], Now, 7));
        Assert.Contains("  Per closed ticket: avg 1.5M tokens (median 1.5M) · avg 30.0 h (median 30.0 h), agents busy avg 4.0 h (median 4.0 h) · n=1; before: none closed (n=0)",
            text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_merged_ticket_reports_cost_time_and_work_left()
    {
        var n = Numbers(Story, [new FollowUp("o/shop", 9, 1)]);
        Assert.Equal("median $9.50, p90 $9.50", n["ticket_cost"].Value);   // every run up to the merge, chats excluded
        Assert.StartsWith("median 30.0 h, p90 30.0 h; agents worked median 4.0 h", n["ticket_time"].Value, StringComparison.Ordinal);
        Assert.Equal("100%", n["follow_ups"].Value);
        Assert.Equal("0%", Numbers(Story)["follow_ups"].Value);
    }

    [Fact]
    public void Daniels_part_counts_escalations_and_his_waits()
    {
        var n = Numbers(Story);
        Assert.Equal("50% (1 questions)", n["needs_you"].Value);
        Assert.Equal(2, n["needs_you"].Sample);
        Assert.Equal(2, n["waited_for_you"].Sample);   // 10 h in needs-human, 9 h waiting to merge
        Assert.Equal("median 9.0 h, p90 10.0 h, total 19.0 h", n["waited_for_you"].Value);
    }

    [Fact]
    public void Approval_and_question_shares_use_the_same_active_tickets_but_count_moves_separately()
    {
        JsonObject[] events =
        [
            E(168, 1, "plan_critic", "done", run: true),
            E(168, 1, "plan_critic", "approve", to: "needs-human", from: "plan-review"),
            E(160, 1, "plan_critic", "approve", to: "needs-human", from: "plan-review"),
            E(10, 1, "developer", "done", run: true, repo: "o/blog"),
            E(9, 1, "developer", "escalate", to: "needs-human", repo: "o/blog"),
            E(8, 1, "developer", "escalate", to: "needs-human", repo: "o/blog"),
            E(7, 2, "ux_designer", "done", run: true),
            E(6, 2, "ux_designer", "done", to: "needs-human", from: "design"),
            E(5, 2, "ux_designer", "escalate", to: "needs-human", from: "design"),
            E(4, 3, "developer", "done", run: true),
            E(0, 3, "plan_critic", "approve", to: "needs-human", from: "plan-review"),
            E(169, 3, "developer", "escalate", to: "needs-human"),
            E(3, 4, "developer", "escalate", to: "needs-human"),
            E(2, 4, "ux_designer", "done", to: "needs-human", from: "design"),
            E(0, 4, "developer", "done", run: true),
        ];

        var n = Numbers(events);

        Assert.Equal(("50% (3 questions)", 0.5, 4), (n["needs_you"].Value, n["needs_you"].Share, n["needs_you"].Sample));
        Assert.Equal(("50% (3 requests)", 0.5, 4), (n["required_approvals"].Value, n["required_approvals"].Share, n["required_approvals"].Sample));
    }

    [Fact]
    public void Only_the_exact_plan_and_design_sign_off_moves_are_approval_requests()
    {
        var planWrongActor = E(5, 3, "plan_critic", "approve", to: "needs-human", from: "plan-review");
        planWrongActor["actor"] = "system";
        var designNoActor = E(5, 4, "ux_designer", "done", to: "needs-human", from: "design");
        designNoActor.Remove("actor");
        JsonObject[] events =
        [
            E(5, 1, "plan_critic", "approve", to: "needs-human", from: "plan-review"),   // exact
            E(5, 2, "ux_designer", "done", to: "needs-human", from: "design"),          // exact
            planWrongActor,
            designNoActor,
            E(5, 5, "plan_critic", "escalate", to: "needs-human", from: "plan-review"),
            E(5, 6, "ux_designer", "escalate", to: "needs-human", from: "design"),
            E(5, 7, "plan_critic", "approve", to: "needs-human"),                       // no from_status
            E(5, 8, "system", "no_output", to: "needs-human", from: "design"),
            E(5, 9, "ux_designer", "done", to: "needs-human", from: "plan-review"),
            E(5, 10, "plan_critic", "approve", to: "idea", from: "plan-review"),       // not to needs-human
            E(5, 11, "command", "answer", from: "needs-human", to: "ready"),
            E(5, 12, "ux_designer", "done", from: "design"),                            // no destination
        ];
        var all = events.Concat(Enumerable.Range(1, 12).Select(i => E(6, i, "developer", "done", run: true))).ToList();

        var n = Numbers(all);
        var against = Metrics.Against(all, "needs_you", Now - TimeSpan.FromDays(7), Now);

        Assert.Equal("17% (2 requests)", n["required_approvals"].Value);
        Assert.Equal("58% (7 questions)", n["needs_you"].Value);
        Assert.Equal([3, 4, 5, 6, 7, 8, 9], against.Select(e => e["issue"]!.GetValue<int>()).Order());
    }

    [Fact]
    public void Judge_evidence_for_needs_you_leaves_out_approvals_but_keeps_inactive_tickets_questions()
    {
        JsonObject[] events =
        [
            E(10, 1, "plan_critic", "approve", to: "needs-human", from: "plan-review"),   // no run in the window
            E(9, 2, "developer", "escalate", to: "needs-human"),                         // no run in the window
            E(8, 7, "developer", "escalate", to: "needs-human", repo: "o/blog"),
            E(200, 3, "developer", "escalate", to: "needs-human"),                       // before the window
        ];

        var against = Metrics.Against(events, "needs_you", Now - TimeSpan.FromDays(7), Now);

        Assert.Equal([("o/shop", 2), ("o/blog", 7)], against.Select(e => (e["repo"]!.ToString(), e["issue"]!.GetValue<int>())));
        Assert.Empty(Metrics.Against(events, "required_approvals", Now - TimeSpan.FromDays(7), Now));
    }

    [Fact]
    public void A_sign_off_wait_that_began_before_the_window_still_counts_in_full()
    {
        JsonObject[] events =
        [
            E(200, 1, "ux_designer", "done", to: "needs-human", from: "design"),
            E(100, 1, "command", "approve", to: "ready", from: "needs-human"),
        ];

        var n = Numbers(events);

        Assert.Equal(1, n["waited_for_you"].Sample);
        Assert.Equal("median 4.2 d, p90 4.2 d, total 4.2 d", n["waited_for_you"].Value);
    }

    [Fact]
    public void An_empty_window_shows_no_approval_share_and_zero_requests()
    {
        var n = Metrics.Window(Story, [], Now - TimeSpan.FromDays(30), Now - TimeSpan.FromDays(20)).Numbers.ToDictionary(m => m.Key);

        Assert.Equal(("– (0 requests)", null, 0), (n["required_approvals"].Value, n["required_approvals"].Share, n["required_approvals"].Sample));
        Assert.Equal("– (0 questions)", n["needs_you"].Value);
    }

    [Fact]
    public void The_report_shows_required_approvals_apart_with_both_windows()
    {
        JsonObject[] events =
        [
            E(10, 1, "plan_critic", "done", run: true),
            E(9, 1, "plan_critic", "approve", to: "needs-human", from: "plan-review"),
            E(8, 2, "developer", "done", run: true),
            E(180, 3, "ux_designer", "done", run: true),
            E(179, 3, "ux_designer", "done", to: "needs-human", from: "design"),
            E(178, 3, "ux_designer", "done", to: "needs-human", from: "design"),
            E(10, 1, "developer", "done", run: true, repo: "o/blog"),
        ];

        var scopes = Metrics.Build(events, [("shop", "o/shop"), ("blog", "o/blog")], [], Now, 7);
        var text = Metrics.Render(scopes);

        Assert.Contains("  Required approvals: 50% (1 requests) (n=2); before: 100% (2 requests) (n=1)", text, StringComparison.Ordinal);
        Assert.Contains("  Required approvals: 33% (1 requests) (n=3); before: 100% (2 requests) (n=1)", text, StringComparison.Ordinal);   // the whole factory
        Assert.Contains("  Required approvals: – (0 requests) (n=0); before: – (0 requests) (n=0)", Metrics.Render(Metrics.Build(events, [("none", "o/none")], [], Now, 7)), StringComparison.Ordinal);
        Assert.Contains("but a required approval request", text, StringComparison.Ordinal);
        Assert.Contains("the plan critic approving a plan, or the UX designer finishing a design", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Failed_runs_and_redone_runs_are_shares_of_the_windows_runs()
    {
        var n = Numbers(Story);
        Assert.Equal("9%", n["failed_runs"].Value);   // 1 crash of 11 stage runs
        Assert.Equal(11, n["failed_runs"].Sample);
        Assert.StartsWith("45% of runs, 38% of cost", n["reruns"].Value, StringComparison.Ordinal);
    }

    [Fact]
    public void A_window_counts_only_its_own_events_and_an_empty_one_says_so()
    {
        var empty = Metrics.Window(Story, [], Now - TimeSpan.FromDays(30), Now - TimeSpan.FromDays(20)).Numbers;
        Assert.All(empty, m => Assert.Equal(0, m.Sample));
        Assert.Equal("–", empty.Single(m => m.Key == "failed_runs").Value);
        Assert.All(empty, m => Assert.False(string.IsNullOrWhiteSpace(m.Definition)));
    }

    [Fact]
    public void Each_product_has_its_scope_and_the_factory_sums_them()
    {
        JsonObject[] events = [.. Story, E(10, 5, "refiner", Tick.Crashed, repo: "o/blog")];
        var scopes = Metrics.Build(events, [("shop", "o/shop"), ("blog", "o/blog")], [], Now, 7);

        Assert.Equal(["", "shop", "blog"], scopes.Select(s => s.Product));
        Assert.Equal(12, scopes[0].Now.Numbers.Single(m => m.Key == "failed_runs").Sample);
        Assert.Equal(1, scopes[2].Now.Numbers.Single(m => m.Key == "failed_runs").Sample);
        Assert.Equal(Now - TimeSpan.FromDays(7), scopes[1].Before.To);   // the window before, for before and after
        Assert.Single(Metrics.Build(Story, [("shop", "o/shop")], [], Now, 7));   // one product: no factory-wide scope
    }

    [Theory]
    [InlineData(new double[] { }, null, null)]
    [InlineData(new double[] { 5 }, 5d, 5d)]
    [InlineData(new double[] { 4, 1, 3, 2 }, 2d, 4d)]
    [InlineData(new double[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, 5d, 9d)]
    public void Medians_and_p90_are_values_from_the_sample(double[] xs, double? median, double? p90)
    {
        Assert.Equal(median, Metrics.Median(xs));
        Assert.Equal(p90, Metrics.P90(xs));
    }

    [Fact]
    public void The_report_shows_each_number_with_its_sample_the_window_before_and_its_definition()
    {
        var text = Metrics.Render(Metrics.Build(Story, [("shop", "o/shop")], [], Now, 7));
        Assert.Contains("== shop (o/shop), 2026-12-11 12:00 to 2026-12-18 12:00", text, StringComparison.Ordinal);
        Assert.Contains("  Failed runs: 9% (n=11); before: – (n=0)", text, StringComparison.Ordinal);
        Assert.Contains("crashed, failed or gave no valid output", text, StringComparison.Ordinal);
        Assert.Contains("    review asked for changes: 2 runs, $3.00, 1.0 h", text, StringComparison.Ordinal);
    }

    // ADR-132, ADR-134: the share of runs whose first answer the schema rejected
    private static JsonObject Rejected(double hoursAgo, int issue, string stage)
    {
        var e = E(hoursAgo, issue, stage, "done", run: true);
        e["rejected"] = "/title: maxLength: Value should be at most 72 characters";
        return e;
    }

    private static JsonObject OnCommit(JsonObject e, string sha)
    {
        e["factory_sha"] = sha;
        return e;
    }

    [Fact]
    public void Answers_the_schema_rejected_are_a_share_of_the_runs()
    {
        var events = new[] { E(1, 1, "refiner", "done", run: true), E(2, 2, "refiner", "done", run: true), Rejected(3, 3, "refiner"), Rejected(4, 4, "developer") };

        var number = Metrics.Build(events, [("shop", "o/shop")], [], Now, 7)[0].Now.Numbers.Single(m => m.Key == "rejected_answers");

        Assert.Equal("50%", number.Value);
        Assert.Equal(4, number.Sample);
    }

    [Fact]
    public void A_split_compares_the_time_since_a_commit_with_as_long_before_it()
    {
        var before = new string('a', 40);
        var after = new string('b', 40);
        var events = new[]
        {
            OnCommit(Rejected(15, 1, "refiner"), before),
            OnCommit(Rejected(12, 2, "refiner"), before),
            OnCommit(E(9, 3, "refiner", "done", run: true), after),
            OnCommit(Rejected(5, 4, "refiner"), after),
            OnCommit(E(2, 5, "refiner", "done", run: true), after),
        };

        var since = Metrics.FirstRunOn(events, "bbbbbbb");
        var scope = Metrics.Build(events, [("shop", "o/shop")], [], Now, 7, since)[0];

        Assert.Equal(Now.AddHours(-9), since);
        Assert.Equal(Now.AddHours(-9), scope.Now.From);
        Assert.Equal(Now.AddHours(-18), scope.Before.From);
        Assert.Equal("33%", scope.Now.Numbers.Single(m => m.Key == "rejected_answers").Value);
        Assert.Equal("100%", scope.Before.Numbers.Single(m => m.Key == "rejected_answers").Value);
    }

    [Fact]
    public void A_commit_no_event_names_has_no_first_run()
    {
        Assert.Null(Metrics.FirstRunOn([E(1, 1, "refiner", "done", run: true)], "abcdef1"));
        Assert.Throws<ArgumentException>(() => Metrics.FirstRunOn([], "abc"));
        Assert.Throws<ArgumentOutOfRangeException>(() => Metrics.Build([], [("shop", "o/shop")], [], Now, 7, Now.AddHours(1)));
    }
}
