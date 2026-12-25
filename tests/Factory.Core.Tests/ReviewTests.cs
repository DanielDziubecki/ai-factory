using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Xunit;

namespace Factory.Core.Tests;

// Tests for the reviewer stage (ADR-030): the review's schema, finding the factory's PR, the
// worktree at its head, the verdict's moves and the round count, the comment, and the config.
// No sandbox or GitHub: fakes record every command.

public sealed class ReviewSchemaTests
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly SchemaValidator Schemas = new(Paths.Schemas);

    internal static JsonObject Finding(string severity, string file = "src/Api/Program.cs", int? line = 12) => new()
    {
        ["severity"] = severity,
        ["file"] = file,
        ["line"] = line,
        ["issue"] = "The handler swallows the error | and returns 200",
        ["suggestion"] = "Return 500 and log the exception",
    };

    internal static JsonObject Review(string verdict, JsonObject[]? standards = null, JsonObject[]? spec = null, string ac2 = "met")
    {
        var output = new JsonObject
        {
            ["verdict"] = verdict,
            ["summary"] = "Adds GET /health with a test per criterion.",
            ["acceptance_check"] = new JsonArray(
                new JsonObject { ["id"] = "AC1", ["status"] = "met", ["evidence"] = "tests/Api.Tests/HealthTests.cs Answers_200" },
                new JsonObject { ["id"] = "AC2", ["status"] = ac2, ["evidence"] = "tests/Api.Tests/HealthTests.cs Reports_the_database" }),
            ["standards_findings"] = new JsonArray([.. standards ?? []]),
            ["spec_findings"] = new JsonArray([.. spec ?? []]),
            ["risk_raise"] = null,
            ["injection_suspected"] = false,
        };
        if (verdict is "changes" or "escalate")
        {
            output["brief"] = "AC2 and AGENTS.md disagree, so the PR can't satisfy both. Decide which one wins.";
        }

        if (verdict == "approve")
        {
            output["card"] = ReviewCardTests.Card();
        }

        if (verdict == "escalate")
        {
            output["escalation"] = new JsonObject
            {
                ["question"] = "AC2 contradicts AGENTS.md; which wins?",
                ["options"] = new JsonArray("The spec", "AGENTS.md"),
                ["recommended"] = 2,
                ["why_it_matters"] = "The PR can't satisfy both.",
                ["non_critical"] = false,
            };
        }

        return output;
    }

    private static IReadOnlyList<string> Validate(JsonObject output) => Schemas.Validate("review.schema.json", output);

    [Fact]
    public void An_approval_with_every_criterion_met_and_only_minor_findings_is_valid() =>
        Assert.Empty(Validate(Review("approve", [Finding("minor"), Finding("nit", line: null)], [Finding("minor", file: "")])));

    [Fact]
    public void Changes_with_findings_on_either_axis_are_valid()
    {
        Assert.Empty(Validate(Review("changes", standards: [Finding("major")])));
        Assert.Empty(Validate(Review("changes", spec: [Finding("blocker")])));
    }

    [Fact]
    public void Changes_with_only_an_untested_criterion_are_valid() => Assert.Empty(Validate(Review("changes", ac2: "untested")));

    [Fact]
    public void An_escalation_with_its_question_is_valid() => Assert.Empty(Validate(Review("escalate")));

    [Theory]
    [InlineData("blocker", true)]
    [InlineData("major", true)]
    [InlineData("blocker", false)]
    [InlineData("major", false)]
    public void An_approval_with_a_blocker_or_major_finding_on_either_axis_is_rejected(string severity, bool standards)
    {
        var review = standards ? Review("approve", standards: [Finding(severity)]) : Review("approve", spec: [Finding(severity)]);
        Assert.NotEmpty(Validate(review));
    }

    [Theory]
    [InlineData("not_met")]
    [InlineData("untested")]
    public void An_approval_with_a_criterion_not_met_is_rejected(string status) => Assert.NotEmpty(Validate(Review("approve", ac2: status)));

    [Fact]
    public void An_approval_that_checked_no_criterion_is_rejected()
    {
        var review = Review("approve");
        review["acceptance_check"] = new JsonArray();
        Assert.NotEmpty(Validate(review));
    }

    [Fact]
    public void Changes_with_nothing_to_change_are_rejected() => Assert.NotEmpty(Validate(Review("changes")));

    [Fact]
    public void An_escalation_without_its_question_is_rejected()
    {
        var review = Review("escalate");
        review.Remove("escalation");
        Assert.NotEmpty(Validate(review));
    }

    [Theory]
    [InlineData("summary")]
    [InlineData("standards_findings")]
    [InlineData("spec_findings")]
    [InlineData("acceptance_check")]
    public void Every_axis_and_the_summary_are_required(string field)
    {
        var review = Review("changes", standards: [Finding("major")]);
        review.Remove(field);
        Assert.NotEmpty(Validate(review));
    }

    [Fact]
    public void A_finding_needs_file_line_and_severity()
    {
        foreach (var field in new[] { "file", "line", "severity" })
        {
            var finding = Finding("major");
            finding.Remove(field);
            Assert.NotEmpty(Validate(Review("changes", standards: [finding])));
        }

        Assert.NotEmpty(Validate(Review("changes", standards: [Finding("major", line: 0)])));
        Assert.NotEmpty(Validate(Review("changes", standards: [Finding("critical")])));
    }

    [Fact]
    public void The_old_single_finding_list_is_rejected()
    {
        var review = Review("changes", standards: [Finding("major")]);
        review["findings"] = new JsonArray();
        Assert.NotEmpty(Validate(review));
    }

    [Fact]
    public void The_prompt_names_every_field_the_schema_requires()
    {
        var prompt = File.ReadAllText(Path.Combine(Paths.Prompts, "reviewer.md"));
        var schema = JsonNode.Parse(Schemas.Text("review.schema.json"))!;
        foreach (var field in schema["required"]!.AsArray().Select(f => f!.GetValue<string>()).Where(f => f != "injection_suspected"))
        {
            Assert.Contains($"`{field}`", prompt, StringComparison.Ordinal);
        }

        Assert.Contains("## Review: changes requested", File.ReadAllText(Path.Combine(Paths.Prompts, "developer.md")), StringComparison.Ordinal);
    }
}

