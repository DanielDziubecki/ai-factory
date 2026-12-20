using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Xunit;

namespace Factory.Core.Tests;

// Tests for the spec critic on an issue: its verdict decides the move, the refine ↔ critique loop
// stops at budgets.yml loops.spec_rounds, and its critique is shown on the issue. No GitHub, no model.

public sealed class SpecCriticTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-spec-critic-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private EventLog Events => new(Path.Combine(_tmp, "events.jsonl"));

    private IssueStage Stage(IGh? gh = null, int specRounds = 3) =>
        new(Rules, new LoopsConfig { SpecRounds = specRounds, PlanRounds = 2, ReviewRounds = 3 }, gh ?? new Gh(), Events);

    private sealed class Gh : IGh
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public List<string?> Stdins { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add(args);
            Stdins.Add(stdin);
            var view = args[1] == "view"
                ? """{"title":"t","body":"b","state":"OPEN","labels":[{"name":"status:critique"}],"comments":[]}"""
                : "";
            return Task.FromResult(new AgentResult(0, view, "", false, TimeSpan.Zero));
        }
    }

    private const string Escalation =
        """
        "escalation": {"question": "Store salaries?", "options": ["Yes", "No"], "recommended": 2, "why_it_matters": "Personal data.", "non_critical": false},
        """;

    internal static JsonObject Critique(string verdict, bool injection = false) => JsonNode.Parse($$"""
        {
          "verdict": "{{verdict}}",
          "findings": [
            {"severity": "minor", "issue": "AC2 says 'fast'", "suggestion": "Name a limit"},
            {"severity": "blocker", "issue": "No test covers AC1 | AC3", "suggestion": "Add an integration test"},
            {"severity": "major", "issue": "Migrations are missing from affected_areas", "suggestion": "Add src/Db/Migrations"}
          ],
          "risk_raise": "medium",
          {{(verdict == "escalate" ? Escalation : "")}}
          {{(verdict is "changes" or "escalate" ? "\"brief\": \"No test covers AC1 and the migrations are missing. Decide whether salaries may be stored.\"," : "")}}
          "injection_suspected": {{(injection ? "true" : "false")}}
        }
        """)!.AsObject();

    private static StageResult Result(string verdict, bool injection = false) =>
        new(verdict == "escalate" ? StageOutcome.Escalate : StageOutcome.Done, Critique(verdict, injection), 1, null, null, "t");

    [Fact]
    public void A_verdict_records_what_it_found_for_the_judge()
    {
        // ADR-103: counts per severity, most severe first, then the worst finding
        var d = Stage().Decide("o/shop", 7, "critique", "spec_critic", Result("changes"));
        Assert.Equal("1 blocker, 1 major, 1 minor; blocker: No test covers AC1 | AC3", d.Verdict);

        Assert.Null(HumanBrief.Findings(JsonNode.Parse("""{"verdict": "approve", "findings": []}""")!.AsObject()));
        Assert.Null(HumanBrief.Findings(null));
    }

    private void Moved(string from, string to, int issue = 7, string repo = "o/shop") => Events.Append(new StageEvent
    {
        Ts = DateTimeOffset.UtcNow,
        Repo = repo,
        Issue = issue,
        Stage = "test",
        Actor = "test",
        Outcome = "test",
        FromStatus = from,
        ToStatus = to,
    });

    private void Round()
    {
        Moved("critique", "refining");
        Moved("refining", "critique");
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("changes")]
    [InlineData("escalate")]
    public void The_fixtures_are_valid_critiques(string verdict) =>
        Assert.Empty(new SchemaValidator(Paths.Schemas).Validate("critique.schema.json", Critique(verdict)));

    [Theory]
    [InlineData("approve", false, "approve")]
    [InlineData("changes", false, "changes")]
    [InlineData("escalate", false, "escalate")]
    [InlineData("approve", true, "approve")]       // the model's own flag is a warning only (ADR-024)
    public void A_critic_moves_on_its_verdict(string verdict, bool injection, string on) =>
        Assert.Equal(on, IssueStage.On(Result(verdict, injection)));

    [Theory]
    [InlineData("approve", "ready")]
    [InlineData("changes", "refining")]
    [InlineData("escalate", "needs-human")]
    public void The_verdict_moves_the_way_transitions_yml_says(string verdict, string to)
    {
        var d = Stage().Decide("o/shop", 7, "critique", "spec_critic", Result(verdict));

        Assert.Equal(to, d.To);
        Assert.Equal(verdict, d.On);
        Assert.Empty(d.Flags);
        Assert.Null(d.Note);
    }

    [Fact]
    public void An_unknown_verdict_moves_nothing()
    {
        var result = new StageResult(StageOutcome.Done, new JsonObject { ["verdict"] = "lgtm", ["injection_suspected"] = false }, 1, null, null, "t");

        var d = Stage().Decide("o/shop", 7, "critique", "spec_critic", result);

        Assert.Null(d.To);
        Assert.DoesNotContain("lgtm", d.Reason, StringComparison.Ordinal);   // model text is never echoed
    }

    [Fact]
    public void The_only_bounded_spec_move_is_critique_asking_for_changes()
    {
        Assert.Equal("spec_rounds", Rules.BoundOf(new Transition("critique", "refining", "spec_critic", "changes")));
        Assert.Equal("review_rounds", Rules.BoundOf(new Transition("in-review", "in-dev", "reviewer", "changes")));
        Assert.Null(Rules.BoundOf(new Transition("refining", "critique", "refiner", "done")));
        Assert.Null(Rules.BoundOf(new Transition("needs-human", "refining", "human", "answer")));
    }

    [Theory]
    [InlineData(0, "refining")]
    [InlineData(1, "refining")]
    [InlineData(2, "needs-human")]     // the third critique still asking for changes: a fourth refine is over budget
    [InlineData(5, "needs-human")]
    public void Changes_stop_at_spec_rounds(int earlierRounds, string to)
    {
        for (var i = 0; i < earlierRounds; i++)
        {
            Round();
        }

        var d = Stage().Decide("o/shop", 7, "critique", "spec_critic", Result("changes"));

        Assert.Equal(to, d.To);
        if (to == "needs-human")
        {
            Assert.Equal("escalate", d.On);
            Assert.Equal([IssueStage.BudgetLabel], d.Flags);
            Assert.Contains("spec_rounds", d.Reason, StringComparison.Ordinal);
            Assert.Contains("/answer", d.Note, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal("changes", d.On);
            Assert.Null(d.Note);
        }
    }

    [Fact]
    public void A_last_round_without_a_blocker_sends_the_spec_on_with_a_follow_up()
    {
        Round();
        Round();
        var noBlocker = Critique("changes");
        noBlocker["findings"]!.AsArray().RemoveAt(1);   // the blocker

        var d = Stage().Decide("o/shop", 7, "critique", "spec_critic", new(StageOutcome.Done, noBlocker, 1, null, null, "t"));

        Assert.Equal((IssueStage.RoundsOutOutcome, "ready"), (d.On, d.To));
        Assert.Empty(d.Flags);
        Assert.Equal(TransitionRules.SystemActor, d.Actor);
        Assert.Contains("goes on to development", d.Note, StringComparison.Ordinal);
        Assert.Contains("Migrations are missing", d.FollowUp, StringComparison.Ordinal);
        Assert.DoesNotContain("No test covers", d.FollowUp, StringComparison.Ordinal);
    }

    [Fact]
    public void A_blocker_or_an_unreadable_finding_still_stops_at_a_human()
    {
        Assert.True(IssueStage.HasBlocker(Critique("changes")));
        Assert.True(IssueStage.HasBlocker(null));
        Assert.True(IssueStage.HasBlocker(JsonNode.Parse("""{"findings":[{"issue":"no severity"}]}""")!.AsObject()));
        Assert.True(IssueStage.HasBlocker(JsonNode.Parse("""{"standards_findings":["loose"]}""")!.AsObject()));
        Assert.False(IssueStage.HasBlocker(JsonNode.Parse("""{"findings":[{"severity":"major"},{"severity":"minor"}],"spec_findings":[]}""")!.AsObject()));
    }

    [Fact]
    public void The_follow_up_lists_findings_and_unmet_criteria_masked_and_capped()
    {
        var findings = new JsonArray();
        for (var i = 0; i < 20; i++)
        {
            findings.Add(new JsonObject { ["severity"] = "major", ["file"] = "src/A.cs", ["issue"] = $"thing {i} ghp_abcdefghijklmnopqrstuvwxyz0123", ["suggestion"] = "fix it" });
        }

        var body = IssueStage.FollowUpBody("reviewer", 3, new JsonObject
        {
            ["standards_findings"] = findings,
            ["acceptance_check"] = new JsonArray(new JsonObject { ["id"] = "AC4", ["status"] = "not_met", ["evidence"] = "no surrogate test" }),
        });

        Assert.Contains("- **major** (`src/A.cs`): thing 0", body, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_abcdefghijklmnopqrstuvwxyz0123", body, StringComparison.Ordinal);
        Assert.DoesNotContain("thing 12", body, StringComparison.Ordinal);   // twelve at most
        Assert.Contains("round 3", body, StringComparison.Ordinal);
        Assert.Contains("(no finding was listed)", IssueStage.FollowUpBody("spec_critic", 3, new JsonObject()), StringComparison.Ordinal);
    }

    [Fact]
    public void A_no_output_retries_once_until_a_human_answers()
    {
        var stage = Stage();

        Assert.True(stage.RetryOnce("o/shop", 7, "refiner", "no valid output: /title: maxLength: Value should be at most 72 characters"));
        Assert.False(stage.RetryOnce("o/shop", 7, "refiner", "again"));
        Assert.True(stage.RetryOnce("o/shop", 7, "developer", "x"));   // another stage has its own retry
        Assert.True(stage.RetryOnce("o/shop", 8, "refiner", "x"));     // and another issue

        Moved("refining", "needs-human");
        Moved("needs-human", "refining");   // /answer
        Assert.True(stage.RetryOnce("o/shop", 7, "refiner", "x"));

        var retry = JsonNode.Parse(File.ReadAllLines(Events.Path).First())!.AsObject();
        Assert.Equal((IssueStage.NoOutputRetryOutcome, "system", "refiner"), (retry["outcome"]!.ToString(), retry["actor"]!.ToString(), retry["stage"]!.ToString()));
        Assert.Contains("title was over 72 characters", retry["summary"]!.ToString(), StringComparison.Ordinal);
        Assert.Null(retry["to_status"]);   // no move
    }

    [Fact]
    public void The_limit_comes_from_budgets_yml()
    {
        Assert.Equal("needs-human", Stage(specRounds: 1).Decide("o/shop", 7, "critique", "spec_critic", Result("changes")).To);
        Assert.Equal(3, IssueStageTests.Loops.Rounds("spec_rounds"));
    }

    [Fact]
    public void Approval_is_never_bounded()
    {
        Round();
        Round();
        Round();

        Assert.Equal("ready", Stage().Decide("o/shop", 7, "critique", "spec_critic", Result("approve")).To);
    }

    [Fact]
    public void A_human_answer_starts_the_count_again()
    {
        Round();
        Round();
        Moved("critique", "needs-human");
        Moved("needs-human", "refining");      // /answer
        Moved("refining", "critique");

        Assert.Equal("refining", Stage().Decide("o/shop", 7, "critique", "spec_critic", Result("changes")).To);
    }

    [Fact]
    public void Only_this_issues_rounds_count()
    {
        for (var i = 0; i < 3; i++)
        {
            Moved("critique", "refining", issue: 8);
            Moved("critique", "refining", repo: "o/other");
        }

        Assert.Equal("refining", Stage().Decide("o/shop", 7, "critique", "spec_critic", Result("changes")).To);
    }

    [Fact]
    public void The_models_own_injection_flag_moves_nothing()
    {
        var d = Stage(specRounds: 1).Decide("o/shop", 7, "critique", "spec_critic", Result("approve", injection: true));

        Assert.Equal("ready", d.To);       // the gate judged the input before the model ran (ADR-024)
        Assert.Empty(d.Flags);
    }

    [Fact]
    public async Task A_stopped_loop_says_so_and_is_flagged()
    {
        var gh = new Gh();
        Round();
        Round();
        var stage = Stage(gh);
        var d = stage.Decide("o/shop", 7, "critique", "spec_critic", Result("changes"));

        await stage.ApplyAsync("o/shop", 7, "spec_critic", "critique", d, "## Critique", CancellationToken.None);

        Assert.StartsWith("## Critique", gh.Stdins[1], StringComparison.Ordinal);
        Assert.Contains("stopped this loop", gh.Stdins[1], StringComparison.Ordinal);
        Assert.Equal(["--remove-label", "status:critique", "--add-label", "status:needs-human", "--add-label", "flag:budget-exceeded"], gh.Calls[2].Skip(5));
        Assert.Equal("critique", new EventReader(Events.Path).OriginOf("o/shop", 7));   // /answer goes back to refining
        Assert.True(Rules.Check("needs-human", "refining", "human", "answer", "critique").Allowed);
    }

    [Fact]
    public async Task No_move_posts_nothing()
    {
        var gh = new Gh();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Stage(gh).ApplyAsync("o/shop", 7, "spec_critic", "critique", new IssueDecision(null, null, "no", [], null), "## Critique", CancellationToken.None));

        Assert.Empty(gh.Calls);
        Assert.False(File.Exists(Events.Path));
    }

    [Fact]
    public void Moves_are_counted_since_the_last_human_exit()
    {
        var reader = new EventReader(Events.Path);
        Assert.Equal(0, reader.MovesSinceHuman("o/shop", 7, "critique", "refining"));

        Round();
        Moved("critique", "needs-human");
        Assert.Equal(1, reader.MovesSinceHuman("o/shop", 7, "critique", "refining"));   // escalating isn't answering

        Moved("needs-human", "refining");
        Round();
        Round();
        Assert.Equal(2, reader.MovesSinceHuman("o/shop", 7, "critique", "refining"));
    }
}

