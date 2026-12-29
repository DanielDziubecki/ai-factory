using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Xunit;

namespace Factory.Core.Tests;

// Tests for the scheduler (planned → refining) and the milestone context a stage gets. The plan is
// PlanTests' fixture: M1-T1, M1-T2 (depends on T1), M1-T3 (depends on T1 and T2), created as #100-#102.

public sealed class SchedulerTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-scheduler-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private PlanStore Store => new(Path.Combine(_tmp, "plans"));

    private EventLog Events => new(Path.Combine(_tmp, "events.jsonl"));

    /// <summary>A plan for o/shop recorded as approved: its tickets created as #100, #101, ...</summary>
    private void Approved(JsonObject? plan = null, int issue = 5, string repo = "o/shop", params string[] skip)
    {
        var record = Store.Create(repo, issue, plan ?? Plans.Valid());
        var n = 100;
        foreach (var t in ApprovablePlan.Parse(record.Plan).Milestones.SelectMany(m => m.Tickets))
        {
            if (!skip.Contains(t.Key))
            {
                record.Tickets[t.Key] = n;
            }

            n++;
        }

        Store.Save(record);
    }

    /// <summary>Answers `issue list` with the given issues ("number:status" or "number:status:closed"); records edits.</summary>
    private sealed class Gh(params string[] issues) : IGh
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public bool FailList { get; init; }
        /// <summary>Author login and whether source:agent is on, per issue number.</summary>
        public Dictionary<int, (string Author, bool Agent)> By { get; init; } = [];
        /// <summary>Issues that carry source:human (ADR-064).</summary>
        public HashSet<int> Human { get; init; } = [];
        /// <summary>Issues that carry priority:high (ADR-123).</summary>
        public HashSet<int> Priority { get; init; } = [];
        /// <summary>Issue bodies, for their "Waits for: #N" lines (ADR-079).</summary>
        public Dictionary<int, string> Bodies { get; init; } = [];
        public int FailEditOf { get; init; }

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add(args);
            if (args[1] == "list")
            {
                var list = new JsonArray(issues.Select(i =>
                {
                    var p = i.Split(':');
                    var number = int.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture);
                    var labels = new JsonArray(new JsonObject { ["name"] = "status:" + p[1] }, new JsonObject { ["name"] = "type:feature" });
                    var o = new JsonObject
                    {
                        ["number"] = number,
                        ["state"] = p.Length > 2 ? "CLOSED" : "OPEN",
                        ["labels"] = labels,
                        ["title"] = "A ticket",
                        ["body"] = Bodies.GetValueOrDefault(number, ""),
                    };
                    if (Priority.Contains(number))
                    {
                        labels.Add(new JsonObject { ["name"] = OpenIssue.PriorityLabel });
                    }

                    if (By.TryGetValue(number, out var by))
                    {
                        o["author"] = new JsonObject { ["login"] = by.Author };
                        if (by.Agent)
                        {
                            labels.Add(new JsonObject { ["name"] = "source:agent" });
                        }

                        if (Human.Contains(number))
                        {
                            labels.Add(new JsonObject { ["name"] = "source:human" });
                        }
                    }

                    return (JsonNode)o;
                }).ToArray());
                return Task.FromResult(FailList
                    ? new AgentResult(1, "", "HTTP 401 ghp_0123456789abcdefghijABCDEFGHIJ012345", false, TimeSpan.Zero)
                    : new AgentResult(0, list.ToJsonString(), "", false, TimeSpan.Zero));
            }

            var failed = args[1] == "edit" && args[2] == FailEditOf.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Task.FromResult(new AgentResult(failed ? 1 : 0, "", failed ? "HTTP 502 ghp_0123456789abcdefghijABCDEFGHIJ012345" : "", false, TimeSpan.Zero));
        }

        public List<IReadOnlyList<string>> Edits => Calls.Where(c => c[1] == "edit").ToList();
    }

    private async Task<IReadOnlyList<ScheduleDecision>> Run(Gh gh, int wip = 3, bool apply = true, string? login = null, SchedulerLane? lane = null) =>
        await new Scheduler(Rules, Store, gh, Events, wip, lane: lane, factoryLogin: login).RunAsync("o/shop", apply, CancellationToken.None);

    [Fact]
    public async Task A_ticket_labelled_priority_high_is_picked_before_the_plans_earlier_tickets()
    {
        // ADR-123: #101 jumps the queue; the rest keep the plan's order and the WIP limit still holds
        var plan = Plans.Valid();
        plan["milestones"]![0]!["tickets"]![1]!["depends_on"] = new JsonArray();   // #101 no longer waits for #100
        Approved(plan);
        var gh = new Gh("100:planned", "101:planned") { Priority = { 101 } };

        var d = await Run(gh, wip: 1);

        Assert.Equal([(101, true), (100, false)], d.Select(x => (x.Issue, x.Picked)));
        Assert.Equal(["101"], gh.Edits.Select(e => e[2]));
    }

    [Theory]
    [InlineData("planned", "7:in-dev", false)]        // a spec doesn't run ahead of an issue outside the plan
    [InlineData("planned", "7:planned", false)]
    [InlineData("ready", "7:in-review", false)]
    [InlineData("planned", "7:merged", true)]
    [InlineData("ready", "7:in-dev:closed", true)]
    [InlineData("ready", "100:ready", true)]          // its own number never holds it
    public async Task A_ticket_that_waits_for_an_issue_outside_its_plan_takes_no_slot(string from, string other, bool picked)
    {
        Approved(skip: ["M1-T2", "M1-T3"]);
        var number = other.Split(':')[0];
        var gh = new Gh([.. new[] { $"100:{from}", other }.Distinct()]) { Bodies = { [100] = $"Text.\r\n\r\nWaits for: #{number}\r\n" } };

        var d = Assert.Single(await Run(gh, lane: from == "ready" ? SchedulerLane.Development : SchedulerLane.Spec));

        Assert.Equal(picked, d.Picked);
        Assert.Equal(picked ? 1 : 0, gh.Edits.Count);
        if (!picked)
        {
            Assert.Equal("it waits for #7 to merge or close", d.Reason);
        }
    }

    [Fact]
    public async Task A_waiting_issue_leaves_the_last_slot_to_the_issue_it_waits_for()
    {
        var gh = new Gh("40:planned", "41:planned")
        {
            By = { [40] = ("factory-bot", true), [41] = ("factory-bot", true) },
            Bodies = { [40] = "Waits for: #41" },
        };

        var d = await Run(gh, wip: 1, login: "factory-bot");

        Assert.Equal([(40, false), (41, true)], d.Select(x => (x.Issue, x.Picked)));
    }

    [Fact]
    public async Task A_priority_high_issue_the_factory_opened_itself_is_picked_before_its_older_ones()
    {
        var gh = new Gh("40:planned", "41:planned") { By = { [40] = ("factory-bot", true), [41] = ("factory-bot", true) }, Priority = { 41 } };

        var d = await Run(gh, wip: 1, login: "factory-bot");

        Assert.Equal([(41, true), (40, false)], d.Select(x => (x.Issue, x.Picked)));
    }

    [Fact]
    public async Task An_issue_the_factory_opened_itself_is_picked_after_the_plan_s_tickets()
    {
        Approved();
        var gh = new Gh("100:planned", "101:planned", "40:planned", "41:planned") { By = { [40] = ("factory-bot", true), [41] = ("factory-bot", true) } };

        var d = await Run(gh, wip: 2, login: "factory-bot");

        Assert.Equal([(100, true), (101, false), (40, true), (41, false)], d.Select(x => (x.Issue, x.Picked)));
        Assert.Equal(Scheduler.FactoryTicketKey, d[2].Key);
        Assert.StartsWith("critique and refining are full", d[3].Reason, StringComparison.Ordinal);
        Assert.Equal(["100", "40"], gh.Edits.Select(e => e[2]));
        Assert.Equal("picked", Logged().Last()["outcome"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("someone-else", true)]    // source:agent is just a label anyone with triage can add
    [InlineData("factory-bot", false)]    // the factory's own issue without source:agent: not one it opened as a ticket
    public async Task Only_an_issue_the_factory_authored_with_source_agent_is_its_own(string author, bool agent)
    {
        var gh = new Gh("40:planned") { By = { [40] = (author, agent) } };

        Assert.Empty(await Run(gh, login: "factory-bot"));
        Assert.Empty(gh.Edits);
    }

    [Fact]
    public async Task A_draft_daniel_accepted_is_picked_like_the_factorys_own_issues_within_the_wip_limit()
    {
        // ADR-064: the factory opened it with source:human; the author is GitHub's record, the label alone is not enough
        var gh = new Gh("40:planned", "41:planned", "42:planned") { By = { [40] = ("factory-bot", false), [41] = ("factory-bot", false), [42] = ("someone-else", false) }, Human = [40, 41, 42] };

        var d = await Run(gh, wip: 1, login: "factory-bot");

        Assert.Equal([(40, true), (41, false)], d.Select(x => (x.Issue, x.Picked)));
        Assert.Equal(["40"], gh.Edits.Select(e => e[2]));
    }

    [Fact]
    public async Task A_ready_draft_goes_into_development_too()
    {
        var gh = new Gh("40:ready") { By = { [40] = ("factory-bot", false) }, Human = [40] };

        var d = await Run(gh, login: "factory-bot", lane: SchedulerLane.Development);

        Assert.True(d.Single().Picked);
    }

    [Fact]
    public async Task A_plan_ticket_the_factory_authored_is_picked_once_by_the_plan()
    {
        Approved();
        var gh = new Gh("100:planned") { By = { [100] = ("factory-bot", true) } };

        var d = await Run(gh, login: "factory-bot");

        Assert.Equal("M1-T1", d.Single().Key);
        Assert.Single(gh.Edits);
    }

    [Fact]
    public async Task Without_the_factory_s_login_only_plan_tickets_move()
    {
        var gh = new Gh("40:planned") { By = { [40] = ("factory-bot", true) } };

        Assert.Empty(await Run(gh));
    }

    [Fact]
    public async Task The_factory_s_own_ready_issue_goes_into_development()
    {
        var gh = new Gh("40:ready", "41:planned") { By = { [40] = ("Factory-Bot", true), [41] = ("factory-bot", true) } };

        var d = await Run(gh, login: "factory-bot", lane: SchedulerLane.Development);

        Assert.Equal(40, d.Single().Issue);
        Assert.Equal(["issue", "edit", "40", "--repo", "o/shop", "--remove-label", "status:ready", "--add-label", "status:in-dev"], gh.Edits.Single());
    }

    /// <summary>A status move in the factory's own event log.</summary>
    private void Recorded(int issue, string? from, string to, string repo = "o/shop", string stage = "triage") => Events.Append(new StageEvent
    {
        Ts = DateTimeOffset.UtcNow,
        Repo = repo,
        Issue = issue,
        Stage = stage,
        Actor = stage,
        Outcome = "accept",
        FromStatus = from,
        ToStatus = to,
    });

    [Theory]
    [InlineData("proposed")]      // triage accepted it
    [InlineData("needs-human")]   // Daniel's /approve put it there
    public async Task An_accepted_issue_is_picked_whoever_opened_it(string from)
    {
        // ADR-154: #223 sat in planned for a day, because Daniel had opened it and no plan listed it
        Recorded(40, from, "planned");
        var gh = new Gh("40:planned") { By = { [40] = ("someone-else", false) } };

        var d = Assert.Single(await Run(gh, login: "factory-bot"));

        Assert.Equal((40, true, Scheduler.AcceptedTicketKey), (d.Issue, d.Picked, d.Key));
        Assert.Equal(["40"], gh.Edits.Select(e => e[2]));
    }

    [Fact]
    public async Task An_accepted_issue_goes_into_development_after_the_plan_s_tickets_and_within_the_limit()
    {
        Approved();
        Recorded(40, "proposed", "planned");
        Recorded(41, "proposed", "planned");
        var gh = new Gh("41:ready", "40:ready", "100:ready");

        var d = await Run(gh, wip: 2, lane: SchedulerLane.Development);

        Assert.Equal([(100, true), (40, true), (41, false)], d.Select(x => (x.Issue, x.Picked)));
    }

    [Fact]
    public async Task Only_a_recorded_acceptance_of_this_repo_counts()
    {
        Recorded(40, "proposed", "planned", repo: "o/other");
        Recorded(41, null, "planned", stage: "status_repair");   // a repair repeats a move, it accepts nothing
        Recorded(42, "proposed", "rejected");
        var gh = new Gh("40:planned", "41:planned", "42:planned", "43:planned");   // #43: only a label

        Assert.Empty(await Run(gh, login: "factory-bot"));
        Assert.Empty(gh.Edits);
    }

    [Fact]
    public void Unclaimed_names_the_waiting_issues_no_lane_will_move()
    {
        Approved();
        Recorded(40, "proposed", "planned");
        Notify.StatusIssue Issue(int n, string status, string? author = "someone", params string[] more) => new(n, "t", ["status:" + status, .. more]) { Author = author };

        var unclaimed = Scheduler.Unclaimed("o/shop",
            [
                Issue(40, "planned"), Issue(41, "planned"), Issue(42, "ready"), Issue(43, "proposed"), Issue(44, "in-dev"),
                Issue(45, "planned", "Factory-Bot", "source:agent"), Issue(46, "planned", "factory-bot"), Issue(47, "planned", "someone", "source:human"),
                Issue(48, "planned", null, "source:agent"), Issue(100, "planned"),
            ],
            Store.All("o/shop"), new Notify.EventReader(Events.Path).All(), "factory-bot");

        Assert.Equal([41, 42, 46, 47, 48], unclaimed.Order());
    }

    private List<JsonObject> Logged() =>
        File.Exists(Events.Path) ? File.ReadAllLines(Events.Path).Select(l => JsonNode.Parse(l)!.AsObject()).ToList() : [];

    [Fact]
    public async Task Only_a_ticket_whose_dependencies_are_done_is_picked()
    {
        Approved();
        var gh = new Gh("100:planned", "101:planned", "102:planned");

        var d = await Run(gh);

        Assert.Equal([(100, true), (101, false), (102, false)], d.Select(x => (x.Issue, x.Picked)));
        Assert.Equal("waits for #100 (M1-T1)", d[1].Reason);
        Assert.Equal("waits for #100 (M1-T1), #101 (M1-T2)", d[2].Reason);
        Assert.Equal(["issue", "edit", "100", "--repo", "o/shop", "--remove-label", "status:planned", "--add-label", "status:refining"], gh.Edits.Single());
    }

    [Theory]
    [InlineData("merged", true, true)]
    [InlineData("deployed", true, true)]
    [InlineData("in-dev", true, false)]           // ADR-091: its spec may be written while the dependency is built
    [InlineData("in-review", true, false)]
    [InlineData("ready-to-merge", true, false)]
    [InlineData("ready", false, false)]           // one level ahead only: a dependency that isn't built yet holds its spec back
    [InlineData("refining", false, false)]
    [InlineData("needs-human", false, false)]
    [InlineData("rejected", false, false)]        // a rejected dependency is Daniel's call, not the scheduler's
    public async Task A_spec_starts_once_its_dependencies_are_built_and_development_once_they_are_merged(string status, bool spec, bool development)
    {
        Approved();

        var s = await Run(new Gh($"100:{status}", "101:planned", "102:planned"));
        var d = await Run(new Gh($"100:{status}", "101:ready", "102:ready"), lane: SchedulerLane.Development);

        Assert.Equal((spec, development), (s.Single(x => x.Issue == 101).Picked, d.Single(x => x.Issue == 101).Picked));
        Assert.False(s.Single(x => x.Issue == 102).Picked);   // T2 itself isn't built yet
        Assert.False(d.Single(x => x.Issue == 102).Picked);
    }

    [Fact]
    public async Task The_spec_loop_limit_counts_refining_critique_and_its_own_picks()
    {
        Approved(Plans.Mutate(p =>
        {
            Plans.Ticket(p, 1)["depends_on"] = new JsonArray();
            Plans.Ticket(p, 2)["depends_on"] = new JsonArray();
        }));
        var gh = new Gh("7:critique", "100:planned", "101:planned", "102:planned", "8:refining:closed");

        var d = await Run(gh, wip: 3);

        Assert.Equal([true, true, false], d.Select(x => x.Picked));   // 1 in critique + 2 picked = 3; a closed one doesn't count
        Assert.Equal("critique and refining are full (3 of 3, budgets.yml wip_refining)", d[2].Reason);
        Assert.Equal(2, gh.Edits.Count);
    }

    [Fact]
    public async Task A_limit_of_zero_picks_nothing()
    {
        Approved();

        var d = await Run(new Gh("100:planned"), wip: 0);

        Assert.False(Assert.Single(d).Picked);
    }

    [Fact]
    public async Task A_move_is_recorded_as_the_systems_pick()
    {
        Approved();

        await Run(new Gh("100:planned"));

        var e = Assert.Single(Logged());
        Assert.Equal("schedule", e["stage"]!.GetValue<string>());
        Assert.Equal("system", e["actor"]!.GetValue<string>());
        Assert.Equal("picked", e["outcome"]!.GetValue<string>());
        Assert.Equal("planned", e["from_status"]!.GetValue<string>());
        Assert.Equal("refining", e["to_status"]!.GetValue<string>());
        Assert.Equal(100, e["issue"]!.GetValue<int>());
        Assert.Empty(new SchemaValidator(Paths.Schemas).Validate("event.schema.json", e));
    }

    [Fact]
    public async Task Without_apply_it_decides_and_changes_nothing()
    {
        Approved();
        var gh = new Gh("100:planned");

        var d = await Run(gh, apply: false);

        Assert.True(Assert.Single(d).Picked);
        Assert.Empty(gh.Edits);
        Assert.Empty(Logged());
    }

    [Fact]
    public async Task Tickets_not_waiting_in_planned_are_left_alone()
    {
        Approved();

        var d = await Run(new Gh("100:refining", "101:planned:closed", "102:planned"));

        Assert.Equal([102], d.Select(x => x.Issue));   // #100 is in work, #101 is closed
    }

    [Fact]
    public async Task A_dependency_that_was_never_created_blocks()
    {
        Approved(skip: "M1-T1");

        var d = await Run(new Gh("101:planned"));

        Assert.Equal("waits for M1-T1 (not created)", Assert.Single(d).Reason);
    }

    [Fact]
    public async Task Issues_outside_the_factorys_plans_are_never_moved()
    {
        Approved();
        var gh = new Gh("3:planned", "100:merged");

        var d = await Run(gh);

        Assert.Empty(d);
        Assert.Empty(gh.Edits);
    }

    [Fact]
    public async Task Another_repos_plans_are_not_this_repos()
    {
        Approved(repo: "o/other");

        Assert.Empty(await Run(new Gh("100:planned")));
    }

    [Fact]
    public async Task A_failed_move_stops_and_keeps_what_was_recorded()
    {
        Approved(Plans.Mutate(p =>
        {
            Plans.Ticket(p, 1)["depends_on"] = new JsonArray();
            Plans.Ticket(p, 2)["depends_on"] = new JsonArray();
        }));
        var gh = new Gh("100:planned", "101:planned", "102:planned") { FailEditOf = 101 };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(gh));

        Assert.Contains("#101", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_", ex.Message, StringComparison.Ordinal);
        Assert.Equal([100], Logged().Select(e => e["issue"]!.GetValue<int>()));
    }

    [Fact]
    public async Task A_failed_issue_list_moves_nothing()
    {
        Approved();
        var gh = new Gh() { FailList = true };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(gh));

        Assert.DoesNotContain("ghp_", ex.Message, StringComparison.Ordinal);
        Assert.Empty(gh.Edits);
    }

    [Fact]
    public void The_budget_for_the_spec_loop_is_read() =>
        Assert.True(BudgetsConfig.Load(Path.Combine(Paths.Config, "budgets.yml")).RateLimits.WipRefining > 0);

    [Fact]
    public void Plans_are_listed_oldest_first_and_a_ticket_is_found_by_its_number()
    {
        Approved(issue: 9);
        var second = Store.Load("o/shop", 9)!;
        Approved(issue: 5);

        Assert.Equal([5, 9], Store.All("o/shop").Select(r => r.Issue));
        Assert.Equal("M1-T2", Store.TicketOf("o/shop", 101)!.Value.Key);
        Assert.Null(Store.TicketOf("o/shop", 7));
        Assert.Empty(new PlanStore(Path.Combine(_tmp, "none")).All("o/shop"));
        Assert.NotNull(second);
    }

    [Fact]
    public void A_stage_sees_its_milestone_and_the_other_tickets()
    {
        Approved();

        var input = MilestoneContext.For(Store, "o/shop", 101)!;

        Assert.Equal("o/shop milestone M1 from plan #5 (the factory's record)", input.Source);
        var text = input.Text.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("This issue is ticket M1-T2 of milestone M1: Offers in one list.", text, StringComparison.Ordinal);
        Assert.Contains("Milestone goal: See offers from two boards in one list.", text, StringComparison.Ordinal);
        Assert.Contains("- #100 M1-T1: Walking skeleton\n", text, StringComparison.Ordinal);
        Assert.Contains("- #101 M1-T2 (this one): Read board A (depends on M1-T1)", text, StringComparison.Ordinal);
        Assert.Contains("- #102 M1-T3: Spike: board B's API (depends on M1-T1, M1-T2)", text, StringComparison.Ordinal);
        Assert.Null(MilestoneContext.For(Store, "o/shop", 7));
    }

    [Fact]
    public void A_tickets_plan_dependencies_are_the_issues_of_its_depends_on_keys()
    {
        Approved();

        Assert.Equal([100], PlanDependencies.For(Store, "o/shop", 101));
        Assert.Equal([100, 101], PlanDependencies.For(Store, "o/shop", 102));
        Assert.Empty(PlanDependencies.For(Store, "o/shop", 100));
    }

    [Fact]
    public void A_depends_on_key_without_a_created_ticket_and_an_issue_in_no_plan_give_no_dependency()
    {
        Approved(skip: "M1-T1");

        Assert.Empty(PlanDependencies.For(Store, "o/shop", 101));
        Assert.Equal([101], PlanDependencies.For(Store, "o/shop", 102));
        Assert.Empty(PlanDependencies.For(Store, "o/shop", 7));
    }

    [Fact]
    public void All_plan_dependencies_of_a_repo_are_read_at_once()
    {
        Approved();

        var all = PlanDependencies.All(Store, "o/shop");

        Assert.Equal([100, 101, 102], all.Keys.Order());
        Assert.Empty(all[100]);
        Assert.Equal([100], all[101]);
        Assert.Equal([100, 101], all[102]);
    }

    [Fact]
    public void The_milestone_block_holds_facts_and_no_instruction()
    {
        Approved();

        var text = MilestoneContext.For(Store, "o/shop", 101)!.Text;

        // a stage reads it as untrusted data: an instruction there is flagged as an injection (job-radar#7)
        foreach (var word in new[] { "do not", "don't", "never", "must", "should", "propose" })
        {
            Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase);
        }
    }
}