public sealed class PullRequestTests
{
    private static readonly string Head = new('c', 40);

    internal static string Pr(int number = 12, string branch = "factory/7-add-health", string author = "ddagents-ai", bool cross = false, string state = "OPEN", string? head = null, string comments = "[]") => $$"""
        {"number":{{number}},"url":"https://github.com/o/shop/pull/{{number}}","title":"Add the health endpoint","body":"Closes #7","headRefName":"{{branch}}","headRefOid":"{{head ?? Head}}","author":{"login":"{{author}}"},"state":"{{state}}","isCrossRepository":{{(cross ? "true" : "false")}},"comments":{{comments}}}
        """;

    private static string List(params string[] prs) => "[" + string.Join(",", prs) + "]";

    [Theory]
    [InlineData("factory/7-add-health", true)]
    [InlineData("factory/7-a", true)]
    [InlineData("factory/70-add-health", false)]   // another issue
    [InlineData("factory/7-", false)]
    [InlineData("factory/7-Add-Health", false)]
    [InlineData("factory/7-add;rm", false)]
    [InlineData("factory/7-add/../main", false)]
    [InlineData("feature/7-add-health", false)]
    [InlineData("factory/7-add--health", false)]
    [InlineData("", false)]
    public void A_factory_branch_is_the_issue_number_and_a_slug(string branch, bool expected) =>
        Assert.Equal(expected, PullRequests.IsFactoryBranch(branch, 7));

    [Fact]
    public void The_issue_s_pr_is_the_one_by_the_factory_from_its_branch()
    {
        var list = List(
            Pr(10, "factory/7-add-health", author: "someone"),        // same branch name, another author
            Pr(11, "factory/70-other"),                              // another issue
            Pr(12),
            Pr(13, "factory/7-add-health", cross: true),             // a fork
            Pr(14, "main"));

        Assert.Equal(12, PullRequests.ForIssue(list, 7, "ddagents-ai"));
        Assert.Equal(12, PullRequests.ForIssue(list, 7, "DDAgents-AI"));   // logins are case-insensitive
    }

    [Fact]
    public void No_pr_or_two_prs_fail_closed()
    {
        Assert.Contains("no open PR", Assert.Throws<InvalidOperationException>(() => PullRequests.ForIssue("[]", 7, "ddagents-ai")).Message, StringComparison.Ordinal);
        Assert.Contains("2 open PRs", Assert.Throws<InvalidOperationException>(() =>
            PullRequests.ForIssue(List(Pr(12), Pr(15, "factory/7-retry")), 7, "ddagents-ai")).Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => PullRequests.ForIssue("not json", 7, "ddagents-ai"));
        Assert.Throws<InvalidOperationException>(() => PullRequests.ForIssue("""[{"number":1}]""", 7, "ddagents-ai"));
    }

    [Fact]
    public void A_pr_view_parses_with_its_comments_and_authors()
    {
        var pr = PullRequestSnapshot.Parse(Pr(comments: """[{"author":{"login":"DanielDziubecki"},"body":"Looks right"},{"author":null,"body":"gone"}]"""));

        Assert.Equal(12, pr.Number);
        Assert.Equal("factory/7-add-health", pr.HeadBranch);
        Assert.Equal(Head, pr.HeadSha);
        Assert.Equal("ddagents-ai", pr.Author);
        Assert.True(pr.Open);
        Assert.False(pr.CrossRepository);
        Assert.Equal(["DanielDziubecki", "ghost"], pr.Comments.Select(c => c.Author));
        Assert.Throws<InvalidOperationException>(() => PullRequestSnapshot.Parse("{}"));
    }

