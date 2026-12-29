using System.Text.Json.Nodes;
using Factory.Core.Commands;
using Factory.Core.GitHub;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Xunit;

namespace Factory.Core.Tests;

// Tests for /approve on a plan issue: the plan record, building milestones and tickets, and the
// command around it. No GitHub: a fake gh answers.

internal static class Plans
{
    public static JsonObject Valid(bool injection = false) => JsonNode.Parse($$"""
        {
          "milestones": [{
            "key": "M1", "title": "Offers in one list", "goal": "See offers from two boards in one list.",
            "tickets": [
              {"key": "M1-T1", "title": "Walking skeleton", "type": "chore", "summary": "Build, one endpoint, CI.", "acceptance_hint": "GET /health answers 200.", "depends_on": [], "size": "S"},
              {"key": "M1-T2", "title": "Read board A", "type": "feature", "summary": "Fetch offers from A.", "acceptance_hint": "Offers from A are listed.", "depends_on": ["M1-T1"], "size": "M"},
              {"key": "M1-T3", "title": "Spike: board B's API", "type": "spike", "summary": "Find out how B pages.", "acceptance_hint": "A note in docs/.", "depends_on": ["M1-T1", "M1-T2"], "size": "S"}
            ]
          }],
          "assumptions": ["One user."],
          "injection_suspected": {{(injection ? "true" : "false")}}
        }
        """)!.AsObject();

    public static JsonObject Mutate(Action<JsonObject> change)
    {
        var plan = Valid();
        change(plan);
        return plan;
    }

    /// <summary>The valid plan with M1-T1 waiting for these issues outside the plan (ADR-175).</summary>
    public static JsonObject Waiting(params int[] issues) =>
        Mutate(p => Ticket(p, 0)["waits_for"] = new JsonArray([.. issues.Select(n => (JsonNode)n)]));

    public static JsonObject Ticket(JsonObject plan, int i) => plan["milestones"]![0]!["tickets"]![i]!.AsObject();
}

public sealed class ApprovablePlanTests
{
    [Fact]
    public void A_valid_plan_parses_in_order()
    {
        var plan = ApprovablePlan.Parse(Plans.Valid());

        var m = Assert.Single(plan.Milestones);
        Assert.Equal("M1: Offers in one list", m.GitHubTitle);
        Assert.Equal(["M1-T1", "M1-T2", "M1-T3"], m.Tickets.Select(t => t.Key));
        Assert.Equal(["M1-T1", "M1-T2"], m.Tickets[2].DependsOn);
        Assert.Equal(3, plan.TicketCount);
        Assert.False(plan.InjectionSuspected);
        Assert.True(ApprovablePlan.Parse(Plans.Valid(injection: true)).InjectionSuspected);
    }

    public static TheoryData<string> Broken => new()
    {
        "no milestones",
        "bad milestone key",
        "bad ticket key",
        "duplicate ticket key",
        "unknown type",
        "type that is a label injection",
        "dependency that isn't a key",
        "empty title",
        "no tickets",
        "no injection flag",
        "bad size",
    };