public sealed class LoopBoundTests
{
    private static readonly HashSet<string> Statuses = ["critique", "refining", "ready"];
    private static readonly HashSet<string> Actors = ["spec_critic"];

    private static TransitionRules Parse(string rows) => TransitionRules.Parse($"transitions:\n{rows}", Statuses, Actors);

    [Fact]
    public void Every_bound_in_transitions_yml_is_a_loop_in_budgets_yml()
    {
        var paths = FactoryPaths.Discover(AppContext.BaseDirectory);
        var rules = TransitionRules.Load(paths);

        Assert.Equal(["plan_rounds", "review_rounds", "spec_rounds"], rules.Bounds);
        Assert.All(rules.Bounds, b => Assert.True(IssueStageTests.Loops.Rounds(b) > 0));
    }

    [Fact]
    public void A_bound_is_read_from_its_row()
    {
        var rules = Parse("  - {from: critique, to: refining, by: spec_critic, on: changes, bound: spec_rounds}\n  - {from: critique, to: ready, by: spec_critic, on: approve}\n");

        Assert.Equal("spec_rounds", rules.BoundOf(new Transition("critique", "refining", "spec_critic", "changes")));
        Assert.Null(rules.BoundOf(new Transition("critique", "ready", "spec_critic", "approve")));
    }