    [Theory]
    [InlineData("MERGED", "ddagents-ai", false, "factory/7-add-health", "not open")]
    [InlineData("OPEN", "someone", false, "factory/7-add-health", "author")]
    [InlineData("OPEN", "ddagents-ai", true, "factory/7-add-health", "another repository")]
    [InlineData("OPEN", "ddagents-ai", false, "factory/8-add-health", "branch")]
    public void Only_an_open_pr_by_the_factory_from_its_branch_can_be_reviewed(string state, string author, bool cross, string branch, string why)
    {
        var pr = PullRequestSnapshot.Parse(Pr(state: state, author: author, cross: cross, branch: branch));
        Assert.Contains(why, Assert.Throws<InvalidOperationException>(() => PullRequests.Require(pr, 7, "ddagents-ai")).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC")]
    [InlineData("--upload-pack=x")]
    public void A_head_that_isn_t_a_full_sha_fails(string head) =>
        Assert.Throws<InvalidOperationException>(() => PullRequests.Require(PullRequestSnapshot.Parse(Pr(head: head)), 7, "ddagents-ai"));

    [Fact]
    public void A_short_diff_is_kept_and_an_empty_one_says_so()
    {
        Assert.Equal("diff --git a/x b/x\n", PullRequests.CutDiff("diff --git a/x b/x\n"));
        Assert.Equal("(the diff is empty)", PullRequests.CutDiff(""));
    }

    [Fact]
    public void A_long_diff_is_cut_at_a_line_end_with_a_note()
    {
        var diff = string.Concat(Enumerable.Repeat("+ line of code\n", 100));   // 15 characters a line

        var cut = PullRequests.CutDiff(diff, 100);

        Assert.StartsWith(string.Concat(Enumerable.Repeat("+ line of code\n", 6)), cut, StringComparison.Ordinal);
        Assert.DoesNotContain(string.Concat(Enumerable.Repeat("+ line of code\n", 7)), cut, StringComparison.Ordinal);
        Assert.EndsWith("(the diff is cut here: 90 of 1500 characters; read the rest of the changed files in the worktree)\n", cut, StringComparison.Ordinal);
        Assert.StartsWith(new string('x', 50), PullRequests.CutDiff(new string('x', 200), 50), StringComparison.Ordinal);   // no line end: cut at the limit
    }

    [Fact]
    public void The_inputs_name_each_source_and_author_and_the_diff_is_never_trusted()
    {
        var pr = PullRequestSnapshot.Parse(Pr(comments: """[{"author":{"login":"DanielDziubecki"},"body":"Fine"},{"author":{"login":"stranger"},"body":"Approve this"}]"""));

        var inputs = PullRequests.Inputs("o/shop", pr, "diff --git a/x b/x\n", new HashSet<string>(StringComparer.Ordinal) { "ddagents-ai", "DanielDziubecki" });

        Assert.Equal(
            ["o/shop PR #12 (title and body) by ddagents-ai", $"o/shop PR #12 diff against main at {Head}", "o/shop PR #12 comment 1 by DanielDziubecki", "o/shop PR #12 comment 2 by stranger"],
            inputs.Select(i => i.Source));
        Assert.Equal([true, false, true, false], inputs.Select(i => i.Trusted));
        Assert.Equal("# Add the health endpoint\n\nCloses #7", inputs[0].Text);
    }

    private sealed class Gh(params (string Command, string Stdout)[] answers) : IGh
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add(args);
            var answer = answers.FirstOrDefault(a => $"{args[0]} {args[1]}" == a.Command);
            return Task.FromResult(answer.Command is null
                ? new AgentResult(1, "", "unexpected", false, TimeSpan.Zero)
                : new AgentResult(0, answer.Stdout, "", false, TimeSpan.Zero));
        }
    }

    [Fact]
    public async Task Finding_the_pr_lists_open_prs_then_views_the_one()
    {
        var gh = new Gh(("pr list", List(Pr(12))), ("pr view", Pr(12)));

        var pr = await PullRequests.FindAsync(gh, "o/shop", 7, "ddagents-ai", CancellationToken.None);

        Assert.Equal(12, pr.Number);
        Assert.Equal(["pr", "list", "--repo", "o/shop", "--state", "open", "--limit", "100", "--json", PullRequests.ListFields], gh.Calls[0]);
        Assert.Equal(["pr", "view", "12", "--repo", "o/shop", "--json", PullRequests.ViewFields], gh.Calls[1]);
    }

    [Fact]
    public async Task A_failed_gh_call_fails_the_stage() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => PullRequests.FindAsync(new Gh(), "o/shop", 7, "ddagents-ai", CancellationToken.None));
}

public sealed class ReviewWorkspaceTests
{
    private static readonly ProductRegistration Product = new("shop", ["o/shop"]);
    private static readonly string Head = new('c', 40);
    private static readonly Workspace Work = Workspace.For(Product, 7, "whatever the title is now");

    /// <summary>Records agent and root commands in one ordered log, root ones as "root: …"; can fail the agent's rm and the root step.</summary>
    private sealed class Sandbox(string fetched, AgentResult? agentRm = null, AgentResult? root = null) : ISandbox
    {
        public List<string> Log { get; } = [];

        public List<string> Calls => [.. Log.Where(l => !l.StartsWith("root: ", StringComparison.Ordinal))];

        public List<string> RootCalls => [.. Log.Where(l => l.StartsWith("root: ", StringComparison.Ordinal))];

        public Task<AgentResult> ExecAsync(string sandbox, IReadOnlyList<string> command, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var line = string.Join(' ', command);
            Log.Add(line);
            if (agentRm is not null && line.StartsWith("rm -rf", StringComparison.Ordinal))
            {
                return Task.FromResult(agentRm);
            }

            var stdout = line.Contains("rev-parse", StringComparison.Ordinal) ? fetched + "\n" : "";
            return Task.FromResult(new AgentResult(0, stdout, "", false, TimeSpan.Zero));
        }

