using System.Text.Json.Nodes;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Factory.Core.Ui;
using Xunit;

namespace Factory.Core.Tests;

// ADR-060: one tick, one page and one set of brakes for every registered product.

public sealed class MultiProductTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private static readonly ModelsConfig Models = ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml"));
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly DashboardLimits Limits = new(40, 3, 15, 150);
    private static readonly IReadOnlyList<string> Order = ["planned", "refining", "critique", "ready", "in-dev", "in-review", "ready-to-merge", "needs-human"];
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-products-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    // ---------- the registered products ----------

    private FactoryPaths Root(params (string Name, string? Env)[] products)
    {
        var root = Path.Combine(_tmp, "root");
        Directory.CreateDirectory(Path.Combine(root, "factory", "config"));
        File.WriteAllText(Path.Combine(root, "factory", "config", "models.yml"), "");
        foreach (var (name, env) in products)
        {
            Directory.CreateDirectory(Path.Combine(root, "products", name));
            if (env is not null)
            {
                File.WriteAllText(Path.Combine(root, "products", name, "sandbox.env"), env);
            }
        }

        return FactoryPaths.Discover(root);
    }

    [Fact]
    public void Every_registered_product_is_listed_by_name()
    {
        var paths = Root(("shop", "REPOS=\"me/shop\"\n"), ("job-radar", "REPOS=\"me/job-radar\"\nMEMORY=8GiB\n"), ("notes", null));

        var all = ProductRegistration.All(paths);

        Assert.Equal(["job-radar", "shop"], all.Select(p => p.Name));   // a folder without sandbox.env isn't a product
        Assert.Equal("me/shop", all[1].MainRepo);
    }

    [Fact]
    public void A_broken_registration_is_left_out_and_said_the_others_load()
    {
        var paths = Root(("shop", "REPOS=\"me/shop\"\n"), ("bad", "REPOS=x/y;rm\n"), ("Upper", "REPOS=\"me/u\"\n"), ("twin", "REPOS=\"Me/Shop\"\n"));
        var errors = new List<string>();

        var all = ProductRegistration.All(paths, errors.Add);

        Assert.Equal(["shop"], all.Select(p => p.Name));
        Assert.Equal(3, errors.Count);
        Assert.Contains(errors, e => e.Contains("products/twin", StringComparison.Ordinal) && e.Contains("already products/shop", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("products/bad:", StringComparison.Ordinal));
    }

    [Fact]
    public void No_products_folder_is_no_products()
    {
        Assert.Empty(ProductRegistration.All(Root()));
    }

    [Theory]
    [InlineData("job-radar", true)]
    [InlineData("a", false)]
    [InlineData("Shop", false)]
    [InlineData("../x", false)]
    [InlineData("shop-2", true)]
    public void Product_names_are_checked_as_the_sandbox_script_checks_them(string name, bool valid) =>
        Assert.Equal(valid, ProductRegistration.IsValidName(name));

    [Theory]
    [InlineData("me/shop", true)]
    [InlineData("me/.", false)]
    [InlineData("me/..", false)]
    [InlineData("me/shop;x", false)]
    [InlineData("-me/shop", false)]
    [InlineData("shop", false)]
    public void Repo_names_are_owner_and_name(string repo, bool valid) =>
        Assert.Equal(valid, ProductRegistration.IsValidRepo(repo));

    // ---------- the tick's limits hold across products ----------

    private IReadOnlyList<TickStep> PlanWith(IReadOnlyList<string> others, int parallel, params OpenIssue[] issues) =>
        Tick.Plan("o/shop", issues, Rules, Models, new EventReader(Path.Combine(_tmp, "events.jsonl")),
            new TickState(new Dictionary<int, string>(), new Dictionary<int, string>(), parallel) { Others = others });

    [Fact]
    public void Stages_on_another_product_take_tick_parallel_slots()
    {
        var steps = PlanWith(["refiner", "reviewer"], 3, new OpenIssue(1, ["status:refining"]), new OpenIssue(2, ["status:critique"]));

        Assert.Equal([1], steps.Where(s => s.Role is not null).Select(s => s.Issue));
        var held = Assert.Single(steps, s => s.Issue == 2);
        Assert.Contains("tick_parallel", held.Reason, StringComparison.Ordinal);
        Assert.True(held.Passing);
    }

    [Fact]
    public void A_developer_on_another_product_counts_against_tick_max()
    {
        var steps = PlanWith(["developer", "developer", "developer"], 5, new OpenIssue(7, ["status:in-dev"]), new OpenIssue(9, ["status:refining"]));

        Assert.Equal([(9, "refiner")], steps.Where(s => s.Role is not null).Select(s => (s.Issue, s.Role)));
        Assert.Contains("tick_max", Assert.Single(steps, s => s.Issue == 7).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Same_issue_numbers_in_another_product_dont_make_an_issue_busy()
    {
        // only the roles of other products count, never their issue numbers
        var step = Assert.Single(PlanWith(["refiner"], 3, new OpenIssue(4, ["status:refining"])));

        Assert.Equal("refiner", step.Role);
    }

    // ---------- the log names the product ----------

    [Fact]
    public void Lines_name_the_product_and_the_issue()
    {
        var lines = new IssueLines();
        var log = new StringWriter();
        var w = lines.Wrap(log);

        w.WriteLine("plain");
        using (lines.ForProduct("job-radar"))
        {
            w.WriteLine("#4: running refiner");
            using (lines.For(4, "job-radar"))
            {
                w.WriteLine("refiner: a\nb");
            }
        }

        using (lines.For(9))
        {
            w.WriteLine("alone");
        }

        Assert.Equal(["plain", "job-radar: #4: running refiner", "job-radar#4 refiner: a", "job-radar#4 b", "#9 alone"],
            log.ToString().Replace("\r", "", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    // ---------- one page for every product ----------

    private static JsonObject E(string repo, int issue, string stage, string outcome, int minutesAgo, string? from = null, string? to = null, string? model = null, double? cost = null)
    {
        var e = new JsonObject
        {
            ["ts"] = Now.AddMinutes(-minutesAgo).ToString("O"),
            ["repo"] = repo,
            ["issue"] = issue,
            ["stage"] = stage,
            ["actor"] = stage,
            ["outcome"] = outcome,
        };
        if (from is not null)
        {
            e["from_status"] = from;
            e["to_status"] = to;
        }

        if (model is not null)
        {
            e["model"] = model;
        }

        if (cost is not null)
        {
            e["cost_usd"] = cost;
        }

        return e;
    }

    private static DashboardInput Input(string product, string repo, IReadOnlyList<StatusIssue> issues, IReadOnlyList<JsonObject> events,
        IReadOnlyList<TickStep>? plan = null, bool productPaused = false, IReadOnlyList<RunningStage>? running = null, IReadOnlyList<LiveRun>? runs = null,
        string? githubError = null) => new()
        {
            Repo = repo,
            Product = product,
            ProductPaused = productPaused,
            Now = Now,
            Issues = issues,
            Events = events,
            Plan = plan ?? [],
            Running = running ?? [],
            Runs = runs ?? [],
            TickRunning = true,
            StatusOrder = Order,
            Limits = Limits,
            GitHubRead = Now,
            GitHubError = githubError,
        };

    private static StatusIssue I(int n, string status, string title = "a ticket") => new(n, title, [$"status:{status}"]);

    [Fact]
    public void Every_products_waits_are_on_one_page_each_with_its_own_links()
    {
        var events = new List<JsonObject>
        {
            E("me/job-radar", 3, "spec_critic", "escalate", 30, "critique", "needs-human"),
            E("me/shop", 3, "reviewer", "escalate", 20, "in-review", "needs-human"),
        };

        var view = Dashboard.BuildAll([
            Input("job-radar", "me/job-radar", [I(3, "needs-human"), I(4, "refining")], events),
            Input("shop", "me/shop", [I(3, "needs-human")], events),
        ]);

        Assert.Equal([("job-radar", 3, "https://github.com/me/job-radar/issues/3"), ("shop", 3, "https://github.com/me/shop/issues/3")],
            view.WaitsForYou.Select(w => (w.Product, w.Issue, w.IssueUrl)));
        Assert.Equal("", view.Repo);   // several products: the page names each row's
        Assert.Equal(["job-radar", "shop"], view.Products.Select(p => p.Name));
        Assert.Equal([1, 1], view.Products.Select(p => p.WaitsForYou));
        Assert.Contains("2 wait", view.Overall.Headline, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failed_deploy_of_one_product_is_a_named_warning_and_the_newest_deploy_is_shown()
    {
        JsonObject Deploy(string repo, string outcome, int minutesAgo, string reason)
        {
            var e = E(repo, 9, Factory.Core.Deploy.DeployRun.Stage, outcome, minutesAgo);
            e["head_sha"] = "abcdef1234567890";
            e["reason"] = reason;
            return e;
        }

        var events = new List<JsonObject>
        {
            Deploy("me/job-radar", Factory.Core.Deploy.DeployRun.OnFailed, 30, "smoke tests failed"),
            Deploy("me/shop", Factory.Core.Deploy.DeployRun.OnHealthy, 5, "live in production"),
        };

        var view = Dashboard.BuildAll([Input("job-radar", "me/job-radar", [], events), Input("shop", "me/shop", [], events)]);

        Assert.Contains("job-radar: last deploy: smoke tests failed", view.Overall.Warnings);
        Assert.DoesNotContain(view.Overall.Warnings, w => w.StartsWith("shop", StringComparison.Ordinal));
        Assert.Equal("deployed", view.Deploy!.State);
        Assert.Contains("last deploy: smoke tests failed", Dashboard.BuildAll([Input("job-radar", "me/job-radar", [], events)]).Overall.Warnings);
    }

    [Fact]
    public void The_tickets_keep_the_status_order_across_products()
    {
        var view = Dashboard.BuildAll([
            Input("job-radar", "me/job-radar", [I(4, "in-dev"), I(5, "planned")], []),
            Input("shop", "me/shop", [I(1, "refining"), I(2, "in-dev")], []),
        ]);

        Assert.Equal([("planned", "job-radar", 5), ("refining", "shop", 1), ("in-dev", "job-radar", 4), ("in-dev", "shop", 2)],
            view.Pipeline.Select(r => (r.Status, r.Product, r.Issue)));
        Assert.All(view.Pipeline, r => Assert.StartsWith($"https://github.com/me/{r.Product}/issues/", r.IssueUrl, StringComparison.Ordinal));
    }

    [Fact]
    public void Events_are_newest_first_with_each_products_and_the_factory_wide_ones()
    {
        var events = new List<JsonObject>
        {
            E("me/job-radar", 4, "refiner", "done", 30, model: "m", cost: 0.5),
            E(Dashboard.FactoryWide, 0, Tick.Ui, "paused", 20),
            E("me/shop", 1, "refiner", "done", 10, model: "m", cost: 0.25),
            E("o/unregistered", 1, "refiner", "done", 5, model: "m", cost: 9),
        };

        var view = Dashboard.BuildAll([
            Input("job-radar", "me/job-radar", [], events),
            Input("shop", "me/shop", [], events),
        ]);

        Assert.Equal([("shop", "refiner"), ("", Tick.Ui), ("job-radar", "refiner")], view.Events.Select(e => (e.Product, e.Stage)));
        Assert.Equal("you paused the factory (UI)", view.Events[1].Text);
        Assert.Equal(3, view.Health.RunsToday);   // ADR-093: every run counts toward the daily limit, an unregistered repo's too
        Assert.Equal(0.75, view.Health.CostToday, 6);
    }

    [Fact]
    public void A_paused_product_is_a_warning_and_its_due_stages_wait_for_its_resume()
    {
        var view = Dashboard.BuildAll([
            Input("job-radar", "me/job-radar", [I(4, "refining")], [], plan: [new TickStep(4, "refiner", "status:refining")], productPaused: true),
            Input("shop", "me/shop", [I(1, "refining")], [], plan: [new TickStep(1, "refiner", "status:refining")]),
        ]);

        Assert.Contains(view.Overall.Warnings, w => w.StartsWith("job-radar is paused", StringComparison.Ordinal));
        Assert.DoesNotContain(view.Overall.Warnings, w => w.StartsWith("shop", StringComparison.Ordinal));
        Assert.Contains("once job-radar is resumed", view.Pipeline.Single(r => r.Product == "job-radar").Why, StringComparison.Ordinal);
        Assert.Contains("next round", view.Pipeline.Single(r => r.Product == "shop").Why, StringComparison.Ordinal);
        Assert.Equal([true, false], view.Products.Select(p => p.Paused));
    }

    [Fact]
    public void Runs_and_github_errors_carry_their_product()
    {
        var since = Now.AddMinutes(-5);
        var run = new LiveRun { Issue = 2, Role = "developer", Model = "m", Started = since, LastWrite = Now, Product = "shop" };

        var view = Dashboard.BuildAll([
            Input("job-radar", "me/job-radar", [], [], githubError: "gh failed: 502"),
            Input("shop", "me/shop", [I(2, "in-dev")], [], running: [new RunningStage(2, "developer", since, "shop")], runs: [run]),
        ]);

        var agent = Assert.Single(view.Agents);
        Assert.Equal(("shop", true), (agent.Product, agent.Running));
        Assert.Equal(1, view.Health.Running);
        Assert.Equal("job-radar: gh failed: 502", view.GitHubError);
        Assert.Equal(("running", "shop"), (view.Pipeline.Single().State, view.Pipeline.Single().Product));
    }

    [Fact]
    public void One_product_keeps_its_repo_on_the_view()
    {
        var view = Dashboard.BuildAll([Input("shop", "me/shop", [I(1, "refining")], [])]);

        Assert.Equal("me/shop", view.Repo);
        Assert.Equal("shop", view.Pipeline.Single().Product);
        Assert.Throws<ArgumentException>(() => Dashboard.BuildAll([]));
    }

    // ---------- the daily summary ----------

    [Fact]
    public void The_summary_counts_each_products_runs_cost_and_waits_by_name()
    {
        var products = new[] { new ProductRegistration("job-radar", ["me/job-radar"]), new ProductRegistration("shop", ["me/shop"]) };
        var runs = new[]
        {
            E("me/job-radar", 1, "refiner", "done", 50, model: "m", cost: 0.5),
            E("Me/Job-Radar", 2, "spec_critic", "escalate", 40, model: "m", cost: 0.25),
            E("me/shop", 1, "developer", "needs_human", 30, model: "m"),
            E("o/other", 1, "refiner", "done", 20, model: "m"),
            E(Dashboard.FactoryWide, 0, Tick.Ui, "paused", 10),
        };

        Assert.Equal(["Per product:", "- job-radar: 2 run(s), $0.75, 1 for you", "- o/other: 1 run(s), $0.00", "- shop: 1 run(s), $0.00, 1 for you"],
            ProductSummary.Lines(runs, products));
        Assert.Empty(ProductSummary.Lines([E(Dashboard.FactoryWide, 0, Tick.Ui, "paused", 10)], products));
        Assert.Equal("shop", ProductSummary.NameOf("me/shop", products));
    }

    [Fact]
    public void A_run_file_names_its_product()
    {
        var run = LiveRun.Parse(["""{"type":"factory_run","ts":"2026-12-14T11:40:00Z","product":"job-radar","issue":9,"role":"developer","model":"m","attempt":1}"""], Now);
        var odd = LiveRun.Parse(["""{"type":"factory_run","ts":"2026-12-14T11:40:00Z","product":"../x","issue":9,"role":"developer","model":"m","attempt":1}"""], Now);

        Assert.Equal("job-radar", run.Product);
        Assert.Equal("", odd.Product);
    }
}
