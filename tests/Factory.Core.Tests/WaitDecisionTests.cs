using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core;
using Factory.Core.Commands;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Factory.Core.Ui;

namespace Factory.Core.Tests;

/// <summary>ADR-174: the buttons that decide a wait on the panel, and the question a stage's escalation records for them.</summary>
public sealed class WaitDecisionTests : IDisposable
{
    private const string Repo = "o/shop";
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private static readonly SchemaValidator Schemas = new(Paths.Schemas);
    private static readonly LoopsConfig Loops = BudgetsConfig.Load(Path.Combine(Paths.Config, "budgets.yml")).Loops;
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly PlanRecord Plan = new() { Repo = Repo, Issue = 7, Plan = [] };
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-wait-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private EventLog Log => new(Path.Combine(_tmp, "events.jsonl"));

    private static readonly HumanQuestion Question = new() { Text = "Which store?", Options = ["Postgres", "Files"], Recommended = 2 };

    private string Move(string from, string stage, string outcome, HumanQuestion? question = null, string? actor = null, string to = "needs-human", int issue = 7)
    {
        var e = new StageEvent
        {
            Ts = Now,
            Repo = Repo,
            Issue = issue,
            Stage = stage,
            Actor = actor ?? stage,
            Outcome = outcome,
            FromStatus = from,
            ToStatus = to,
            Question = question,
        };
        Log.Append(e);
        return e.Id;
    }

    private WaitDecision? Of(PlanRecord? plan = null, int issue = 7) => WaitDecision.Of(Rules, new EventReader(Log.Path).All(), Repo, issue, plan);

    // ---- which waits get buttons

    [Fact]
    public void A_finished_plan_and_design_take_one_approve()
    {
        var id = Move("plan-review", "plan_critic", "approve");
        var plan = Of(Plan)!;
        Assert.Equal((id, "Approve the plan", "/approve"), (plan.Wait, Assert.Single(plan.Choices).Label, plan.Choices[0].Command));
        Assert.Null(Of());   // no plan on record: /approve would mean something else

        Move("design", "ux_designer", "done", issue: 8);
        Assert.Equal("Approve the design", Assert.Single(Of(issue: 8)!.Choices).Label);
    }

    [Fact]
    public void A_question_with_options_takes_one_pick_per_option_and_marks_the_recommended_one()
    {
        Move("in-dev", "developer", "escalate", Question);

        var d = Of()!;

        Assert.Equal("Which store?", d.Question);
        Assert.Equal(["/pick 1", "/pick 2"], d.Choices.Select(c => c.Command));
        Assert.Equal(["1. Postgres", "2. Files"], d.Choices.Select(c => c.Label));
        Assert.Equal([false, true], d.Choices.Select(c => c.Recommended));
    }

    [Fact]
    public void A_wait_that_needs_words_or_has_moved_on_takes_no_button()
    {
        Assert.Null(Of());                                                  // no recorded move
        Move("in-dev", "developer", "escalate");
        Assert.Null(Of());                                                  // a question without recorded options
        Move("design", "ux_designer", "checks_failed", actor: "system");
        Assert.Null(Of());                                                  // a failed check is no sign-off
        Move("in-dev", "developer", "escalate", Question);
        Move("needs-human", "command", "answer", to: "in-dev", actor: "human");
        Assert.Null(Of());                                                  // answered already
    }

    [Fact]
    public void A_move_without_an_id_takes_no_button()
    {
        Move("in-dev", "developer", "escalate", Question);
        var e = new EventReader(Log.Path).All().Single();
        e.Remove("id");

        Assert.Null(WaitDecision.Of(Rules, [e], Repo, 7, null));
    }

    [Fact]
    public void A_finished_designs_commands_say_approve_like_its_button()
    {
        Move("design", "ux_designer", "done");

        var wait = Assert.Single(DashboardTests.Build([new StatusIssue(7, "Export", ["status:needs-human"])], new EventReader(Log.Path).All().ToList()).WaitsForYou);

        Assert.StartsWith("/approve", wait.Hint, StringComparison.Ordinal);
        Assert.DoesNotContain("/pick", wait.Hint, StringComparison.Ordinal);
    }

    // ---- a press

    [Fact]
    public void A_press_counts_only_for_the_wait_the_page_showed_and_for_one_of_its_choices()
    {
        var shown = Move("in-dev", "developer", "escalate", Question);
        Assert.Equal("Option 2: Files", WaitDecision.Find(Of(), shown, "/pick 2").Choice!.Reason);
        Assert.Contains("isn't one of", WaitDecision.Find(Of(), shown, "/pick 3").Refusal, StringComparison.Ordinal);
        Assert.Contains("isn't one of", WaitDecision.Find(Of(), shown, "/reject no").Refusal, StringComparison.Ordinal);

        Move("in-dev", "developer", "escalate", Question);   // it was answered on GitHub and asks again
        Assert.Contains("changed since", WaitDecision.Find(Of(), shown, "/pick 2").Refusal, StringComparison.Ordinal);
        Assert.Contains("changed since", WaitDecision.Find(null, shown, "/pick 2").Refusal, StringComparison.Ordinal);
        Assert.Null(WaitDecision.Find(Of(), "", "/pick 2").Choice);
    }