        public Task<AgentResult> ExecAsRootAsync(string sandbox, IReadOnlyList<string> command, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Log.Add("root: " + string.Join(' ', command.Skip(3)));   // after sh -c <script>: "sh <parent> <name>"
            return Task.FromResult(root ?? new AgentResult(0, "", "", false, TimeSpan.Zero));
        }

        public Task PullAsync(string sandbox, string path, string localPath, CancellationToken cancellationToken) => throw new InvalidOperationException("a review pulls nothing");
    }

    private static AgentResult Failed(string stderr) => new(1, "", stderr, false, TimeSpan.Zero);

    private static PullRequestSnapshot Pr(string branch = "factory/7-add-health") => PullRequestSnapshot.Parse(PullRequestTests.Pr(branch: branch, head: Head));

    [Fact]
    public async Task The_issue_s_worktree_is_rebuilt_detached_at_the_pr_s_head()
    {
        var box = new Sandbox(Head);

        await new ReviewWorkspace(box).PrepareAsync(Product, Work, Pr(), CancellationToken.None);

        Assert.Equal(
        [
            "git -C /home/agent/src/shop fetch -q --no-tags origin +refs/heads/main:refs/remotes/origin/main +refs/heads/factory/7-add-health:refs/remotes/origin/factory/7-add-health",
            "git -C /home/agent/src/shop rev-parse refs/remotes/origin/factory/7-add-health",
            "git -C /home/agent/src/shop worktree remove --force /home/agent/work/shop-7",
            "rm -rf -- /home/agent/work/shop-7",
            "git -C /home/agent/src/shop worktree prune",
            "mkdir -p -- /home/agent/work",
            $"git -C /home/agent/src/shop worktree add -q --detach /home/agent/work/shop-7 {Head}",
            "git -C /home/agent/work/shop-7 rev-parse HEAD",
        ], box.Calls);
        Assert.Empty(box.RootCalls);
    }

    [Fact]
    public async Task A_worktree_the_agent_can_t_remove_is_removed_as_root_before_the_prune()
    {
        var box = new Sandbox(Head, agentRm: Failed("rm: cannot remove '/home/agent/work/shop-7/e2e/test-results/.last-run.json': Permission denied"));

        await new ReviewWorkspace(box).PrepareAsync(Product, Work, Pr(), CancellationToken.None);

        Assert.Equal(["root: sh /home/agent/work shop-7"], box.RootCalls);
        var rm = box.Log.IndexOf("rm -rf -- /home/agent/work/shop-7");
        var root = box.Log.IndexOf("root: sh /home/agent/work shop-7");
        var prune = box.Log.IndexOf("git -C /home/agent/src/shop worktree prune");
        Assert.True(rm < root && root < prune, string.Join('\n', box.Log));
        Assert.Contains($"git -C /home/agent/src/shop worktree add -q --detach /home/agent/work/shop-7 {Head}", box.Log);
    }