    [Theory]
    [InlineData("  - {from: critique, to: refining, by: spec_critic, on: changes, bound: ''}\n")]
    [InlineData("  - {from: critique, to: refining, by: spec_critic, on: changes, bound: spec_rounds}\n  - {from: critique, to: refining, by: spec_critic, on: changes, bound: review_rounds}\n")]
    [InlineData("  - {from: critique, to: refining, by: spec_critic, on: changes, bounds: spec_rounds}\n")]   // a typo'd key fails, it doesn't unbind
    public void A_bad_bound_fails_loading(string rows) =>
        Assert.Throws<FormatException>(() => Parse(rows));

    [Fact]
    public void A_duplicate_row_without_the_bound_keeps_it()
    {
        var rules = Parse("  - {from: critique, to: refining, by: spec_critic, on: changes, bound: spec_rounds}\n  - {from: critique, to: refining, by: spec_critic, on: changes}\n");

        Assert.Equal("spec_rounds", rules.BoundOf(new Transition("critique", "refining", "spec_critic", "changes")));
    }

    [Theory]
    [InlineData("spec_round")]
    [InlineData("output_retries")]   // a retry count is not a round limit
    [InlineData("")]
    public void An_unknown_loop_fails_closed(string key) =>
        Assert.Throws<FormatException>(() => new LoopsConfig { SpecRounds = 3 }.Rounds(key));

