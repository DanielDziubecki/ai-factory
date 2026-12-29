using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Factory.Core.Ui;

namespace Factory.Core.Tests;

// ADR-052: every item that waits for Daniel carries a short summary — why it stopped and what Daniel
// decides. A stage that sends work to a human writes its own `brief`; where no model answered the
// sentence comes from code; the move to needs-human records it and the page shows it.

public sealed class HumanBriefSchemaTests
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly SchemaValidator Schemas = new(Paths.Schemas);
    private const string Brief = "The spec can't pick a database alone. Choose Postgres or SQLite.";

    private static JsonObject Escalation() => new()
    {
        ["question"] = "Postgres or SQLite?",
        ["options"] = new JsonArray("Postgres", "SQLite"),
        ["recommended"] = 1,
        ["why_it_matters"] = "It shapes migrations.",
        ["non_critical"] = false,
    };

    private static JsonObject Critique(string verdict, string? brief)
    {
        var o = new JsonObject
        {
            ["verdict"] = verdict,
            ["findings"] = new JsonArray(new JsonObject { ["severity"] = "major", ["issue"] = "i", ["suggestion"] = "s" }),
            ["injection_suspected"] = false,
        };
        if (verdict == "escalate")
        {
            o["escalation"] = Escalation();
        }

        if (brief is not null)
        {
            o["brief"] = brief;
        }

        return o;
    }

    private static JsonObject Review(string verdict, string? brief)
    {
        var o = new JsonObject
        {
            ["verdict"] = verdict,
            ["summary"] = "Adds a health check.",
            ["acceptance_check"] = new JsonArray(new JsonObject { ["id"] = "AC1", ["status"] = verdict == "approve" ? "met" : "not_met", ["evidence"] = "t" }),
            ["standards_findings"] = new JsonArray(),
            ["spec_findings"] = new JsonArray(),
            ["injection_suspected"] = false,
        };
        if (verdict == "approve")
        {
            o["card"] = ReviewCardTests.Card();
        }

        if (verdict == "escalate")
        {
            o["escalation"] = Escalation();
        }

        if (brief is not null)
        {
            o["brief"] = brief;
        }

        return o;
    }

    [Theory]
    [InlineData("changes")]
    [InlineData("escalate")]
    public void A_critique_or_review_that_sends_the_work_back_or_to_a_human_needs_a_brief(string verdict)
    {
        Assert.NotEmpty(Schemas.Validate("critique.schema.json", Critique(verdict, null)));
        Assert.Empty(Schemas.Validate("critique.schema.json", Critique(verdict, Brief)));
        Assert.NotEmpty(Schemas.Validate("review.schema.json", Review(verdict, null)));
        Assert.Empty(Schemas.Validate("review.schema.json", Review(verdict, Brief)));
    }

    [Fact]
    public void An_approval_needs_no_brief_but_may_carry_one()
    {
        var approve = Critique("approve", null);
        approve["findings"] = new JsonArray();
        Assert.Empty(Schemas.Validate("critique.schema.json", approve));
        Assert.Empty(Schemas.Validate("review.schema.json", Review("approve", null)));
        Assert.Empty(Schemas.Validate("review.schema.json", Review("approve", Brief)));
    }

    [Theory]
    [InlineData(19)]
    [InlineData(301)]
    public void A_brief_is_between_20_and_300_characters(int length)
    {
        Assert.NotEmpty(Schemas.Validate("critique.schema.json", Critique("changes", new string('x', length))));
        Assert.NotEmpty(Schemas.Validate("review.schema.json", Review("changes", new string('x', length))));
        Assert.Empty(Schemas.Validate("critique.schema.json", Critique("changes", new string('x', HumanBrief.Max))));
    }

    [Fact]
    public void A_developer_question_needs_a_brief_and_finished_work_does_not()
    {
        JsonObject Output() => new()
        {
            ["title"] = "Add a filter",
            ["summary"] = "s",
            ["about"] = "Tells whether the service is up.",
            ["behavior"] = new JsonArray(new JsonObject { ["change"] = "new", ["text"] = "GET /health answers 200." }),
            ["tests"] = new JsonArray(),
            ["injection_suspected"] = false,
        };
        var question = Output();
        question["escalation"] = Escalation();

        Assert.Empty(Schemas.Validate("development.schema.json", Output()));
        Assert.NotEmpty(Schemas.Validate("development.schema.json", question));
        question["brief"] = Brief;
        Assert.Empty(Schemas.Validate("development.schema.json", question));
    }

    [Fact]
    public void A_plan_or_triage_escalation_needs_a_brief()
    {
        var plan = new JsonObject { ["escalation"] = Escalation(), ["injection_suspected"] = false };
        Assert.NotEmpty(Schemas.Validate("plan.schema.json", plan));
        plan["brief"] = Brief;
        Assert.Empty(Schemas.Validate("plan.schema.json", plan));

        var triage = JsonNode.Parse("""{"decision":"escalate","injection_suspected":false}""")!.AsObject();
        triage["escalation"] = Escalation();
        var withoutBrief = Schemas.Validate("triage.schema.json", triage);
        triage["brief"] = Brief;
        var withBrief = Schemas.Validate("triage.schema.json", triage);
        Assert.True(withoutBrief.Count > withBrief.Count, "a triage escalation without a brief has one more error than with one");
        Assert.Contains(withoutBrief, e => e.Contains("brief", StringComparison.Ordinal));
        Assert.DoesNotContain(withBrief, e => e.Contains("brief", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_schema_whose_output_can_go_to_a_human_has_the_same_brief()
    {
        // ADR-052 and AGENTS.md rule 4: the outputs that send an issue to needs-human, and the limit the code shows
        foreach (var name in Directory.GetFiles(Paths.Schemas, "*.schema.json").Select(Path.GetFileName))
        {
            var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(Paths.Schemas, name!)))!.AsObject();
            var props = schema["properties"] as JsonObject;
            var asks = props is not null && (props.ContainsKey("escalation") || props.ContainsKey("open_questions") || props["verdict"] is JsonObject);
            if (!asks || name == "escalation.schema.json")
            {
                continue;
            }

            var brief = Assert.IsType<JsonObject>(props!["brief"]);
            Assert.Equal(HumanBrief.Max, brief["maxLength"]!.GetValue<int>());
            Assert.Contains("ADR-052", brief["description"]!.GetValue<string>(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_event_s_summary_is_bounded_like_the_code_that_writes_it()
    {
        var e = JsonNode.Parse("""{"ts":"2026-12-15T10:00:00+00:00","repo":"o/shop","issue":4,"stage":"spec_critic","actor":"spec_critic","outcome":"escalate"}""")!.AsObject();
        e["summary"] = new string('x', HumanBrief.Stored);
        Assert.Empty(Schemas.Validate("event.schema.json", e));
        e["summary"] = new string('x', HumanBrief.Stored + 1);
        Assert.NotEmpty(Schemas.Validate("event.schema.json", e));
    }
}

public sealed class HumanBriefPromptTests
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly ModelsConfig Models = ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml"));

    private static string Prompt(string file) => File.ReadAllText(Path.Combine(Paths.Prompts, file));

    [Fact]
    public void The_common_rules_ask_for_a_brief_whenever_the_work_goes_to_a_human()
    {
        var text = Prompt("_common.md");

        Assert.Contains("also give `brief` (ADR-052)", text, StringComparison.Ordinal);
        Assert.Contains("at most 300 characters", text, StringComparison.Ordinal);
        Assert.Contains("two or three", text, StringComparison.Ordinal);
        Assert.Contains("name the\n  choice itself", text.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public void Every_role_whose_schema_has_a_brief_names_it_in_its_prompt()
    {
        foreach (var (name, role) in Models.Roles)
        {
            var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(Paths.Schemas, role.Schema!)))!;
            if (schema["properties"]?["brief"] is null)
            {
                continue;
            }

            Assert.True(Prompt(role.Prompt).Contains("`brief`", StringComparison.Ordinal), $"{role.Prompt} ({name}) doesn't name `brief`");
        }
    }

    [Theory]
    [InlineData("spec-critic.md")]
    [InlineData("reviewer.md")]
    public void The_critic_and_the_reviewer_say_what_a_brief_on_changes_holds(string file)
    {
        var text = Prompt(file).ReplaceLineEndings(" ");

        Assert.Contains("With `changes`", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("the loop's last", text, StringComparison.Ordinal);
        Assert.Contains("at most 300 characters", text, StringComparison.Ordinal);
    }
}

public sealed class HumanBriefTests
{
    private static JsonObject O(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void The_output_s_own_brief_comes_first()
    {
        var output = O("""{"brief":"  Keep or drop the filter?  ","escalation":{"question":"Other question?"}}""");
        Assert.Equal("Keep or drop the filter?", HumanBrief.Of(output));
    }

    [Fact]
    public void Without_a_brief_the_question_stands_in()
    {
        Assert.Equal("It asks: Postgres or SQLite?", HumanBrief.Of(O("""{"escalation":{"question":"Postgres or SQLite?"}}""")));
        Assert.Equal("It asks: Which source?", HumanBrief.Of(O("""{"open_questions":[{"question":"Which source?"}]}""")));
        Assert.Equal("It asks: q?", HumanBrief.Of(O("""{"brief":"   ","escalation":{"question":"q?"}}""")));
    }

    [Fact]
    public void An_output_with_neither_has_no_brief()
    {
        Assert.Null(HumanBrief.Of(null));
        Assert.Null(HumanBrief.Of(O("""{"verdict":"changes"}""")));
        Assert.Null(HumanBrief.Of(O("""{"open_questions":[]}""")));
        Assert.Null(HumanBrief.Of(O("""{"brief":7}""")));
    }

    [Fact]
    public void A_brief_is_masked_on_one_line_and_cut()
    {
        var brief = HumanBrief.Of(O("""{"brief":"Use token ghp_abcdefghijklmnopqrstuvwxyz0123\nor\u0007not."}"""))!;
        Assert.DoesNotContain("ghp_abcdefghijklmnopqrstuvwxyz0123", brief, StringComparison.Ordinal);
        Assert.DoesNotContain(brief, char.IsControl);

        var cut = HumanBrief.Of(new JsonObject { ["brief"] = new string('a', 2000) })!;
        Assert.Equal(HumanBrief.Max, cut.Length);
        Assert.EndsWith("…", cut, StringComparison.Ordinal);
    }

    [Fact]
    public void An_escalation_without_a_brief_or_question_points_at_the_comment()
    {
        var text = HumanBrief.Escalated("spec_critic", null);
        Assert.Contains("spec critic", text, StringComparison.Ordinal);
        Assert.Contains("last comment", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Rounds_out_says_where_the_loop_stopped_then_the_stage_s_brief()
    {
        var text = HumanBrief.RoundsOut("spec_critic", "changes", 3, 3, "spec_rounds", O("""{"brief":"AC2 still has no limit. Decide the timeout."}"""));
        Assert.StartsWith("The spec critic still asks for changes after round 3 of 3 (budgets.yml loops.spec_rounds)", text, StringComparison.Ordinal);
        Assert.EndsWith("AC2 still has no limit. Decide the timeout.", text, StringComparison.Ordinal);

        var bare = HumanBrief.RoundsOut("reviewer", "changes", 3, 3, "review_rounds", null);
        Assert.Contains("Its last comment lists what remains", bare, StringComparison.Ordinal);
        Assert.True(HumanBrief.RoundsOut("x", "changes", 1, 1, "b", new JsonObject { ["brief"] = new string('b', 300) }).Length <= HumanBrief.Stored);
    }

    [Fact]
    public void The_factory_s_own_sentences_say_why_and_what_to_decide()
    {
        Assert.All(
            [HumanBrief.NoOutput("refiner"), HumanBrief.OverBudget("developer", 15.5, 15), HumanBrief.OverBudget("developer"),
             HumanBrief.Injection(), HumanBrief.ChecksFailed("make check failed"), HumanBrief.CantMerge(5, "a conflict")],
            s =>
            {
                Assert.Contains("/answer", s, StringComparison.Ordinal);
                Assert.Contains("/reject", s, StringComparison.Ordinal);
                Assert.True(s.Length <= HumanBrief.Stored);
            });
        Assert.Contains("$15.50", HumanBrief.OverBudget("developer", 15.5, 15), StringComparison.Ordinal);
        Assert.Contains("PR #5", HumanBrief.CantMerge(5, "a conflict"), StringComparison.Ordinal);
        Assert.Contains("Its PR", HumanBrief.CantMerge(null, null), StringComparison.Ordinal);
    }


    // job-radar #16, verbatim from the executor
    internal const string Issue16Error =
        "no valid output after 2 attempts: : properties: Some properties did not match the required schema: [\"open_questions\"]; "
        + "/open_questions: items: Some items do not match the required schema; failing indexes: [0]; "
        + "/open_questions/0: required: Required properties [\"why_it_matters\",\"non_critical\"] are not present; "
        + "/open_questions/0: properties: Some properties did not match the required schema: [\"recommended\"]; "
        + "/open_questions/0/recommended: type: Value is \"string\" but should be \"integer\"";

    [Theory]
    [InlineData(Issue16Error, "open_questions[0] lacked why_it_matters, non_critical; open_questions[0].recommended was a string, not an integer")]
    [InlineData("no valid output after 2 attempts: : properties: Some properties did not match the required schema: [\"title\"]; /title: maxLength: Value should be at most 72 characters",
        "title was over 72 characters")]
    [InlineData("no valid output after 2 attempts: the answer contains no JSON object", "the answer contains no JSON object")]
    [InlineData("no valid output: /assumptions: maxItems: Value should have at most 10 items", "assumptions had more than 10 items")]
    [InlineData("no valid output: : required: Required properties [\"verdict\"] are not present", "the answer lacked verdict")]
    public void A_no_output_error_reads_as_field_and_what_was_wrong(string error, string expected) =>
        Assert.Equal(expected, HumanBrief.Cause(error));

    [Fact]
    public void A_no_output_brief_names_the_cause_and_says_it_is_no_question()
    {
        var text = HumanBrief.NoOutput("refiner", Issue16Error);
        Assert.StartsWith("The refiner's answer broke its format on every attempt (open_questions[0] lacked why_it_matters", text, StringComparison.Ordinal);
        Assert.Contains("not a question for you", text, StringComparison.Ordinal);
        Assert.Contains("/answer run it again", text, StringComparison.Ordinal);
        Assert.True(text.Length <= HumanBrief.Stored);
        Assert.Null(HumanBrief.Cause(null));
        Assert.Contains("gave no answer the factory could use", HumanBrief.NoOutput("refiner"), StringComparison.Ordinal);
        Assert.True(HumanBrief.NoOutput("refiner", "no valid output: " + new string('x', 5000) + " ghp_abcdefghijklmnopqrstuvwxyz0123").Length <= HumanBrief.Stored);
        Assert.DoesNotContain("ghp_abcdefghijklmnopqrstuvwxyz0123", HumanBrief.NoOutput("refiner", "no valid output: ghp_abcdefghijklmnopqrstuvwxyz0123"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_long_check_reason_is_cut_inside_the_sentence()
    {
        var text = HumanBrief.ChecksFailed(new string('r', 2000) + " ghp_abcdefghijklmnopqrstuvwxyz0123");
        Assert.Contains(new string('r', HumanBrief.ReasonMax - 1) + "…", text, StringComparison.Ordinal);
        Assert.Contains("nothing was pushed", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_", text, StringComparison.Ordinal);
    }
}

public sealed class HumanBriefDecisionTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-brief-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private EventLog Events => new(Path.Combine(_tmp, "events.jsonl"));

    private IssueStage Stage(IGh? gh = null) =>
        new(Rules, new LoopsConfig { SpecRounds = 3, PlanRounds = 2, ReviewRounds = 3 }, gh ?? new PostedCommentTests.Gh(), Events);

    private const string Brief = "AC2 still has no limit. Decide the timeout: 5 s or 30 s.";

    private static StageResult Critique(string verdict, string? brief = Brief)
    {
        var output = SpecCriticTests.Critique(verdict);
        output.Remove("brief");
        if (brief is not null)
        {
            output["brief"] = brief;
        }

        return new(verdict == "escalate" ? StageOutcome.Escalate : StageOutcome.Done, output, 1, null, null, "t");
    }

    private void Round() => Events.Append(new StageEvent
    {
        Ts = DateTimeOffset.UtcNow,
        Repo = "o/shop",
        Issue = 7,
        Stage = "spec_critic",
        Actor = "spec_critic",
        Outcome = "changes",
        FromStatus = "critique",
        ToStatus = "refining",
    });

    [Fact]
    public void An_escalation_carries_the_stage_s_brief()
    {
        var d = Stage().Decide("o/shop", 7, "critique", "spec_critic", Critique("escalate"));
        Assert.Equal(("needs-human", Brief), (d.To, d.Summary));
    }

    [Fact]
    public void An_escalation_without_a_brief_carries_its_question()
    {
        var d = Stage().Decide("o/shop", 7, "critique", "spec_critic", Critique("escalate", brief: null));
        Assert.Equal("It asks: Store salaries?", d.Summary);
    }

    [Fact]
    public void A_move_that_stays_with_the_factory_has_no_summary()
    {
        Assert.Null(Stage().Decide("o/shop", 7, "critique", "spec_critic", Critique("changes")).Summary);
        Assert.Null(Stage().Decide("o/shop", 7, "critique", "spec_critic", Critique("approve", brief: null)).Summary);
    }

    [Fact]
    public void A_plan_approved_without_a_brief_waits_for_daniel_s_approve()
    {
        var d = Stage().Decide("o/shop", 7, "plan-review", "plan_critic", Critique("approve", brief: null));

        Assert.Equal("needs-human", d.To);
        Assert.False(string.IsNullOrEmpty(d.Summary));
        Assert.DoesNotContain("asked a question it can't settle alone", d.Summary, StringComparison.Ordinal);
        Assert.Contains("/approve", d.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void A_plan_approved_with_a_brief_carries_that_brief()
    {
        var d = Stage().Decide("o/shop", 7, "plan-review", "plan_critic", Critique("approve", "  The plan is sound.\nApprove it.  "));

        Assert.Equal(HumanBrief.Clean("  The plan is sound.\nApprove it.  ", HumanBrief.Max), d.Summary);
    }

    [Fact]
    public void A_design_done_without_a_brief_waits_for_daniel_s_approve()
    {
        var output = new JsonObject { ["summary"] = "Two screens drawn.", ["injection_suspected"] = false };
        var d = Stage().Decide("o/shop", 7, "design", "ux_designer", new StageResult(StageOutcome.Done, output, 1, null, null, "t"));

        Assert.Equal("needs-human", d.To);
        Assert.Contains("/approve", d.Summary, StringComparison.Ordinal);
        Assert.NotEqual(HumanBrief.Escalated("ux_designer", output), d.Summary);
        Assert.DoesNotContain("asked a question it can't settle alone", d.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void A_plan_critic_escalation_without_a_brief_still_carries_its_question()
    {
        var d = Stage().Decide("o/shop", 7, "plan-review", "plan_critic", Critique("escalate", brief: null));

        Assert.Equal(("needs-human", "It asks: Store salaries?"), (d.To, d.Summary));
    }

    [Fact]
    public void The_round_past_the_limit_says_so_with_the_last_verdict_s_brief()
    {
        Round();
        Round();

        var d = Stage().Decide("o/shop", 7, "critique", "spec_critic", Critique("changes"));

        Assert.Equal("needs-human", d.To);
        Assert.Contains("round 3 of 3 (budgets.yml loops.spec_rounds)", d.Summary, StringComparison.Ordinal);
        Assert.EndsWith(Brief, d.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Stops_with_no_model_answer_carry_the_factory_s_sentence()
    {
        Assert.Equal(HumanBrief.NoOutput("refiner"), Stage().NoOutput("refining", "refiner").Summary);
        Assert.Equal(HumanBrief.NoOutput("refiner", HumanBriefTests.Issue16Error), Stage().NoOutput("refining", "refiner", HumanBriefTests.Issue16Error).Summary);
        Assert.Equal(HumanBrief.OverBudget("developer", 16, 15), Stage().OverBudget("in-dev", 16, 15, "developer").Summary);
        Assert.Equal(HumanBrief.Injection(), Stage().Stopped("refining", "the gate said so").Summary);
        Assert.Null(Stage().NoOutput("needs-human", "refiner").Summary);   // no move, nothing to say
    }

    [Fact]
    public async Task The_move_to_needs_human_records_the_summary_masked_in_its_event()
    {
        var gh = new PostedCommentTests.Gh(TicketBudgetTests.IssueStageTestsJson("critique"));
        var stage = Stage(gh);
        var decision = stage.Decide("o/shop", 7, "critique", "spec_critic",
            Critique("escalate", "Paste ghp_abcdefghijklmnopqrstuvwxyz0123 into config?\nDecide yes or no."));

        await stage.ApplyAsync("o/shop", 7, "spec_critic", "critique", decision, "comment", CancellationToken.None);

        var e = Assert.Single(new EventReader(Events.Path).All());
        var summary = e["summary"]!.GetValue<string>();
        Assert.Equal("needs-human", e["to_status"]!.GetValue<string>());
        Assert.DoesNotContain("ghp_abcdefghijklmnopqrstuvwxyz0123", summary, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', summary);
        Assert.EndsWith("Decide yes or no.", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_move_without_a_summary_records_none()
    {
        var gh = new PostedCommentTests.Gh(TicketBudgetTests.IssueStageTestsJson("critique"));
        var stage = Stage(gh);

        await stage.ApplyAsync("o/shop", 7, "spec_critic", "critique", stage.Decide("o/shop", 7, "critique", "spec_critic", Critique("changes")), "c", CancellationToken.None);

        Assert.False(Assert.Single(new EventReader(Events.Path).All()).ContainsKey("summary"));
    }
}

public sealed class WaitSummaryTests
{
    private const string Repo = "o/shop";
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static JsonObject Move(int issue, string stage, string outcome, string from, string to = "needs-human", string? summary = null, string? reason = null)
    {
        var e = new JsonObject
        {
            ["ts"] = Now.AddMinutes(-5).ToString("o"),
            ["repo"] = Repo,
            ["issue"] = issue,
            ["stage"] = stage,
            ["actor"] = stage,
            ["outcome"] = outcome,
            ["from_status"] = from,
            ["to_status"] = to,
        };
        if (summary is not null)
        {
            e["summary"] = summary;
        }

        if (reason is not null)
        {
            e["reason"] = reason;
        }

        return e;
    }

    private static DashboardView Build(IReadOnlyList<StatusIssue> issues, IReadOnlyList<JsonObject> events, IReadOnlyList<OpenPr>? prs = null,
        IReadOnlyList<StatusIssue>? closed = null) =>
        Dashboard.Build(new DashboardInput
        {
            Repo = Repo,
            Now = Now,
            Issues = issues,
            Events = events,
            Prs = prs ?? [],
            Closed = closed ?? [],
            PlanDependencies = issues.ToDictionary(i => i.Number, _ => (IReadOnlyList<int>)[.. (closed ?? []).Select(c => c.Number)]),
            Limits = new DashboardLimits(300, 3, 15, 150),
        });

    private static StatusIssue I(int n, string status, string title = "a ticket", params string[] more) => new(n, title, [$"status:{status}", .. more]);

    private static WaitItem Only(IReadOnlyList<StatusIssue> issues, params JsonObject[] events) => Assert.Single(Build(issues, events).WaitsForYou);

    [Fact]
    public void The_summary_the_move_recorded_is_shown()
    {
        var wait = Only([I(11, "needs-human")], Move(11, "spec_critic", "escalate", "critique", summary: "Keep the salary filter or drop it? The spec can't go on without it."));
        Assert.Equal("Keep the salary filter or drop it? The spec can't go on without it.", wait.Summary);
    }

    [Fact]
    public void A_recorded_summary_is_masked_on_one_line_cut_and_left_as_text()
    {
        var wait = Only([I(11, "needs-human")],
            Move(11, "reviewer", "escalate", "in-review", summary: "<img src=x onerror=alert(1)> ghp_abcdefghijklmnopqrstuvwxyz0123\n" + new string('z', 2000)));
        Assert.StartsWith("<img src=x onerror=alert(1)>", wait.Summary, StringComparison.Ordinal);   // the page puts it in as text
        Assert.DoesNotContain("ghp_abcdefghijklmnopqrstuvwxyz0123", wait.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain(wait.Summary, char.IsControl);
        Assert.Equal(Dashboard.SummaryMax, wait.Summary.Length);
    }

    [Fact]
    public void An_escalation_recorded_before_ADR_051_points_at_the_question()
    {
        var wait = Only([I(11, "needs-human")], Move(11, "spec_critic", "escalate", "critique"));
        Assert.Equal(HumanBrief.Escalated("spec_critic", null), wait.Summary);
    }

    [Fact]
    public void An_old_escalation_flagged_over_budget_says_the_rounds_ran_out()
    {
        var wait = Only([I(10, "needs-human", "t", IssueStage.BudgetLabel)], Move(10, "spec_critic", "escalate", "critique"));
        Assert.Contains("rounds ran out", wait.Summary, StringComparison.Ordinal);
        Assert.StartsWith("The spec critic", wait.Summary, StringComparison.Ordinal);
    }

    private static JsonObject Run(int issue, string stage, string outcome)
    {
        var e = Move(issue, stage, outcome, "x");
        e.Remove("from_status");
        e.Remove("to_status");
        e["model"] = "m/x";
        return e;
    }

    [Fact]
    public void A_run_that_ended_done_before_the_escalate_move_means_the_rounds_ran_out_whatever_the_labels()
    {
        // job-radar #11: the reviewer's run ended done (a changes verdict), and the loop's limit made the move
        var wait = Only([I(11, "needs-human")], Run(11, "reviewer", "done"), Move(11, "reviewer", "escalate", "in-review"));
        Assert.StartsWith("The reviewer still asked for changes when its rounds ran out", wait.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_that_asked_a_question_is_an_escalation_even_with_a_budget_flag_left_from_before()
    {
        var wait = Only([I(11, "needs-human", "t", IssueStage.BudgetLabel)],
            Run(11, "reviewer", "done"), Run(11, "reviewer", "escalate"), Move(11, "reviewer", "escalate", "in-review"));
        Assert.Equal(HumanBrief.Escalated("reviewer", null), wait.Summary);
    }

    [Fact]
    public void Another_stage_s_run_doesn_t_decide_it()
    {
        var wait = Only([I(11, "needs-human")], Run(11, "developer", "done"), Move(11, "reviewer", "escalate", "in-review"));
        Assert.Equal(HumanBrief.Escalated("reviewer", null), wait.Summary);
    }

    [Theory]
    [InlineData("refiner", IssueStage.NoOutputOutcome, "refining", "gave no answer the factory could use")]
    [InlineData("developer", Spend.TicketOutcome, "in-dev", "per_ticket_usd")]
    [InlineData("refiner", IssueStage.InjectionOutcome, "refining", "injection gate")]
    [InlineData("developer", DevelopmentRun.ChecksFailed, "in-dev", "failed the factory's checks")]
    [InlineData("merge_gate", DevelopmentRun.ChecksFailed, "in-review", "can't merge")]
    [InlineData("merge_gate", "not_mergeable", "in-review", "can't merge")]
    [InlineData("deployer", "rollback_failed", "merged", "sent it to you (rollback failed)")]
    public void A_move_without_a_summary_gets_the_factory_s_sentence_for_its_outcome(string stage, string outcome, string from, string expected)
    {
        var wait = Only([I(4, "needs-human")], Move(4, stage, outcome, from, reason: "a conflict with main"));
        Assert.Contains(expected, wait.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void A_no_output_wait_names_the_run_s_error_even_when_an_older_summary_was_recorded()
    {
        var run = Run(16, "refiner", "needs_human");
        run["error"] = HumanBriefTests.Issue16Error;
        var wait = Only([I(16, "needs-human")], run,
            Move(16, "refiner", IssueStage.NoOutputOutcome, "refining", summary: HumanBrief.NoOutput("refiner")));
        Assert.Equal(HumanBrief.NoOutput("refiner", HumanBriefTests.Issue16Error), wait.Summary);

        // another stage's error doesn't count
        var other = Run(16, "developer", "needs_human");
        other["error"] = HumanBriefTests.Issue16Error;
        Assert.Equal(HumanBrief.NoOutput("refiner"), Only([I(16, "needs-human")], other,
            Move(16, "refiner", IssueStage.NoOutputOutcome, "refining", summary: HumanBrief.NoOutput("refiner"))).Summary);
    }

    [Fact]
    public void A_pr_held_by_review_rounds_running_out_says_so()
    {
        var wait = Only([I(5, "ready-to-merge", "t", "attention:needs-human")],
            Move(5, "reviewer", IssueStage.RoundsOutOutcome, "in-review", to: "ready-to-merge", summary: "The reviewer's last round found no blocker. Merge the PR if you are fine with it."));
        Assert.Equal("The reviewer's last round found no blocker. Merge the PR if you are fine with it.", wait.Summary);
        Assert.Equal("the review rounds ran out without a blocker", wait.Why);
    }

    [Fact]
    public void The_merge_gate_s_reason_is_quoted_with_the_pr()
    {
        var view = Build([I(4, "needs-human")], [Move(4, "merge_gate", "not_mergeable", "in-review", reason: "a conflict with main")],
            prs: [new OpenPr(9, "factory/4-x")]);
        Assert.Equal(HumanBrief.CantMerge(9, "a conflict with main"), Assert.Single(view.WaitsForYou).Summary);
    }

    [Fact]
    public void Needs_human_with_no_recorded_move_says_the_factory_doesn_t_know_why()
    {
        Assert.Contains("recorded no move", Only([I(4, "needs-human")]).Summary, StringComparison.Ordinal);
        // a later move out of needs-human doesn't count as the reason it is there now
        Assert.Contains("recorded no move", Only([I(4, "needs-human")], Move(4, "human", "answer", "needs-human", "refining", summary: "old")).Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void A_plan_says_what_approving_does()
    {
        var wait = Only([I(2, "needs-human", "Plan for job-radar")]);
        Assert.Equal("plan", wait.Kind);
        Assert.Contains("/approve", wait.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void An_approved_review_and_a_held_merge_say_whose_merge_it_is()
    {
        var approved = Build([I(5, "in-review")],
            [new JsonObject { ["ts"] = Now.ToString("o"), ["repo"] = Repo, ["issue"] = 5, ["stage"] = "reviewer", ["actor"] = "reviewer", ["outcome"] = Tick.Approved, ["pr"] = 8 }]);
        Assert.StartsWith("The reviewer approved PR #8", Assert.Single(approved.WaitsForYou).Summary, StringComparison.Ordinal);

        var held = Build([I(6, "ready-to-merge", "t", "attention:needs-human")],
            [new JsonObject { ["ts"] = Now.ToString("o"), ["repo"] = Repo, ["issue"] = 6, ["stage"] = "merge_gate", ["actor"] = "system", ["outcome"] = "held", ["reason"] = "high risk: it touches auth", ["pr"] = 3 }]);
        var summary = Assert.Single(held.WaitsForYou).Summary;
        Assert.Contains("held PR #3 for you", summary, StringComparison.Ordinal);
        Assert.Contains("high risk: it touches auth", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void A_closed_issue_left_in_flight_says_what_to_set()
    {
        var view = Build([I(8, "planned")], [], closed: [I(7, "in-review")]);
        var summary = Assert.Single(view.WaitsForYou).Summary;
        Assert.Contains("#8", summary, StringComparison.Ordinal);
        Assert.Contains("status:in-review", summary, StringComparison.Ordinal);
        Assert.Contains("set status:merged", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_wait_has_a_summary()
    {
        var view = Build(
            [I(1, "needs-human"), I(2, "needs-human", "Plan for x"), I(3, "ready-to-merge", "t", "attention:needs-human")],
            [Move(1, "refiner", "no_output", "refining")],
            closed: [I(4, "in-dev")]);
        Assert.Equal(4, view.WaitsForYou.Count);
        Assert.All(view.WaitsForYou, w => Assert.InRange(w.Summary.Length, 40, Dashboard.SummaryMax));
    }
}

public sealed class BriefMarkdownTests
{
    private const string Brief = "AC2 has no limit. Decide the timeout.";

    [Fact]
    public void A_critique_s_brief_comes_right_under_its_heading()
    {
        var output = SpecCriticTests.Critique("changes");
        output["brief"] = Brief;
        var lines = OutputMarkdown.Render("spec_critic", output, null).ReplaceLineEndings("\n").Split('\n');

        Assert.Equal("## Critique: changes requested", lines[0]);
        Assert.Equal($"> **In short:** {Brief}", lines[2]);
    }

    [Fact]
    public void A_review_keeps_its_verdict_as_the_first_line_and_the_brief_follows()
    {
        var output = new JsonObject
        {
            ["verdict"] = "changes",
            ["summary"] = "s",
            ["brief"] = "One line\nand another.",
            ["acceptance_check"] = new JsonArray(),
            ["standards_findings"] = new JsonArray(),
            ["spec_findings"] = new JsonArray(),
            ["injection_suspected"] = false,
        };
        var lines = OutputMarkdown.Render("reviewer", output, null).ReplaceLineEndings("\n").Split('\n');

        Assert.Equal("## Review: changes requested", lines[0]);
        Assert.Equal("> **In short:** One line and another.", lines[2]);
    }

    [Fact]
    public void A_developer_s_question_and_a_spec_s_open_questions_carry_the_brief()
    {
        var question = JsonNode.Parse("""{"escalation":{"question":"Postgres?","options":["a","b"],"recommended":1,"why_it_matters":"w","non_critical":false},"injection_suspected":false}""")!.AsObject();
        question["brief"] = Brief;
        Assert.Contains($"> **In short:** {Brief}", OutputMarkdown.Render("developer", question, null), StringComparison.Ordinal);
    }

    [Fact]
    public void An_output_without_a_brief_renders_as_before()
    {
        Assert.DoesNotContain("In short", OutputMarkdown.Render("spec_critic", SpecCriticTests.Critique("approve"), null), StringComparison.Ordinal);
    }
}
