using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Xunit;

namespace Factory.Core.Tests;

// ADR-104: the next milestone is opened as an idea while the current one is built.

public sealed class MilestoneAheadTests : IDisposable
{
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-ahead-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private const string Plan = """
        # Shop
        ## Scope by milestone
        ### M0 — Data spike (one week)
        - check the data
        ### M1 — Walking skeleton
        - it builds
        ### M2 — Ranking and evals
        - embeddings
        - evals in CI
        ### M3 — Market questions
        - RAG
        ## Not doing
        - mobile
        """;

    [Fact]
    public void The_plan_s_milestones_are_its_M_headings_and_their_text()
    {
        var sections = MilestoneAhead.Sections(Plan);
        Assert.Equal([0, 1, 2, 3], sections.Select(s => s.Number));
        Assert.Equal("Ranking and evals", sections[2].Title);
        Assert.Equal("- embeddings\n- evals in CI", sections[2].Text);
        Assert.Equal("- RAG", sections[3].Text);   // stops at the next heading
    }

    [Fact]
    public void The_next_is_the_first_above_every_github_milestone_and_plan_issue()
    {
        var sections = MilestoneAhead.Sections(Plan);
        Assert.Equal(2, MilestoneAhead.Next(sections, ["M1: Walking skeleton", "M1: Second step"], [])?.Number);
        Assert.Equal(3, MilestoneAhead.Next(sections, ["M1: x"], [("Plan M2: Ranking and evals", false)])?.Number);
        Assert.Null(MilestoneAhead.Next(sections, ["M1: x"], [("Plan M2: Ranking and evals", true)]));   // one ahead at a time
        Assert.Null(MilestoneAhead.Next(sections, ["M3: x"], []));   // the plan is all planned
        Assert.Equal(0, MilestoneAhead.Next(sections, [], [("Plan for the shop", true)])?.Number);   // not one of its own
    }

    private sealed class Gh(string plan, string milestones, string issues, int planExit = 0) : IGh
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public List<string?> Stdins { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add(args);
            Stdins.Add(stdin);
            var (exit, stdout) = args switch
            {
                ["api", var path, ..] when path.EndsWith("PRODUCT_PLAN.md", StringComparison.Ordinal) => (planExit, plan),
                ["api", var path, ..] when path.Contains("milestones", StringComparison.Ordinal) => (0, milestones),
                ["issue", "list", ..] => (0, issues),
                ["issue", "create", ..] => (0, "https://github.com/o/shop/issues/42\n"),
                _ => (0, ""),
            };
            return Task.FromResult(new AgentResult(exit, stdout, "", false, TimeSpan.Zero));
        }
    }

    private static ProductRegistration Product => new("shop", ["o/shop"]) { PlanAhead = true };

    [Fact]
    public async Task It_opens_the_next_milestone_as_an_idea_and_records_it()
    {
        var gh = new Gh(Plan, """[{"title": "M1: Walking skeleton"}]""", "[]");
        var events = new EventLog(Path.Combine(_tmp, "events.jsonl"));

        var (next, url) = await MilestoneAhead.RunAsync(gh, events, Product, new HashSet<int>(), apply: true);

        Assert.Equal(2, next?.Number);
        Assert.Equal("https://github.com/o/shop/issues/42", url);
        var create = gh.Calls.Single(c => c[0] == "issue" && c[1] == "create");
        Assert.Contains("Plan M2: Ranking and evals", create);
        Assert.Contains("status:idea", create);
        var e = new EventReader(events.Path).All().Single();
        Assert.Equal((MilestoneAhead.Stage, 42, "idea"), (e["stage"]!.ToString(), e["issue"]!.GetValue<int>(), e["to_status"]!.ToString()));
        Assert.Equal("M2", e["reason"]!.ToString());
    }

    [Fact]
    public async Task A_plan_it_opened_counts_before_github_s_search_finds_it()
    {
        // 2026-12-20: a search found no plan, so every round opened Plan M2 again (#105 to #109)
        var events = new EventLog(Path.Combine(_tmp, "events.jsonl"));
        var first = new Gh(Plan, """[{"title": "M1: Walking skeleton"}]""", "[]");
        await MilestoneAhead.RunAsync(first, events, Product, new HashSet<int>(), apply: true);

        var again = new Gh(Plan, """[{"title": "M1: Walking skeleton"}]""", "[]");   // the listing doesn't show it yet
        Assert.Equal((null, null), await MilestoneAhead.RunAsync(again, events, Product, new HashSet<int> { 42 }, apply: true));
        Assert.DoesNotContain(again.Calls, c => c[0] == "issue" && c[1] == "create");

        // closed (approved or rejected) and not in the listing: the event log says M2 was done, so M3 is next
        var after = new Gh(Plan, """[{"title": "M1: Walking skeleton"}]""", "[]");
        var (next, _) = await MilestoneAhead.RunAsync(after, events, Product, new HashSet<int>(), apply: false);
        Assert.Equal(3, next?.Number);
    }

    [Fact]
    public async Task It_lists_issues_instead_of_searching_them()
    {
        var gh = new Gh(Plan, """[{"title": "M1: x"}]""", """[{"title": "Plan M2: Ranking and evals", "state": "OPEN"}]""");
        Assert.Equal((null, null), await MilestoneAhead.RunAsync(gh, new EventLog(Path.Combine(_tmp, "e.jsonl")), Product, new HashSet<int>(), apply: true));
        var list = gh.Calls.Single(c => c[0] == "issue" && c[1] == "list");
        Assert.DoesNotContain("--search", list);
        Assert.Contains("all", list);
    }

    [Fact]
    public async Task A_dry_run_or_a_repo_without_a_plan_opens_nothing()
    {
        var dry = new Gh(Plan, "[]", "[]");
        var (next, url) = await MilestoneAhead.RunAsync(dry, new EventLog(Path.Combine(_tmp, "e.jsonl")), Product, new HashSet<int>(), apply: false);
        Assert.Equal(0, next?.Number);
        Assert.Null(url);
        Assert.DoesNotContain(dry.Calls, c => c[0] == "issue" && c[1] == "create");

        var none = new Gh("", "[]", "[]", planExit: 1);
        Assert.Equal((null, null), await MilestoneAhead.RunAsync(none, new EventLog(Path.Combine(_tmp, "e.jsonl")), Product, new HashSet<int>(), apply: true));
    }

    [Fact]
    public void A_product_plans_ahead_only_when_it_says_so_and_a_bad_value_is_refused()
    {
        var paths = FactoryPaths.Discover(AppContext.BaseDirectory);
        Assert.False(ProductRegistration.Load(paths, "household").PlanAhead);   // left out on purpose: the next milestone waits for Daniel
        var dir = Path.Combine(_tmp, "products", "shop");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "sandbox.env"), "REPOS=\"o/shop\"\nPLAN_AHEAD=\"yes\"\n");
        Assert.True(ProductRegistration.Load(new FactoryPaths(_tmp), "shop").PlanAhead);
        File.WriteAllText(Path.Combine(dir, "sandbox.env"), "REPOS=\"o/shop\"\nPLAN_AHEAD=\"maybe\"\n");
        Assert.Throws<FormatException>(() => ProductRegistration.Load(new FactoryPaths(_tmp), "shop"));
        File.WriteAllText(Path.Combine(dir, "sandbox.env"), "REPOS=\"o/shop\"\n");
        Assert.False(ProductRegistration.Load(new FactoryPaths(_tmp), "shop").PlanAhead);
    }
}