    [Fact]
    public void A_loop_without_a_positive_limit_fails_closed()
    {
        Assert.Throws<FormatException>(() => new LoopsConfig().Rounds("spec_rounds"));
        Assert.Throws<FormatException>(() => new LoopsConfig { ReviewRounds = -1 }.Rounds("review_rounds"));
        Assert.Equal(2, BudgetsConfig.Parse("loops:\n  plan_rounds: 2\n").Loops.Rounds("plan_rounds"));
    }
}

public sealed class CritiqueMarkdownTests
{
    [Fact]
    public void Findings_are_shown_worst_first()
    {
        var md = OutputMarkdown.Render("spec_critic", SpecCriticTests.Critique("changes"), "trace1");

        Assert.StartsWith("## Critique: changes requested", md, StringComparison.Ordinal);
        var blocker = md.IndexOf("| blocker |", StringComparison.Ordinal);
        var major = md.IndexOf("| major |", StringComparison.Ordinal);
        var minor = md.IndexOf("| minor |", StringComparison.Ordinal);
        Assert.True(blocker > 0 && blocker < major && major < minor);
        Assert.Contains("No test covers AC1 / AC3", md, StringComparison.Ordinal);   // a pipe can't break the table
        Assert.Contains("**Risk raised to:** medium", md, StringComparison.Ordinal);
        Assert.DoesNotContain("Question", md, StringComparison.Ordinal);
        Assert.Contains("`spec_critic` stage, trace `trace1`", md, StringComparison.Ordinal);
    }

    [Fact]
    public void An_escalating_critique_keeps_its_findings_and_asks_the_question()
    {
        var md = OutputMarkdown.Render("spec_critic", SpecCriticTests.Critique("escalate"), null);

        Assert.StartsWith("## Critique: a human decides", md, StringComparison.Ordinal);
        Assert.Contains("| blocker |", md, StringComparison.Ordinal);
        Assert.Contains("## Question: Store salaries?", md, StringComparison.Ordinal);
        Assert.Contains("2. No **(recommended)**", md, StringComparison.Ordinal);
        Assert.Contains("`/answer <text>`", md, StringComparison.Ordinal);
    }

    [Fact]
    public void An_approval_without_findings_says_so()
    {
        var md = OutputMarkdown.Render("spec_critic", new JsonObject { ["verdict"] = "approve", ["findings"] = new JsonArray(), ["risk_raise"] = null, ["injection_suspected"] = false }, null);

        Assert.StartsWith("## Critique: approved", md, StringComparison.Ordinal);
        Assert.Contains("No findings.", md, StringComparison.Ordinal);
        Assert.DoesNotContain("Risk raised", md, StringComparison.Ordinal);
    }
}