    [Theory]
    [InlineData("in-dev", "developer", "escalate", "/pick 2", "in-dev")]
    [InlineData("design", "ux_designer", "done", "/approve", "ready")]
    public async Task Every_button_is_a_command_the_handler_applies(string from, string stage, string outcome, string command, string to)
    {
        var wait = Move(from, stage, outcome, outcome == "escalate" ? Question : null);
        var choice = WaitDecision.Find(Of(), wait, command).Choice!;
        var gh = new Gh();

        var d = await PanelApply(gh, choice);

        Assert.Equal((CommandStatus.Applied, to), (d.Status, d.To));
        Assert.Contains("Reason: " + choice.Reason, gh.Comment, StringComparison.Ordinal);
        Assert.Null(Of());   // decided: a second press finds nothing
    }

    private Task<CommandDecision> PanelApply(Gh gh, WaitChoice choice) =>
        Factory.Core.Chat.PanelApply.DecideAsync(new CommandHandler(Rules, new HashSet<string>(), Log, gh), Repo, 7, choice.Command, choice.Reason, CancellationToken.None);

    private sealed class Gh : IGh
    {
        public string Comment { get; private set; } = "";

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Comment = args[1] == "comment" ? stdin ?? "" : Comment;
            return Task.FromResult(new AgentResult(0, args[1] == "view" ? """{"labels":[{"name":"status:needs-human"}]}""" : "", "", false, TimeSpan.Zero));
        }
    }

    // ---- what an escalation records

    private static JsonObject Output(string escalation) => new() { ["escalation"] = JsonNode.Parse(escalation) };

    [Fact]
    public void A_stages_escalation_records_its_question()
    {
        var output = Output("""{"question":"Which\nstore?","options":["Postgres","Files"],"recommended":2,"why_it_matters":"x"}""");
        var stage = new IssueStage(Rules, Loops, new Gh(), Log);

        var d = stage.Decide(Repo, 7, "in-dev", "developer", new StageResult(StageOutcome.Escalate, output, 1, null, null, "t"));

        Assert.Equal("needs-human", d.To);
        Assert.Equal("Which store?", d.Question!.Text);   // one line
        Assert.Equal(["Postgres", "Files"], d.Question.Options);
        Assert.Equal(2, d.Question.Recommended);
    }

    [Theory]
    [InlineData("""{"question":"Q?","options":[]}""")]
    [InlineData("""{"question":"Q?","options":["a","b","c","d","e"]}""")]
    [InlineData("""{"question":"Q?","options":["a"," "]}""")]   // dropping one would shift the numbers
    [InlineData("""{"question":"","options":["a","b"]}""")]
    [InlineData("""{"question":"Q?","options":"a"}""")]
    public void A_question_whose_options_cannot_all_be_shown_records_none(string escalation) =>
        Assert.Null(HumanQuestion.From(Output(escalation)));

    [Fact]
    public void A_suspected_injection_records_no_question_and_a_bad_recommendation_marks_nothing()
    {
        var output = Output("""{"question":"Q?","options":["a","b"],"recommended":3}""");
        Assert.Null(HumanQuestion.From(output)!.Recommended);

        output["injection_suspected"] = true;
        Assert.Null(HumanQuestion.From(output));
    }

    [Fact]
    public void The_recorded_question_is_masked_cut_valid_and_read_back()
    {
        var output = Output("""{"question":"Q?","options":["a"]}""");
        output["escalation"]!["options"] = new JsonArray(new string('x', 900), "key ghp_0123456789abcdefghijABCDEFGHIJ012345");
        Move("in-dev", "developer", "escalate", HumanQuestion.From(output));

        var e = JsonNode.Parse(File.ReadLines(Log.Path).Single())!.AsObject();

        Assert.Empty(Schemas.Validate("event.schema.json", e));
        var read = HumanQuestion.Read(e)!;
        Assert.True(read.Options[0].Length <= HumanQuestion.OptionMax);
        Assert.DoesNotContain("ghp_", read.Options[1], StringComparison.Ordinal);
        e["question"] = new JsonObject { ["text"] = 4 };
        Assert.Null(HumanQuestion.Read(e));
    }

    [Fact]
    public void The_page_asks_before_it_sends_and_names_the_wait_it_showed()
    {
        var js = File.ReadAllText(Path.Combine(Paths.Root, "src", "Factory.Cli", "ui", "app.js")).ReplaceLineEndings("\n");
        var decide = js[js.IndexOf("async function decide(", StringComparison.Ordinal)..js.IndexOf("function renderYou(", StringComparison.Ordinal)];

        Assert.True(decide.IndexOf("confirm(", StringComparison.Ordinal) is > 0 and var asked && asked < decide.IndexOf("post(", StringComparison.Ordinal));
        Assert.Contains("/decide`, { wait, command: choice.command })", decide, StringComparison.Ordinal);
    }
}