    [Theory]
    [MemberData(nameof(Broken))]
    public void A_plan_approve_couldnt_build_is_refused_without_quoting_it(string what)
    {
        var plan = Plans.Mutate(p =>
        {
            var m = p["milestones"]![0]!.AsObject();
            switch (what)
            {
                case "no milestones": p.Remove("milestones"); p["escalation"] = new JsonObject(); break;
                case "bad milestone key": m["key"] = "M1; rm -rf /"; break;
                case "bad ticket key": Plans.Ticket(p, 1)["key"] = "T2"; break;
                case "duplicate ticket key": Plans.Ticket(p, 1)["key"] = "M1-T1"; break;
                case "unknown type": Plans.Ticket(p, 0)["type"] = "epic"; break;
                case "type that is a label injection": Plans.Ticket(p, 0)["type"] = "feature --label status:ready"; break;
                case "dependency that isn't a key": Plans.Ticket(p, 1)["depends_on"] = new JsonArray("see #1 and ping @someone"); break;
                case "empty title": Plans.Ticket(p, 0)["title"] = "  "; break;
                case "no tickets": m["tickets"] = new JsonArray(); break;
                case "no injection flag": p.Remove("injection_suspected"); break;
                case "bad size": Plans.Ticket(p, 0)["size"] = "XL"; break;
            }
        });

        var ex = Assert.Throws<FormatException>(() => ApprovablePlan.Parse(plan));
        Assert.DoesNotContain("rm -rf", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("@someone", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("--label", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_ticket_can_wait_for_issues_outside_the_plan_and_an_old_plan_waits_for_none()
    {
        var tickets = ApprovablePlan.Parse(Plans.Waiting(47, 53, 47)).Milestones[0].Tickets;

        Assert.Equal([47, 53], tickets[0].WaitsFor);
        Assert.Empty(tickets[1].WaitsFor);   // no field, as in every plan recorded before ADR-175
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("1.5")]
    [InlineData("1000000000")]
    [InlineData("99999999999")]
    [InlineData("\"47\"")]
    [InlineData("\"o/other#47\"")]
    [InlineData("null")]
    [InlineData("[47]")]
    public void A_wait_that_isnt_an_issue_number_is_refused_without_quoting_it(string value)
    {
        var plan = Plans.Mutate(p => Plans.Ticket(p, 0)["waits_for"] = JsonNode.Parse($"[{value}]"));

        var ex = Assert.Throws<FormatException>(() => ApprovablePlan.Parse(plan));

        Assert.Equal("ticket M1-T1 waits for something that isn't an issue number", ex.Message);
    }

    [Fact]
    public void Waits_that_arent_a_list_are_refused() =>
        Assert.Throws<FormatException>(() => ApprovablePlan.Parse(Plans.Mutate(p => Plans.Ticket(p, 0)["waits_for"] = 47)));

    [Fact]
    public void A_question_is_not_a_plan()
    {
        Assert.True(ApprovablePlan.IsPlan(Plans.Valid()));
        Assert.False(ApprovablePlan.IsPlan(JsonNode.Parse("""{"escalation": {}, "injection_suspected": false}""")!.AsObject()));
        Assert.False(ApprovablePlan.IsPlan(JsonNode.Parse("""{"verdict": "approve"}""")!.AsObject()));
    }
}

public sealed class PlanStoreTests : IDisposable
{
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-plans-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    [Fact]
    public void A_plan_is_recorded_and_read_back_with_its_progress()
    {
        var store = new PlanStore(_tmp);
        var record = store.Create("Owner/Shop", 5, Plans.Valid());
        record.Milestones["M1"] = 3;
        record.Tickets["M1-T1"] = 12;
        store.Save(record);

        var loaded = store.Load("owner/shop", 5);   // GitHub names ignore case

        Assert.NotNull(loaded);
        Assert.Equal(5, loaded.Issue);
        Assert.Equal(3, loaded.Milestones["M1"]);
        Assert.Equal(12, loaded.Tickets["M1-T1"]);
        Assert.Equal("Walking skeleton", Plans.Ticket(loaded.Plan, 0)["title"]!.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(_tmp, "owner", "shop", "5.json.tmp")));
    }

    [Fact]
    public void Another_issue_or_repo_has_no_plan()
    {
        var store = new PlanStore(_tmp);
        store.Create("owner/shop", 5, Plans.Valid());

        Assert.Null(store.Load("owner/shop", 6));
        Assert.Null(store.Load("owner/other", 5));
    }

    [Fact]
    public void A_plan_approve_couldnt_build_is_never_recorded()
    {
        var store = new PlanStore(_tmp);
        Assert.Throws<FormatException>(() => store.Create("owner/shop", 5, Plans.Mutate(p => Plans.Ticket(p, 0)["type"] = "epic")));
        Assert.Null(store.Load("owner/shop", 5));
    }

    [Theory]
    [InlineData("owner/..")]
    [InlineData("owner/.")]
    [InlineData("../x")]
    [InlineData("owner")]
    [InlineData("owner/shop/extra")]
    public void A_repo_name_can_not_leave_the_folder(string repo) =>
        Assert.Throws<ArgumentException>(() => new PlanStore(_tmp).Load(repo, 5));

    [Fact]
    public void A_record_for_another_issue_in_the_wrong_file_is_refused()
    {
        var store = new PlanStore(_tmp);
        store.Create("owner/shop", 5, Plans.Valid());
        File.Copy(Path.Combine(_tmp, "owner", "shop", "5.json"), Path.Combine(_tmp, "owner", "shop", "6.json"));

        Assert.Throws<FormatException>(() => store.Load("owner/shop", 6));
    }
}

/// <summary>
/// A fake gh for plan approvals: labels for `issue view`, numbered milestones and issues, and a
/// failure on the Nth `issue create` or on milestone creation when asked.
/// </summary>
internal sealed class PlanGh(params string[] labels) : IGh
{
    private int _nextIssue = 100;

    public List<IReadOnlyList<string>> Calls { get; } = [];
    public List<string?> Stdins { get; } = [];
    public int FailCreateAt { get; set; }
    public bool FailMilestone { get; init; }
    public string ExistingMilestones { get; init; } = "[]";
    public int Creates { get; private set; }

    /// <summary>What the API answers for an issue by number; any other is a 404 (ADR-175).</summary>
    public Dictionary<int, string> Issues { get; } = [];
    public bool FailIssueRead { get; init; }

    public static string Issue(int number, string state = "open", string label = "status:in-dev", string repo = "o/shop", bool pr = false) =>
        $$"""{"number": {{number}}, "state": "{{state}}", "repository_url": "https://api.github.com/repos/{{repo}}", "labels": [{"name": "{{label}}"}]{{(pr ? ", \"pull_request\": {}" : "")}}}""";

    public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
    {
        Calls.Add(args);
        Stdins.Add(stdin);
        AgentResult Ok(string stdout) => new(0, stdout, "", false, TimeSpan.Zero);
        AgentResult Fail() => new(1, "", "HTTP 502 GH_TOKEN=ghp_secret123456789012345678901234567890", false, TimeSpan.Zero);
        var result = (args[0], args[1]) switch
        {
            ("issue", "view") => Ok(new JsonObject { ["labels"] = new JsonArray(labels.Select(l => (JsonNode)new JsonObject { ["name"] = l }).ToArray()) }.ToJsonString()),
            ("api", "-X") => FailMilestone ? Fail() : Ok("""{"number": 3, "title": "M1: Offers in one list"}"""),
            ("api", var path) when path.Contains("/issues/", StringComparison.Ordinal) =>
                FailIssueRead ? Fail()
                : Issues.TryGetValue(int.Parse(path[(path.LastIndexOf('/') + 1)..], System.Globalization.CultureInfo.InvariantCulture), out var json) ? Ok(json)
                : new AgentResult(1, """{"message":"Not Found"}""", "gh: Not Found (HTTP 404)", false, TimeSpan.Zero),
            ("api", _) => Ok(ExistingMilestones),
            ("issue", "create") => ++Creates == FailCreateAt ? Fail() : Ok($"https://github.com/{repo}/issues/{_nextIssue++}\n"),
            _ => Ok(""),
        };
        return Task.FromResult(result);
    }

    public List<IReadOnlyList<string>> Of(string verb) => Calls.Where(c => c[0] == "issue" && c[1] == verb).ToList();

    public string? Reply => Calls.Select((c, i) => (c, i)).Where(x => x.c[1] == "comment").Select(x => Stdins[x.i]).LastOrDefault();
}

public sealed class PlanApprovalTests : IDisposable
{
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-approval-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private (PlanStore Store, PlanRecord Record) Recorded(JsonObject? plan = null)
    {
        var store = new PlanStore(_tmp);
        return (store, store.Create("o/shop", 5, plan ?? Plans.Valid()));
    }

    [Fact]
    public async Task The_milestone_then_each_ticket_is_created_with_its_labels()
    {
        var (store, record) = Recorded();
        var gh = new PlanGh();

        await new PlanApproval(gh, store).ApplyAsync(record, ApprovablePlan.Parse(record.Plan), CancellationToken.None);

        var milestone = gh.Calls.First();
        Assert.Equal(["api", "-X", "POST", "repos/o/shop/milestones", "--input", "-"], milestone);
        var input = JsonNode.Parse(gh.Stdins[0]!)!.AsObject();
        Assert.Equal("M1: Offers in one list", input["title"]!.GetValue<string>());
        Assert.Equal("See offers from two boards in one list.", input["description"]!.GetValue<string>());

        var creates = gh.Of("create");
        Assert.Equal(3, creates.Count);
        Assert.Equal(["issue", "create", "--repo", "o/shop", "--title=Walking skeleton", "--body-file", "-",
            "--label", "status:planned", "--label", "source:plan", "--label", "type:chore", "--milestone=M1: Offers in one list"], creates[0]);
        Assert.Contains("type:spike", creates[2]);

        var saved = store.Load("o/shop", 5)!;
        Assert.Equal(3, saved.Milestones["M1"]);
        Assert.Equal(new Dictionary<string, int> { ["M1-T1"] = 100, ["M1-T2"] = 101, ["M1-T3"] = 102 }, saved.Tickets);
    }

    [Theory]
    [InlineData("planner.md")]
    [InlineData("idea-planner.md")]
    public void The_planners_keep_the_dependency_graph_wide(string prompt)
    {
        // ADR-076: chained dependencies left one ticket buildable at a time
        var text = File.ReadAllText(Path.Combine(FactoryPaths.Discover(AppContext.BaseDirectory).Prompts, prompt));

        Assert.Contains("graph wide", text, StringComparison.Ordinal);
        Assert.Contains("never on one\n   it merely comes after", text.Replace("\r", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void The_idea_planner_orders_two_tickets_on_the_same_schema()
    {
        // ADR-157: job-radar #300 and #301 wrote colliding migrations for one column in parallel
        var text = File.ReadAllText(Path.Combine(FactoryPaths.Discover(AppContext.BaseDirectory).Prompts, "idea-planner.md"))
            .Replace("\r", "", StringComparison.Ordinal).Replace("\n   ", " ", StringComparison.Ordinal);

        Assert.Contains("the same database table, column, constraint or migration need a `depends_on` edge", text, StringComparison.Ordinal);
        Assert.Contains("Tickets on unrelated schema or files stay parallel", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_plan_reviews_notes_go_into_the_tickets_they_name()
    {
        // ADR-075: the critic's findings on its approval are details for each ticket's spec
        var (store, _) = Recorded();
        Assert.True(store.SetReviewNotes("o/shop", 5, ["major: M1-T2 must page past 100 offers. Suggestion: test 101.", "minor: name the boards the same way everywhere."]));
        var record = store.Load("o/shop", 5)!;
        var gh = new PlanGh();

        await new PlanApproval(gh, store).ApplyAsync(record, ApprovablePlan.Parse(record.Plan), CancellationToken.None);

        var bodies = gh.Calls.Select((c, i) => (c, i)).Where(x => x.c[1] == "create").Select(x => gh.Stdins[x.i]!).ToList();
        Assert.DoesNotContain("page past 100", bodies[0], StringComparison.Ordinal);
        Assert.Contains("**From the plan review**", bodies[1], StringComparison.Ordinal);
        Assert.Contains("- major: M1-T2 must page past 100 offers.", bodies[1], StringComparison.Ordinal);
        Assert.All(bodies, b => Assert.Contains("name the boards the same way everywhere", b, StringComparison.Ordinal));
    }

    [Fact]
    public void Only_an_approval_leaves_notes_and_a_new_plan_drops_them()
    {
        static JsonObject Critique(string verdict) => new()
        {
            ["verdict"] = verdict,
            ["findings"] = new JsonArray(new JsonObject { ["severity"] = "major", ["issue"] = "M1-T1 skips retries.", ["suggestion"] = "Retry once." }),
        };

        Assert.Equal(["major: M1-T1 skips retries. Suggestion: Retry once."], IdeaPlan.ReviewNotes(Critique("approve")));
        Assert.Empty(IdeaPlan.ReviewNotes(Critique("changes")));
        Assert.Equal(["a M1-T1 b", "no key"], PlanApproval.NotesFor(["a M1-T1 b", "c M1-T12 d", "no key"], "M1-T1"));

        var (store, _) = Recorded();
        store.SetReviewNotes("o/shop", 5, ["note"]);
        store.Create("o/shop", 5, Plans.Valid(), idea: true);
        Assert.Empty(store.Load("o/shop", 5)!.ReviewNotes);
    }

    [Fact]
    public async Task A_ticket_body_links_its_dependencies_and_its_plan()
    {
        var (store, record) = Recorded();
        var gh = new PlanGh();

        await new PlanApproval(gh, store).ApplyAsync(record, ApprovablePlan.Parse(record.Plan), CancellationToken.None);

        var body = gh.Stdins[gh.Calls.FindLastIndex(c => c[1] == "create")]!;
        Assert.Contains("Find out how B pages.", body, StringComparison.Ordinal);
        Assert.Contains("**Acceptance:** A note in docs/.", body, StringComparison.Ordinal);
        Assert.Contains("**Depends on:** #100 (M1-T1), #101 (M1-T2)", body, StringComparison.Ordinal);
        Assert.Contains("Ticket M1-T3 of milestone M1, from plan #5", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_ticket_body_has_a_line_the_tick_reads_for_each_issue_it_waits_for()
    {
        var (store, record) = Recorded(Plans.Waiting(47, 53));
        var gh = new PlanGh();

        await new PlanApproval(gh, store).ApplyAsync(record, ApprovablePlan.Parse(record.Plan), CancellationToken.None);

        var bodies = gh.Calls.Select((c, i) => (c, i)).Where(x => x.c[1] == "create").Select(x => gh.Stdins[x.i]!).ToList();
        Assert.Contains("**Depends on:** #47, #53", bodies[0], StringComparison.Ordinal);
        Assert.Equal([47, 53], OpenIssue.Dependencies("Walking skeleton", bodies[0]));
        Assert.DoesNotContain("Waits for", bodies[1], StringComparison.Ordinal);
        Assert.Empty(OpenIssue.Dependencies("Read board A", bodies[1]));
    }

    [Fact]
    public async Task A_wait_for_a_built_plan_becomes_a_wait_for_its_tickets()
    {
        // the plan's own issue closes on /approve, before any of its code merges
        var (store, record) = Recorded(Plans.Waiting(4));
        var other = store.Create("o/shop", 4, Plans.Valid());
        other.Tickets["M1-T1"] = 20;
        other.Tickets["M1-T2"] = 21;
        store.Save(other);
        var gh = new PlanGh();

        await new PlanApproval(gh, store).ApplyAsync(record, ApprovablePlan.Parse(record.Plan), CancellationToken.None);

        Assert.Equal([20, 21], OpenIssue.Dependencies(null, gh.Stdins[gh.Calls.FindIndex(c => c[1] == "create")]));
    }

    [Fact]
    public void The_posted_plan_shows_the_waits_with_the_dependencies()
    {
        var plan = Plans.Waiting(47);
        Plans.Ticket(plan, 1)["waits_for"] = new JsonArray(53);

        var text = OutputMarkdown.Render("idea_planner", plan, null);

        Assert.Contains("| M1-T1 | Walking skeleton | chore | S | #47 |", text, StringComparison.Ordinal);
        Assert.Contains("| M1-T2 | Read board A | feature | M | M1-T1, #53 |", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_prompts_and_the_schema_know_the_field()
    {
        var paths = FactoryPaths.Discover(AppContext.BaseDirectory);
        foreach (var prompt in new[] { "planner.md", "idea-planner.md", "plan-critic.md" })
        {
            Assert.Contains("`waits_for`", File.ReadAllText(Path.Combine(paths.Prompts, prompt)), StringComparison.Ordinal);
        }

        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(paths.Schemas, "plan.schema.json")))!;
        var ticket = schema["properties"]!["milestones"]!["items"]!["properties"]!["tickets"]!["items"]!;
        Assert.Equal(ApprovablePlan.MaxIssueNumber, ticket["properties"]!["waits_for"]!["items"]!["maximum"]!.GetValue<int>());
        Assert.DoesNotContain("waits_for", ticket["required"]!.AsArray().Select(r => r!.GetValue<string>()));
    }

    [Fact]
    public async Task A_secret_in_the_plan_is_masked_before_it_reaches_github()
    {
        var (store, record) = Recorded(Plans.Mutate(p => Plans.Ticket(p, 0)["summary"] = "use ghp_0123456789abcdefghijABCDEFGHIJ012345 here"));
        var gh = new PlanGh();

        await new PlanApproval(gh, store).ApplyAsync(record, ApprovablePlan.Parse(record.Plan), CancellationToken.None);

        Assert.DoesNotContain(gh.Stdins, s => s is not null && s.Contains("ghp_0123456789", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_approval_that_stopped_continues_without_creating_a_ticket_twice()
    {
        var (store, record) = Recorded();
        var gh = new PlanGh { FailCreateAt = 2 };

        var ex = await Assert.ThrowsAsync<PlanApprovalException>(() =>
            new PlanApproval(gh, store).ApplyAsync(record, ApprovablePlan.Parse(record.Plan), CancellationToken.None));
        Assert.Equal(1, ex.Created);
        Assert.Equal(3, ex.Total);
        Assert.Contains("M1-T2", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_secret", ex.Message, StringComparison.Ordinal);

        var again = store.Load("o/shop", 5)!;
        Assert.Equal(["M1-T1"], again.Tickets.Keys);
        gh.FailCreateAt = 0;
        var before = gh.Calls.Count;
        await new PlanApproval(gh, store).ApplyAsync(again, ApprovablePlan.Parse(again.Plan), CancellationToken.None);

        var second = gh.Calls.Skip(before).ToList();
        Assert.DoesNotContain(second, c => c[0] == "api");                                 // the milestone is recorded
        Assert.Equal(2, second.Count(c => c[1] == "create"));                              // T2 and T3 only
        Assert.Equal(3, store.Load("o/shop", 5)!.Tickets.Count);
    }

    [Fact]
    public async Task A_milestone_created_but_not_recorded_is_found_by_its_title()
    {
        var (store, record) = Recorded();
        var gh = new PlanGh { FailMilestone = true, ExistingMilestones = """[{"number": 1, "title": "Other"}, {"number": 9, "title": "M1: Offers in one list"}]""" };

        await new PlanApproval(gh, store).ApplyAsync(record, ApprovablePlan.Parse(record.Plan), CancellationToken.None);

        Assert.Equal(9, store.Load("o/shop", 5)!.Milestones["M1"]);
    }

    [Fact]
    public async Task A_milestone_that_cant_be_created_stops_before_any_ticket()
    {
        var (store, record) = Recorded();
        var gh = new PlanGh { FailMilestone = true };

        var ex = await Assert.ThrowsAsync<PlanApprovalException>(() =>
            new PlanApproval(gh, store).ApplyAsync(record, ApprovablePlan.Parse(record.Plan), CancellationToken.None));

        Assert.Equal(0, ex.Created);
        Assert.Empty(gh.Of("create"));
    }

    [Theory]
    [InlineData("https://github.com/o/shop/issues/42", 42)]
    [InlineData("Creating issue in o/shop\n\nhttps://github.com/o/shop/issues/7\n", 7)]
    [InlineData("https://github.com/o/shop/pull/42", null)]
    [InlineData("", null)]
    public void The_issue_number_comes_from_the_url_gh_prints(string stdout, int? expected) =>
        Assert.Equal(expected, PlanApproval.IssueNumber(stdout));
}

public sealed class PlanCommandTests : IDisposable
{
    private static readonly TransitionRules Rules = TransitionRules.Load(FactoryPaths.Discover(AppContext.BaseDirectory));
    private static readonly IReadOnlySet<string> Humans = FactoryHumans.Parse("""["Daniel"]""");
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-plan-command-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private PlanStore Store => new(Path.Combine(_tmp, "plans"));

    private EventLog Events => new(Path.Combine(_tmp, "events.jsonl"));

    private async Task<CommandDecision> Handle(PlanGh gh, string body, bool apply = true) =>
        await new CommandHandler(Rules, Humans, Events, gh, plans: Store)
            .HandleAsync(new CommandRequest("o/shop", 5, "daniel", body), apply, CancellationToken.None);

    [Fact]
    public async Task Approve_creates_the_tickets_and_closes_the_plan()
    {
        Store.Create("o/shop", 5, Plans.Valid());
        var gh = new PlanGh("status:needs-human", "source:agent");

        var d = await Handle(gh, "/approve");

        Assert.Equal(CommandStatus.Applied, d.Status);
        Assert.Equal("created 1 milestone and 3 tickets", d.Reason);
        Assert.Equal(3, gh.Of("create").Count);
        Assert.Equal(["issue", "close", "5", "--repo", "o/shop", "--reason", "completed"], gh.Of("close").Single());
        Assert.Equal(["issue", "edit", "5", "--repo", "o/shop", "--remove-label", "status:needs-human"], gh.Of("edit").Single());
        var close = gh.Calls.FindIndex(c => c[1] == "close");
        Assert.True(close < gh.Calls.FindIndex(c => c[1] == "edit"));   // closed before its label goes

        var e = JsonNode.Parse(File.ReadAllLines(Events.Path).Single())!.AsObject();
        Assert.Equal("approve", e["outcome"]!.GetValue<string>());
        Assert.Equal("needs-human", e["from_status"]!.GetValue<string>());
        Assert.Null(e["to_status"]);

        Assert.Equal("Applied /approve from daniel: created M1 (milestone 3) with 3 tickets in status:planned: #100 M1-T1, #101 M1-T2, #102 M1-T3. This plan is closed.", gh.Reply);
        Assert.DoesNotContain("Walking skeleton", gh.Reply, StringComparison.Ordinal);   // titles stay on the tickets
    }

    [Fact]
    public async Task A_dry_run_says_what_it_would_create_and_creates_nothing()
    {
        Store.Create("o/shop", 5, Plans.Valid());
        var gh = new PlanGh("status:needs-human");

        var d = await Handle(gh, "/approve", apply: false);

        Assert.Equal(CommandStatus.Accepted, d.Status);
        Assert.Equal("creates 1 milestone and 3 tickets from the plan, then closes it", d.Reason);
        Assert.Equal(["view"], gh.Calls.Select(c => c[1]));
    }

    [Fact]
    public async Task A_stopped_approval_says_so_and_the_next_one_finishes()
    {
        Store.Create("o/shop", 5, Plans.Valid());
        var gh = new PlanGh("status:needs-human") { FailCreateAt = 3 };

        var first = await Handle(gh, "/approve");

        Assert.Equal(CommandStatus.Rejected, first.Status);
        Assert.Empty(gh.Of("close"));
        Assert.Equal("Not finished /approve: 2 of 3 tickets created. Post /approve again to create the rest; nothing is created twice.", gh.Reply);
        Assert.False(File.Exists(Events.Path));

        gh.FailCreateAt = 0;
        var second = await Handle(gh, "/approve");

        Assert.Equal(CommandStatus.Applied, second.Status);
        Assert.Equal(4, gh.Creates);   // 2 + the failed one + the last
        Assert.Single(gh.Of("close"));
    }

    [Theory]
    [InlineData(47, "doesn't exist in this repository")]
    [InlineData(5, "is this plan's own issue")]
    [InlineData(60, "is a pull request, not an issue")]
    [InlineData(61, "doesn't exist in this repository")]
    [InlineData(62, "is an idea without tickets yet")]
    [InlineData(63, "is an idea without tickets yet")]
    public async Task A_wait_for_something_that_cant_hold_the_ticket_refuses_the_approval_before_anything_is_created(int number, string why)
    {
        Store.Create("o/shop", 5, Plans.Waiting(number));
        Store.Create("o/shop", 63, Plans.Valid(), idea: true);
        var gh = new PlanGh("status:needs-human")
        {
            Issues =
            {
                [60] = PlanGh.Issue(60, pr: true),
                [61] = PlanGh.Issue(8, repo: "o/other"),   // transferred
                [62] = PlanGh.Issue(62, label: "status:idea"),
                [63] = PlanGh.Issue(63, label: "status:needs-human"),
            },
        };

        var d = await Handle(gh, "/approve");

        Assert.Equal(CommandStatus.Rejected, d.Status);
        Assert.StartsWith($"M1-T1 waits for #{number}, which {why}", d.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(gh.Calls, c => c[1] is "-X" or "create" or "close");
        Assert.Contains("Nothing changed", gh.Reply, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("open", "status:in-dev", "o/shop")]
    [InlineData("closed", "status:merged", "O/Shop")]   // GitHub names ignore case
    [InlineData("closed", "status:idea", "o/shop")]
    public async Task A_wait_for_an_issue_of_the_repo_is_approved(string state, string label, string repo)
    {
        Store.Create("o/shop", 5, Plans.Waiting(47));
        var gh = new PlanGh("status:needs-human") { Issues = { [47] = PlanGh.Issue(47, state, label, repo) } };

        Assert.Equal(CommandStatus.Applied, (await Handle(gh, "/approve")).Status);
    }

    [Fact]
    public async Task A_wait_that_cant_be_read_stops_the_approval_without_calling_it_missing()
    {
        Store.Create("o/shop", 5, Plans.Waiting(47));
        var gh = new PlanGh("status:needs-human") { FailIssueRead = true };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Handle(gh, "/approve"));

        Assert.DoesNotContain("ghp_", ex.Message, StringComparison.Ordinal);
        Assert.Empty(gh.Of("create"));
    }

    [Fact]
    public async Task An_approval_that_continues_doesnt_check_the_waits_again()
    {
        Store.Create("o/shop", 5, Plans.Waiting(47));
        var gh = new PlanGh("status:needs-human") { FailCreateAt = 2, Issues = { [47] = PlanGh.Issue(47) } };
        Assert.Equal(CommandStatus.Rejected, (await Handle(gh, "/approve")).Status);

        gh.FailCreateAt = 0;
        gh.Issues.Clear();   // deleted since

        Assert.Equal(CommandStatus.Applied, (await Handle(gh, "/approve")).Status);
    }

    [Fact]
    public async Task A_plan_that_reported_an_injection_cant_be_approved()
    {
        Store.Create("o/shop", 5, Plans.Valid(injection: true));
        var gh = new PlanGh("status:needs-human");

        var d = await Handle(gh, "/approve");

        Assert.Equal(CommandStatus.Rejected, d.Status);
        Assert.Empty(gh.Of("create"));
        Assert.DoesNotContain(gh.Calls, c => c[0] == "api");
        Assert.StartsWith("Not applied /approve: the planner reported", gh.Reply, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/answer make it smaller")]
    [InlineData("/pick 2")]
    public async Task A_plan_takes_only_approve_or_reject(string body)
    {
        Store.Create("o/shop", 5, Plans.Valid());
        var gh = new PlanGh("status:needs-human");

        var d = await Handle(gh, body);

        Assert.Equal(CommandStatus.Rejected, d.Status);
        Assert.Equal("a plan takes /approve, or /reject with a reason", d.Reason);
        Assert.Empty(gh.Of("create"));
    }

    [Fact]
    public async Task Reject_ends_a_plan_like_any_other_issue()
    {
        Store.Create("o/shop", 5, Plans.Valid());
        var gh = new PlanGh("status:needs-human");

        var d = await Handle(gh, "/reject not now");

        Assert.Equal(CommandStatus.Applied, d.Status);
        Assert.Equal("rejected", d.To);
        Assert.Empty(gh.Of("create"));
    }

    [Fact]
    public async Task A_plan_issue_that_no_longer_waits_is_not_built()
    {
        Store.Create("o/shop", 5, Plans.Valid());
        var gh = new PlanGh("status:rejected");

        var d = await Handle(gh, "/approve");

        Assert.Equal(CommandStatus.Rejected, d.Status);
        Assert.Empty(gh.Of("create"));
    }

    [Fact]
    public async Task Approve_without_a_recorded_plan_follows_the_origin_rules()
    {
        var gh = new PlanGh("status:needs-human");

        var d = await Handle(gh, "/approve");

        Assert.Equal(CommandStatus.Rejected, d.Status);   // no origin: only /reject
        Assert.Empty(gh.Of("create"));
    }
}