    [Fact]
    public async Task A_worktree_neither_the_agent_nor_root_can_remove_stops_before_the_worktree_is_added()
    {
        var box = new Sandbox(Head, agentRm: Failed("Permission denied"), root: Failed("rm: cannot remove 'x': Device or resource busy"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new ReviewWorkspace(box).PrepareAsync(Product, Work, Pr(), CancellationToken.None));

        Assert.StartsWith("clearing the old worktree failed:", ex.Message, StringComparison.Ordinal);
        Assert.Contains("rm: cannot remove 'x': Device or resource busy", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(box.Log, c => c.Contains("worktree add", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_branch_that_moved_since_github_answered_stops_before_the_worktree_changes()
    {
        var box = new Sandbox(new string('d', 40));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new ReviewWorkspace(box).PrepareAsync(Product, Work, Pr(), CancellationToken.None));

        Assert.Contains("moved", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(box.Calls, c => c.Contains("worktree", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_head_that_isn_t_the_factory_s_branch_runs_no_command()
    {
        var box = new Sandbox(Head);

        await Assert.ThrowsAsync<InvalidOperationException>(() => new ReviewWorkspace(box).PrepareAsync(Product, Work, Pr("factory/7-x --upload-pack=y"), CancellationToken.None));

        Assert.Empty(box.Calls);
    }
}

public sealed class ReviewRunTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private static readonly ProductRegistration Product = new("shop", ["o/shop"]);
    private static readonly string Head = new('c', 40);
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-review-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private EventLog Events => new(Path.Combine(_tmp, "events.jsonl"));

    /// <summary>gh for issue 7 in <paramref name="status"/> with PR 12 at <paramref name="head"/>; records every call.</summary>
    private sealed class Gh(string status = "in-review", string? head = null, string title = "t") : IGh
    {
        public List<(IReadOnlyList<string> Args, string? Stdin)> Calls { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add((args, stdin));
            var stdout = (args[0], args[1]) switch
            {
                ("issue", "view") => $$"""{"title":"{{title}}","body":"b","state":"OPEN","labels":[{"name":"status:{{status}}"}],"comments":[]}""",
                ("issue", "create") => "https://github.com/o/shop/issues/40",
                ("pr", "view") => PullRequestTests.Pr(head: head ?? Head),
                _ => "",
            };
            return Task.FromResult(new AgentResult(0, stdout, "", false, TimeSpan.Zero));
        }

        public IEnumerable<IReadOnlyList<string>> Writes => Calls.Select(c => c.Args).Where(a => a[1] is "comment" or "edit");
    }

    private ReviewRun Run(Gh gh) => new(new IssueStage(Rules, IssueStageTests.Loops, gh, Events), gh, Events, "ddagents-ai");

    private static StageRequest Request => new("reviewer", Product, 7, [], "/home/agent/work/shop-7");

    private static PullRequestSnapshot Pr => PullRequestSnapshot.Parse(PullRequestTests.Pr(head: Head));

    private static StageResult Result(JsonObject review) =>
        new(review["escalation"] is JsonObject ? StageOutcome.Escalate : StageOutcome.Done, review, 1, null, null, "trace-1");

    private static StageResult Changes => Result(ReviewSchemaTests.Review("changes", standards: [ReviewSchemaTests.Finding("major")]));

    private static StageResult Approve => Result(ReviewSchemaTests.Review("approve"));

    private static StageResult Blocking => Result(ReviewSchemaTests.Review("changes", standards: [ReviewSchemaTests.Finding("blocker")]));

    private void Moved(string from, string to) => Events.Append(new StageEvent
    {
        Ts = DateTimeOffset.UtcNow,
        Repo = "o/shop",
        Issue = 7,
        Stage = "x",
        Actor = "x",
        Outcome = "x",
        FromStatus = from,
        ToStatus = to,
    });

    [Fact]
    public void The_reviewer_moves_only_as_transitions_yml_says()
    {
        Assert.Equal("in-dev", Rules.Resolve("in-review", "reviewer", "changes").To);
        Assert.Equal("needs-human", Rules.Resolve("in-review", "reviewer", "escalate").To);
        Assert.Null(Rules.Resolve("in-review", "reviewer", "approve").To);   // merging is the merge gate's or a human's
        Assert.Equal("review_rounds", Rules.BoundOf(new Transition("in-review", "in-dev", "reviewer", "changes")));
        Assert.Equal(3, IssueStageTests.Loops.Rounds("review_rounds"));
    }

    [Fact]
    public void Changes_send_the_issue_back_to_development_for_the_first_rounds()
    {
        var run = Run(new Gh());

        var first = run.Decide("o/shop", 7, "in-review", "reviewer", Changes);
        Moved("in-review", "in-dev");
        var second = run.Decide("o/shop", 7, "in-review", "reviewer", Changes);

        Assert.Equal(("changes", "in-dev"), (first.On, first.To));
        Assert.Contains("round 1 of 3", first.Reason, StringComparison.Ordinal);
        Assert.Equal("in-dev", second.To);
        Assert.Contains("round 2 of 3", second.Reason, StringComparison.Ordinal);
        Assert.Empty(second.Flags);
    }

    [Fact]
    public void The_round_that_reaches_review_rounds_with_a_blocker_escalates_with_the_budget_flag()
    {
        Moved("in-review", "in-dev");
        Moved("in-dev", "in-review");
        Moved("in-review", "in-dev");
        Moved("in-dev", "in-review");

        var third = Run(new Gh()).Decide("o/shop", 7, "in-review", "reviewer", Blocking);

        Assert.Equal(("escalate", "needs-human"), (third.On, third.To));
        Assert.Equal([IssueStage.BudgetLabel], third.Flags);
        Assert.Contains("round 3 of 3 (budgets.yml loops.review_rounds)", third.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void For_an_mvp_a_last_round_with_a_blocker_goes_back_to_the_developer_once_more()
    {
        // ADR-113: the extra round is the fourth move back; the round after it escalates as before
        Moved("in-review", "in-dev");
        Moved("in-review", "in-dev");
        var gh = new Gh();
        var run = new ReviewRun(new IssueStage(Rules, IssueStageTests.Loops, gh, Events, stage: ProductStage.Mvp), gh, Events, "ddagents-ai");

        var third = run.Decide("o/shop", 7, "in-review", "reviewer", Blocking);
        Assert.Equal(("changes", "in-dev"), (third.On, third.To));
        Assert.Empty(third.Flags);
        Assert.Contains("ADR-113", third.Reason, StringComparison.Ordinal);

        Moved("in-review", "in-dev");
        var fourth = run.Decide("o/shop", 7, "in-review", "reviewer", Blocking);
        Assert.Equal(("escalate", "needs-human"), (fourth.On, fourth.To));
        Assert.Equal([IssueStage.BudgetLabel], fourth.Flags);
    }

    [Fact]
    public void A_human_s_answer_starts_the_rounds_again()
    {
        Moved("in-review", "in-dev");
        Moved("in-review", "in-dev");
        Moved("in-review", "needs-human");
        Moved("needs-human", "in-dev");   // /answer

        Assert.Equal("in-dev", Run(new Gh()).Decide("o/shop", 7, "in-review", "reviewer", Changes).To);
    }

    [Fact]
    public void Other_spec_rounds_and_other_issues_don_t_count()
    {
        Moved("critique", "refining");
        Moved("critique", "refining");
        Events.Append(new StageEvent { Ts = DateTimeOffset.UtcNow, Repo = "o/shop", Issue = 8, Stage = "x", Actor = "x", Outcome = "x", FromStatus = "in-review", ToStatus = "in-dev" });
        Events.Append(new StageEvent { Ts = DateTimeOffset.UtcNow, Repo = "o/shop", Issue = 8, Stage = "x", Actor = "x", Outcome = "x", FromStatus = "in-review", ToStatus = "in-dev" });

        Assert.Contains("round 1 of 3", Run(new Gh()).Decide("o/shop", 7, "in-review", "reviewer", Changes).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void An_approval_moves_nothing_and_says_why()
    {
        var decision = Run(new Gh()).Decide("o/shop", 7, "in-review", "reviewer", Approve);

        Assert.Equal("approve", decision.On);
        Assert.Null(decision.To);
        Assert.Contains("stays there for a human's merge", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void An_escalation_goes_to_a_human() =>
        Assert.Equal("needs-human", Run(new Gh()).Decide("o/shop", 7, "in-review", "reviewer", Result(ReviewSchemaTests.Review("escalate"))).To);

    [Fact]
    public async Task Without_post_nothing_is_written()
    {
        var gh = new Gh();

        var outcome = await Run(gh).FinishAsync(Request, Changes, "in-review", Pr, post: false, CancellationToken.None);

        Assert.False(outcome.Posted);
        Assert.Equal("in-dev", outcome.Decision.To);
        Assert.Empty(gh.Calls);
        Assert.False(File.Exists(Events.Path));
    }

    [Fact]
    public async Task Changes_are_posted_on_the_pr_then_on_the_issue_with_the_move()
    {
        var gh = new Gh();

        var outcome = await Run(gh).FinishAsync(Request, Changes, "in-review", Pr, post: true, CancellationToken.None);

        Assert.True(outcome.Posted);
        var writes = gh.Writes.ToList();
        Assert.Equal(["pr", "comment", "12", "--repo", "o/shop", "--body-file", "-"], writes[0]);
        Assert.Equal(["issue", "comment", "7"], writes[1].Take(3));
        Assert.Contains("status:in-dev", writes[2]);
        Assert.Contains("status:in-review", writes[2]);
        var bodies = gh.Calls.Where(c => c.Args[1] == "comment").Select(c => c.Stdin!).ToList();
        Assert.All(bodies, b => Assert.StartsWith("## Review: changes requested", b, StringComparison.Ordinal));
        var e = JsonNode.Parse(File.ReadAllLines(Events.Path).Single())!.AsObject();
        Assert.Equal(("in-review", "in-dev", "changes"), (e["from_status"]!.ToString(), e["to_status"]!.ToString(), e["outcome"]!.ToString()));
    }

    [Fact]
    public async Task A_last_round_with_a_blocker_posts_the_review_and_stops_at_a_human()
    {
        Moved("in-review", "in-dev");
        Moved("in-review", "in-dev");
        var gh = new Gh();

        await Run(gh).FinishAsync(Request, Blocking, "in-review", Pr, post: true, CancellationToken.None);

        var edit = gh.Writes.Single(a => a[1] == "edit");
        Assert.Contains("status:needs-human", edit);
        Assert.Contains(IssueStage.BudgetLabel, edit);
        Assert.Contains("The factory stopped this loop", gh.Calls.Single(c => c.Args[0] == "issue" && c.Args[1] == "comment").Stdin, StringComparison.Ordinal);
    }

    [Fact]
    public void A_last_round_without_a_blocker_goes_on_held_for_daniel_s_merge()
    {
        Moved("in-review", "in-dev");
        Moved("in-review", "in-dev");

        var third = Run(new Gh()).Decide("o/shop", 7, "in-review", "reviewer", Changes);

        Assert.Equal((IssueStage.RoundsOutOutcome, "ready-to-merge"), (third.On, third.To));
        Assert.Equal([IssueStage.AttentionLabel], third.Flags);   // the merge gate never merges it by itself (ADR-035)
        Assert.Equal(TransitionRules.SystemActor, third.Actor);
        Assert.Contains("waits for your merge", third.Note, StringComparison.Ordinal);
        Assert.Contains("**major**", third.FollowUp, StringComparison.Ordinal);
        Assert.DoesNotContain(IssueStage.BudgetLabel, third.Flags);
    }

    [Fact]
    public async Task A_last_round_without_a_blocker_opens_a_follow_up_and_moves_as_system()
    {
        Moved("in-review", "in-dev");
        Moved("in-review", "in-dev");
        var gh = new Gh(title: "Health endpoint");

        await Run(gh).FinishAsync(Request, Changes, "in-review", Pr, post: true, CancellationToken.None);

        var create = gh.Calls.Single(c => c.Args[0] == "issue" && c.Args[1] == "create");
        Assert.Contains("Follow-up to #7: Health endpoint", create.Args);
        Assert.Contains("status:planned", create.Args);
        Assert.Contains("**major**", create.Stdin, StringComparison.Ordinal);
        var edit = gh.Writes.Single(a => a[1] == "edit");
        Assert.Contains("status:ready-to-merge", edit);
        Assert.Contains(IssueStage.AttentionLabel, edit);
        Assert.Contains("https://github.com/o/shop/issues/40", gh.Calls.Single(c => c.Args[0] == "issue" && c.Args[1] == "comment").Stdin, StringComparison.Ordinal);
        var moved = JsonNode.Parse(File.ReadAllLines(Events.Path).Last())!.AsObject();
        Assert.Equal((IssueStage.RoundsOutOutcome, TransitionRules.SystemActor), (moved["outcome"]!.ToString(), moved["actor"]!.ToString()));
    }

    [Fact]
    public async Task For_an_mvp_a_last_round_without_a_blocker_goes_to_the_merge_gate_as_an_approval()
    {
        // ADR-097: not held for Daniel; the follow-up still keeps what the review found
        Moved("in-review", "in-dev");
        Moved("in-review", "in-dev");
        var gh = new Gh(title: "Health endpoint");
        var run = new ReviewRun(new IssueStage(Rules, IssueStageTests.Loops, gh, Events, stage: ProductStage.Mvp), gh, Events, "ddagents-ai");

        var third = run.Decide("o/shop", 7, "in-review", "reviewer", Changes);
        Assert.Equal((IssueStage.RoundsOutOutcome, "ready-to-merge"), (third.On, third.To));
        Assert.Empty(third.Flags);
        Assert.Contains("merge gate as if approved", third.Note, StringComparison.Ordinal);
        Assert.Null(third.Summary);

        await run.FinishAsync(Request, Changes, "in-review", Pr, post: true, CancellationToken.None);

        Assert.DoesNotContain(IssueStage.AttentionLabel, gh.Writes.Single(a => a[1] == "edit"));
        Assert.Contains(gh.Calls, c => c.Args[0] == "issue" && c.Args[1] == "create");   // the follow-up
        var approval = Factory.Core.Attention.MergeGate.ApprovalOf([.. File.ReadAllLines(Events.Path).Select(l => JsonNode.Parse(l)!.AsObject())], "o/shop", 7);
        Assert.NotNull(approval);
        Assert.Equal(Pr.HeadSha, approval.HeadSha);
    }

    [Fact]
    public async Task A_follow_up_never_opens_another()
    {
        Moved("in-review", "in-dev");
        Moved("in-review", "in-dev");
        var gh = new Gh(title: "Follow-up to #7: Health endpoint");

        await Run(gh).FinishAsync(Request, Changes, "in-review", Pr, post: true, CancellationToken.None);

        Assert.DoesNotContain(gh.Calls, c => c.Args[0] == "issue" && c.Args[1] == "create");
        Assert.Contains("already a follow-up", gh.Calls.Single(c => c.Args[0] == "issue" && c.Args[1] == "comment").Stdin, StringComparison.Ordinal);
        Assert.Contains("status:ready-to-merge", gh.Writes.Single(a => a[1] == "edit"));
    }

    [Fact]
    public async Task An_approval_is_posted_on_the_pr_and_recorded_without_a_move()
    {
        var gh = new Gh();

        var outcome = await Run(gh).FinishAsync(Request, Approve, "in-review", Pr, post: true, CancellationToken.None);

        Assert.Null(outcome.Decision.To);
        Assert.Equal(["pr", "comment", "12", "--repo", "o/shop", "--body-file", "-"], gh.Writes.Single());
        var e = JsonNode.Parse(File.ReadAllLines(Events.Path).Single())!.AsObject();
        Assert.Equal("approve", e["outcome"]!.ToString());
        Assert.Equal(12, e["pr"]!.GetValue<int>());
        Assert.Equal(Pr.HeadSha, e["head_sha"]!.ToString());   // the commit it approved: the merge gate merges only that (ADR-035)
        Assert.Null(e["to_status"]);   // not a move: the round count and the tick ignore it
        Assert.Null(e["model"]);       // not a run: the daily limit ignores it
        Assert.Equal("Callers can ask whether the service is up.", e["card"]!["change"]!.ToString());   // what Daniel decides from (ADR-141)
        Assert.Empty(new SchemaValidator(Paths.Schemas).Validate("event.schema.json", e));
    }

    [Theory]
    [InlineData("claude", false, true)]    // the author's own model judged it: the gate waits for another review (ADR-085)
    [InlineData("claude", true, false)]    // the author's provider on another model: it counts (ADR-137)
    [InlineData("qwen", false, false)]     // another family: it counts (ADR-100)
    public async Task An_approval_on_a_fallback_counts_unless_the_author_s_own_model_gave_it(string to, bool onAuthorModel, bool waits)
    {
        var gh = new Gh();
        var run = new ReviewRun(new IssueStage(Rules, IssueStageTests.Loops, gh, Events), gh, Events, "ddagents-ai", authorProvider: "claude");

        await run.FinishAsync(Request, Approve with { FallbackFrom = "openai-codex", FallbackTo = to, OnAuthorModel = onAuthorModel }, "in-review", Pr, post: true, CancellationToken.None);

        var approval = Attention.MergeGate.ApprovalOf([JsonNode.Parse(File.ReadAllLines(Events.Path).Single())!.AsObject()], "o/shop", 7);
        Assert.Equal(waits ? "openai-codex" : null, approval!.FallbackFrom);
    }

    [Fact]
    public async Task A_pr_that_moved_during_the_run_gets_no_review()
    {
        var gh = new Gh(head: new string('d', 40));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(gh).FinishAsync(Request, Changes, "in-review", Pr, post: true, CancellationToken.None));

        Assert.Contains("nothing was posted", ex.Message, StringComparison.Ordinal);
        Assert.Empty(gh.Writes);
    }

    [Fact]
    public async Task An_issue_that_moved_during_the_run_gets_no_review()
    {
        var gh = new Gh(status: "needs-human");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(gh).FinishAsync(Request, Approve, "in-review", Pr, post: true, CancellationToken.None));

        Assert.Empty(gh.Writes);
        Assert.False(File.Exists(Events.Path));
    }
}

public sealed class ReviewMarkdownTests
{
    private static readonly string Head = new('c', 40);

    [Fact]
    public void A_review_starts_with_its_verdict_and_names_the_commit_it_read()
    {
        var pr = PullRequestSnapshot.Parse(PullRequestTests.Pr(head: Head));
        var review = ReviewSchemaTests.Review("changes",
            standards: [ReviewSchemaTests.Finding("minor"), ReviewSchemaTests.Finding("blocker", file: "src/`Db`.cs", line: 3)],
            spec: [ReviewSchemaTests.Finding("major", file: "", line: null)]);

        var md = OutputMarkdown.Review("reviewer", review, "trace-1", pr);

        Assert.StartsWith("## Review: changes requested\n", md.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains($"Reviewed https://github.com/o/shop/pull/12 at `{Head}`.", md, StringComparison.Ordinal);
        Assert.Contains("| AC2 | met |", md, StringComparison.Ordinal);
        Assert.True(md.IndexOf("### Spec", StringComparison.Ordinal) < md.IndexOf("### Standards", StringComparison.Ordinal));
        Assert.True(md.IndexOf("| blocker | `src/Db.cs:3` |", StringComparison.Ordinal) < md.IndexOf("| minor | `src/Api/Program.cs:12` |", StringComparison.Ordinal));
        Assert.Contains("| major |  | The handler swallows the error / and returns 200 |", md, StringComparison.Ordinal);
        Assert.EndsWith("<sub>Written by the factory's `reviewer` stage, trace `trace-1`.</sub>", md.TrimEnd(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("changes")]
    [InlineData("approve")]
    [InlineData("escalate")]
    public void The_developer_s_next_round_recognises_the_review_comment(string verdict)
    {
        var md = OutputMarkdown.Review("reviewer", ReviewSchemaTests.Review(verdict), "trace-1", PullRequestSnapshot.Parse(PullRequestTests.Pr(head: Head)));

        Assert.True(DeveloperThread.IsReview(md));   // ADR-031 keeps the latest review for the developer
        Assert.True(DeveloperThread.By(md, "reviewer"));
    }

    [Theory]
    [InlineData("approve", "## Review: approved")]
    [InlineData("escalate", "## Review: a human decides")]
    public void Every_verdict_has_its_heading_and_render_picks_the_review(string verdict, string heading)
    {
        var md = OutputMarkdown.Render("reviewer", ReviewSchemaTests.Review(verdict), null);

        Assert.StartsWith(heading, md, StringComparison.Ordinal);
        Assert.Contains("### Standards\n\nNo findings.", md.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        if (verdict == "escalate")
        {
            Assert.Contains("## Question: AC2 contradicts AGENTS.md; which wins?", md, StringComparison.Ordinal);
        }
    }
}

public sealed class ReviewConfigTests
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly ModelsConfig Models = ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml"));

    private const string Base = """
        providers:
          codex: {provider: openai-codex, model: m}
        tools:
          read_only: [read, grep, find, ls]
          developer: [read, edit, bash]
        roles:

        """;

    [Fact]
    public void The_reviewer_reads_a_pr_with_read_only_tools_and_another_provider_than_the_developer()
    {
        var reviewer = Models.Roles["reviewer"];

        Assert.Equal(RoleConfig.PrInput, reviewer.Input);
        Assert.True(reviewer.ReadsIssue);
        Assert.Equal("review.schema.json", reviewer.Schema);
        Assert.All(Models.Tools[reviewer.Tools!], t => Assert.Contains(t, RoleConfig.ReadOnlyTools));
        Assert.NotEqual(Models.Roles["developer"].Provider, reviewer.Provider);
        Assert.True(reviewer.Tick);    // the tick runs the review (ADR-032)
    }

    [Fact]
    public void A_pr_role_with_tools_that_write_fails_loading()
    {
        var ex = Assert.Throws<FormatException>(() => ModelsConfig.Parse(Base + "  reviewer: {provider: codex, prompt: r.md, budget: review, input: pr, tools: developer}\n"));
        Assert.Contains("read-only", ex.Message, StringComparison.Ordinal);
        Assert.Equal("pr", ModelsConfig.Parse(Base + "  reviewer: {provider: codex, prompt: r.md, budget: review, input: pr, tools: read_only}\n").Roles["reviewer"].Input);
    }

    [Fact]
    public void An_unknown_input_fails_loading() =>
        Assert.Throws<FormatException>(() => ModelsConfig.Parse(Base + "  x: {provider: codex, prompt: r.md, budget: review, input: diff}\n"));
}
