using System.Text.Json.Nodes;
using Factory.Core.Attention;
using Factory.Core.Friction;
using Factory.Core.GitHub;
using Factory.Core.Stages;
using Xunit;

namespace Factory.Core.Tests;

// The factory's judge of its own logs (ADR-057): detectors over events.jsonl, the fingerprints, the
// dedupe against the issues the factory's account opened, and the daily cap. No model, no network.

public sealed class FrictionDetectorTests
{
    internal static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);

    internal static FrictionConfig Config() => FrictionConfig.Load(Path.Combine(Paths.Config, "friction.yml"));

    internal static BudgetsConfig Budgets() => BudgetsConfig.Load(Path.Combine(Paths.Config, "budgets.yml"));

    private static int _ids;

    /// <summary>One event line, an id of its own; a model run when <paramref name="model"/> is given.</summary>
    internal static JsonObject E(double hoursAgo, string stage, string outcome, string? model = null, int issue = 7, string? error = null,
        string? to = null, double? cost = null, string actor = "", string repo = "o/shop", string? trace = null)
    {
        var e = new JsonObject
        {
            ["id"] = $"ev-{Interlocked.Increment(ref _ids)}",
            ["ts"] = Now.AddHours(-hoursAgo).ToString("O"),
            ["repo"] = repo,
            ["issue"] = issue,
            ["stage"] = stage,
            ["actor"] = actor.Length > 0 ? actor : model is null ? "system" : stage,
            ["outcome"] = outcome,
        };
        if (model is not null)
        {
            e["model"] = model;
        }

        if (error is not null)
        {
            e["error"] = error;
        }

        if (to is not null)
        {
            e["to_status"] = to;
        }

        if (cost is not null)
        {
            e["cost_usd"] = cost;
        }

        if (trace is not null)
        {
            e["trace_id"] = trace;
        }

        return e;
    }

    private static IReadOnlyList<Finding> Find(params JsonObject[] events) => Detectors.Find(events, Config(), Budgets(), JudgeWorld.Empty, Now);

    private static IReadOnlyList<Finding> FindFor(string[] repos, params JsonObject[] events) => Detectors.Find(events, Config(), Budgets(),
        JudgeWorld.Empty with { Repos = new HashSet<string>(repos, StringComparer.OrdinalIgnoreCase) }, Now);

    [Fact]
    public void A_retired_product_s_events_are_no_friction_and_the_others_still_count()
    {
        JsonObject[] events =
        [
            .. Enumerable.Range(1, 5).Select(i => E(i, "developer", "escalate", to: "needs-human", repo: "o/retired")),
            .. Enumerable.Range(1, 4).Select(i => E(i, "developer", "escalate", to: "needs-human", repo: "O/Shop")),   // GitHub names ignore case
            E(6, "developer", "escalate", to: "needs-human", repo: ""),   // no repo: the factory's own
        ];

        Assert.Equal(10, Assert.Single(Find(events), f => f.Detector == Detectors.Escalation).Count);   // no list of repos: every event

        var found = Assert.Single(FindFor(["o/shop"], events), f => f.Detector == Detectors.Escalation);
        Assert.Equal(5, found.Count);
        Assert.DoesNotContain(found.Evidence, e => e.Repo == "o/retired");
        Assert.DoesNotContain(FindFor(["o/other"], events), f => f.Over);
    }

    [Fact]
    public void A_retired_product_s_failures_make_no_breaker_episode()
    {
        JsonObject[] events =
        [
            .. Enumerable.Range(0, 6).Select(i => E(1.5 + (i * 0.01), "refiner", "needs_human", "m", issue: i + 1, error: "timed out after 10 min", repo: "o/retired")),
            .. Enumerable.Range(0, 12).Select(i => E(1.2 + (i * 0.01), "refiner", "done", "m", issue: i + 1)),
        ];

        Assert.Equal(1, Assert.Single(Find(events), f => f.Detector == Detectors.Breaker).Count);
        Assert.Equal(0, Assert.Single(FindFor(["o/shop"], events), f => f.Detector == Detectors.Breaker).Count);
    }

    [Fact]
    public void Leaving_out_a_retired_product_s_good_runs_invents_no_breaker_episode()
    {
        // 3 of 12 runs failed in the product that stays, 3 of 42 in all: the breaker never tripped
        JsonObject[] shop =
        [
            .. Enumerable.Range(0, 3).Select(i => E(1.2 + (i * 0.01), "refiner", "needs_human", "m", issue: i + 1, error: "timed out after 10 min")),
            .. Enumerable.Range(0, 9).Select(i => E(1.3 + (i * 0.01), "refiner", "done", "m", issue: i + 10)),
        ];
        JsonObject[] retired = [.. Enumerable.Range(0, 30).Select(i => E(1.4 + (i * 0.01), "refiner", "done", "m", issue: i + 1, repo: "o/retired"))];

        Assert.Equal(1, Assert.Single(FindFor(["o/shop"], shop), f => f.Detector == Detectors.Breaker).Count);
        Assert.Equal(0, Assert.Single(FindFor(["o/shop"], [.. retired, .. shop]), f => f.Detector == Detectors.Breaker).Count);
    }

    [Fact]
    public void The_registered_repos_are_every_product_s_and_the_factory_s_and_none_when_a_registration_is_broken()
    {
        var root = Directory.CreateTempSubdirectory("factory-judge-").FullName;
        try
        {
            void Write(string path, string text)
            {
                var file = Path.Combine(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, text);
            }

            var paths = new FactoryPaths(root);
            Write("products/shop/sandbox.env", "REPOS=\"o/shop o/shop-web\"\n");

            var repos = JudgeWorld.RegisteredRepos(paths, "o/factory");
            Assert.NotNull(repos);
            Assert.Equal(["o/factory", "o/shop", "o/shop-web"], repos.Order(StringComparer.Ordinal));

            Write("products/typo/sandbox.env", "REPO=\"o/typo\"\n");
            Assert.Null(JudgeWorld.RegisteredRepos(paths, "o/factory"));   // judge everything rather than hide a product
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("timed out after 10 min (budgets.yml timeouts_minutes.refine)", "timeout")]
    [InlineData("no valid output after 2 attempts: /a: bad", "invalid_output")]
    [InlineData("the answer contains no JSON object", "invalid_output")]
    [InlineData("pi's provider stopped with error: upstream (status 429, said: limit)", "throttled")]
    [InlineData("pi's provider stopped with error: auth status output", "provider_error")]
    [InlineData("pi exited 1: boom", "pi_exit")]
    [InlineData("couldn't start pi: E2BIG", "pi_start")]
    [InlineData("model x/y isn't listed by `pi --list-models`", "model_unlisted")]
    [InlineData("something new", "other")]
    [InlineData(null, "unknown")]
    public void A_failed_run_s_cause_comes_from_the_executor_s_own_error(string? error, string cause) =>
        Assert.Equal(cause, Detectors.Cause(error));

    [Fact]
    public void Failed_runs_group_by_stage_and_cause_and_crashes_count_apart()
    {
        var found = Find(
            E(1, "refiner", "needs_human", "m", error: "no valid output after 2 attempts: x"),
            E(2, "refiner", "needs_human", "m", error: "no valid output after 2 attempts: y"),
            E(3, "refiner", "needs_human", "m", error: "the answer contains no JSON object"),
            E(4, "refiner", "needs_human", "m", error: "timed out after 10 min"),
            E(5, "refiner", "done", "m"),
            E(6, "developer", "crashed"),
            E(7, "developer", "crashed"));

        var invalid = Assert.Single(found, f => f.Fingerprint == "stage-failure:refiner:invalid_output");
        Assert.Equal(3, invalid.Count);
        Assert.True(invalid.Over);
        Assert.Equal(1, Assert.Single(found, f => f.Fingerprint == "stage-failure:refiner:timeout").Count);
        Assert.Equal(2, Assert.Single(found, f => f.Fingerprint == "stage-failure:developer:crashed").Count);
        Assert.DoesNotContain(found, f => f.Fingerprint.Contains("done", StringComparison.Ordinal));
    }

    [Fact]
    public void The_move_a_failed_run_made_isn_t_a_second_failure()
    {
        // the run's own event names its model; the system's move to needs-human after it doesn't
        var found = Find(
            E(1, "refiner", "needs_human", "m", error: "timed out after 10 min"),
            E(1, "refiner", "no_output", to: "needs-human"));

        Assert.Equal(1, Assert.Single(found, f => f.Detector == Detectors.StageFailure).Count);
        Assert.DoesNotContain(found, f => f.Detector == Detectors.Escalation);
    }

    [Fact]
    public void Escalations_group_by_stage_and_outcome()
    {
        var found = Find(
            E(1, "reviewer", "escalate", to: "needs-human", actor: "reviewer"),
            E(2, "reviewer", "escalate", to: "needs-human", actor: "reviewer"),
            E(3, "reviewer", "escalate", to: "needs-human", actor: "reviewer"),
            E(4, "reviewer", "escalate", to: "needs-human", actor: "reviewer"),
            E(5, "refiner", "escalate", to: "needs-human", actor: "refiner"),
            E(6, "reviewer", "escalate", "m"));   // the run itself, no move

        var reviewer = Assert.Single(found, f => f.Fingerprint == "escalation:reviewer:escalate");
        Assert.Equal(4, reviewer.Count);
        Assert.True(reviewer.Over);
        Assert.False(Assert.Single(found, f => f.Fingerprint == "escalation:refiner:escalate").Over);
    }

    private static JsonObject Move(double hoursAgo, string stage, string outcome, string? from, string actor, int issue = 7)
    {
        var e = E(hoursAgo, stage, outcome, to: "needs-human", actor: actor, issue: issue);
        if (from is not null)
        {
            e["from_status"] = from;
        }

        return e;
    }

    [Fact]
    public void A_plan_waiting_for_its_approve_is_no_escalation()
    {
        var found = Find([.. Enumerable.Range(1, 5).Select(i => Move(i, "plan_critic", "approve", "plan-review", "plan_critic", issue: i))]);

        Assert.DoesNotContain(found, f => f.Fingerprint == "escalation:plan_critic:approve");
    }

    [Fact]
    public void A_design_waiting_for_its_approve_is_no_escalation()
    {
        var found = Find([.. Enumerable.Range(1, 5).Select(i => Move(i, "ux_designer", "done", "design", "ux_designer", issue: i))]);

        Assert.DoesNotContain(found, f => f.Fingerprint == "escalation:ux_designer:done");
    }

    [Fact]
    public void Escalations_of_the_plan_critic_and_the_ux_designer_still_count()
    {
        var found = Find(
        [
            .. Enumerable.Range(1, 4).Select(i => Move(i, "plan_critic", "escalate", "plan-review", "plan_critic", issue: i)),
            .. Enumerable.Range(1, 4).Select(i => Move(i, "ux_designer", "escalate", "design", "ux_designer", issue: i)),
        ]);

        var plan = Assert.Single(found, f => f.Fingerprint == "escalation:plan_critic:escalate");
        var design = Assert.Single(found, f => f.Fingerprint == "escalation:ux_designer:escalate");
        Assert.Equal((4, true), (plan.Count, plan.Over));
        Assert.Equal((4, true), (design.Count, design.Over));
    }

    [Fact]
    public void An_approve_move_that_misses_adr_128_s_rule_in_one_field_still_counts()
    {
        JsonObject[] nearMisses =
        [
            Move(1, "plan_critic", "approve", null, "plan_critic", issue: 1),
            Move(2, "plan_critic", "approve", "idea", "plan_critic", issue: 2),
            Move(3, "plan_critic", "approve", "plan-review", "system", issue: 3),
        ];

        var found = Find(nearMisses);

        Assert.All(nearMisses, e => Assert.False(Factory.Core.Ui.Metrics.IsRequiredApproval(e)));
        Assert.Equal(3, Assert.Single(found, f => f.Fingerprint == "escalation:plan_critic:approve").Count);
    }

    [Fact]
    public void Loops_that_ran_out_count_per_stage()
    {
        var found = Find(E(1, "reviewer", "rounds_out", issue: 1), E(2, "reviewer", "rounds_out", issue: 2), E(3, "spec_critic", "rounds_out"));

        Assert.Equal(2, Assert.Single(found, f => f.Fingerprint == "rounds-out:reviewer").Count);
        Assert.Equal(1, Assert.Single(found, f => f.Fingerprint == "rounds-out:spec_critic").Count);
    }

    [Fact]
    public void A_breaker_episode_counts_once_however_long_it_holds()
    {
        // budgets.yml: above 20% of at least 10 runs in the hour before a run trips the breaker; each failure on its own issue
        var events = new List<JsonObject>();
        for (var i = 0; i < 11; i++)
        {
            events.Add(E(30 - (i * 0.1), "refiner", i < 4 ? "needs_human" : "done", "m", issue: i, error: "timed out after 1 min"));
        }

        events.Add(E(20, "refiner", "done", "m"));   // a quiet hour later: the episode is over
        for (var i = 0; i < 11; i++)
        {
            events.Add(E(10 - (i * 0.1), "developer", "crashed", issue: i));
        }

        var breaker = Assert.Single(Find([.. events]), f => f.Detector == Detectors.Breaker);
        Assert.Equal(2, breaker.Count);
        Assert.Equal("breaker:stage-failure-rate", breaker.Fingerprint);
    }

    [Fact]
    public void No_breaker_when_too_few_runs_failed()
    {
        var breaker = Assert.Single(Find(E(1, "refiner", "needs_human", "m"), E(1.1, "refiner", "done", "m")), f => f.Detector == Detectors.Breaker);
        Assert.Equal(0, breaker.Count);
    }

    [Fact]
    public void Runs_with_every_call_counted_are_not_outliers_next_to_older_ones()
    {
        // ADR-139: six old runs at the last call's cost, then runs counted whole
        var events = Enumerable.Range(0, 6).Select(i => E(i + 10 + 1, "reviewer", "done", "m", cost: 0.1)).ToList();
        for (var i = 0; i < 6; i++)
        {
            var e = E(i + 1, "reviewer", "done", "m", cost: 2);
            e["load"] = 1000.0;
            events.Add(e);
        }

        Assert.DoesNotContain(Find([.. events]), f => f.Fingerprint == "cost-outlier:reviewer" && f.Count > 0);
    }

    [Fact]
    public void A_run_costing_far_over_its_stage_s_median_is_an_outlier()
    {
        var events = Enumerable.Range(0, 6).Select(i => E(i + 1, "reviewer", "done", "m", cost: 0.10)).ToList();
        events.Add(E(10, "reviewer", "done", "m", cost: 0.50));
        events.Add(E(11, "reviewer", "done", "m", cost: 0.29));   // under 3 × 0.10

        var outlier = Assert.Single(Find([.. events]), f => f.Fingerprint == "cost-outlier:reviewer");
        Assert.Equal(1, outlier.Count);
        Assert.Contains("median of $0.100 over 8 runs", outlier.Explanation, StringComparison.Ordinal);
    }

    private static JsonObject On(string repo, JsonObject e)
    {
        e["repo"] = repo;
        return e;
    }

    [Fact]
    public void A_big_products_runs_are_no_outliers_next_to_a_small_ones()
    {
        // ADR-168: the small product's at $0.05 and the factory's own at $0.83 and up
        var events = Enumerable.Range(0, 8).Select(i => On("o/small", E(i + 1, "refiner", "done", "m", cost: 0.05)))
            .Concat(Enumerable.Range(0, 6).Select(i => On("o/big", E(i + 20, "refiner", "done", "m", cost: 0.83)))).ToList();

        var finding = Assert.Single(Find([.. events]), f => f.Fingerprint == "cost-outlier:refiner");

        Assert.Equal(0, finding.Count);
        Assert.Contains("median of $0.830 over 6 runs on o/big with m; $0.050 over 8 runs on o/small with m:", finding.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void A_fallback_models_runs_are_no_outliers_next_to_the_usual_models()
    {
        // ADR-169: Codex hit its limit, so three refiner runs went to a model that costs ten times more
        var events = Enumerable.Range(0, 11).Select(i => E(i + 10, "refiner", "done", "codex", cost: 0.06))
            .Concat(Enumerable.Range(0, 3).Select(i => E(i + 1, "refiner", "done", "opus", cost: 0.63))).ToList();
        events.Add(E(30, "refiner", "done", "codex", cost: 0.30));

        var finding = Assert.Single(Find([.. events]), f => f.Fingerprint == "cost-outlier:refiner");

        Assert.Equal("$0.300, 5.0× median", Assert.Single(finding.Evidence).Detail);
        Assert.Contains("over 12 runs", finding.Explanation, StringComparison.Ordinal);
        Assert.DoesNotContain("opus", finding.Explanation, StringComparison.Ordinal);   // too few runs for a median
    }

    [Fact]
    public void Each_products_outliers_are_measured_against_its_own_median_in_one_finding()
    {
        var events = Enumerable.Range(0, 6).Select(i => On("o/small", E(i + 1, "refiner", "done", "m", cost: 0.05)))
            .Concat(Enumerable.Range(0, 6).Select(i => On("o/big", E(i + 20, "refiner", "done", "m", cost: 0.80)))).ToList();
        events.Add(On("o/small", E(40, "refiner", "done", "m", cost: 0.50)));   // under the big product's median, ten times its own
        events.Add(On("o/big", E(41, "refiner", "done", "m", cost: 3.20)));
        events.Add(On("o/new", E(42, "refiner", "done", "m", cost: 9)));        // one run: nothing to compare it with

        var finding = Assert.Single(Find([.. events]), f => f.Fingerprint == "cost-outlier:refiner");

        Assert.Equal(["$3.200, 4.0× median", "$0.500, 10.0× median"], finding.Evidence.Select(e => e.Detail));
    }

    // a reviewer run with every number ADR-139 events carry
    private static JsonObject Costed(double hoursAgo, double cost, string? error = null, string outcome = "done")
    {
        var e = E(hoursAgo, "reviewer", outcome, "m", cost: cost, error: error);
        e["load"] = 520_000.0;
        e["tokens_in"] = 412_345L;
        e["tokens_out"] = 8_123L;
        e["duration_ms"] = 894_000L;
        return e;
    }

    private static Finding Outliers(params JsonObject[] outliers) =>
        Assert.Single(Find([.. Enumerable.Range(0, 6).Select(i => Costed(i + 1, 0.10)), .. outliers]), f => f.Fingerprint == "cost-outlier:reviewer");

    [Fact]
    public void A_cost_outlier_s_evidence_shows_the_run_s_cost_ratio_tokens_use_and_duration()
    {
        var detail = Assert.Single(Outliers(Costed(10, 0.50)).Evidence).Detail;

        Assert.Equal("$0.500, 5.0× median, 412,345 in / 8,123 out, weighted use 520k, 14.9 min", detail);
    }

    [Fact]
    public void A_cost_outlier_s_ratio_is_to_the_median_its_explanation_shows()
    {
        var finding = Outliers(Costed(10, 0.50));

        Assert.Contains("median of $0.100", finding.Explanation, StringComparison.Ordinal);
        Assert.StartsWith("$0.500, 5.0× median", finding.Evidence[0].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_cost_outlier_from_before_every_call_was_counted_shows_cost_and_ratio_only()
    {
        // no event in this window has a load, so the old runs are compared among themselves (ADR-139)
        var events = Enumerable.Range(0, 6).Select(i => E(i + 1, "reviewer", "done", "m", cost: 0.10)).ToList();
        events.Add(E(10, "reviewer", "done", "m", cost: 0.50));

        var outlier = Assert.Single(Find([.. events]), f => f.Fingerprint == "cost-outlier:reviewer");

        Assert.Equal("$0.500, 5.0× median", Assert.Single(outlier.Evidence).Detail);
    }

    [Fact]
    public void A_timed_out_cost_outlier_shows_its_numbers_then_its_error()
    {
        var detail = Assert.Single(Outliers(Costed(10, 0.50, error: "timed out after 15 min (budgets.yml timeouts_minutes.review)", outcome: "needs_human")).Evidence).Detail!;

        Assert.StartsWith("$0.500, 5.0× median, 412,345 in / 8,123 out, weighted use 520k, 14.9 min", detail, StringComparison.Ordinal);
        Assert.EndsWith(": timed out after 15 min (budgets.yml timeouts_minutes.review)", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", detail, StringComparison.Ordinal);
        Assert.True(detail.Length <= Detectors.DetailMax);
    }

    [Fact]
    public void A_cost_outlier_s_long_error_is_masked_and_cut_after_its_numbers()
    {
        var token = string.Concat("ghp_", "abcdefghijklmnopqrstuvwxyz", "0123456789");
        var detail = Assert.Single(Outliers(Costed(10, 0.50, error: $"boom\nGH_TOKEN={token} " + new string('x', 400))).Evidence).Detail!;

        Assert.StartsWith("$0.500, 5.0× median", detail, StringComparison.Ordinal);
        Assert.Contains("boom", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", detail, StringComparison.Ordinal);
        Assert.DoesNotContain(token, detail, StringComparison.Ordinal);
        Assert.True(detail.Length <= Detectors.DetailMax);
    }

    [Fact]
    public void Other_detectors_evidence_keeps_the_event_s_own_text()
    {
        var failure = Assert.Single(Find(E(1, "refiner", "needs_human", "m", error: "timed out after 10 min", cost: 5)), f => f.Detector == Detectors.StageFailure);

        Assert.Equal("timed out after 10 min", Assert.Single(failure.Evidence).Detail);
    }

    // ADR-132: a run whose first answer the schema rejected, as StageRunner records it
    private static JsonObject Rejected(double hoursAgo, string stage, string errors)
    {
        var e = E(hoursAgo, stage, "done", "m");
        e["attempt"] = 2;
        e["rejected"] = errors;
        return e;
    }

    [Fact]
    public void A_stage_whose_answers_often_break_the_schema_is_a_finding_naming_the_rules_it_breaks()
    {
        var events = Enumerable.Range(0, 6).Select(i => E(i + 1, "refiner", "done", "m")).ToList();
        events.Add(Rejected(10, "refiner", "/assumptions/3: maxLength: Value should be at most 400 characters (yours has 459; rewrite it to at most 320 characters, shorter rather than cut off)"));
        events.Add(Rejected(11, "refiner", "/assumptions/0: maxLength: Value should be at most 400 characters; /open_questions/0/recommended: minimum: 0 should be at least 1"));
        events.Add(Rejected(12, "refiner", "/assumptions/7: maxLength: Value should be at most 400 characters"));
        events.Add(Rejected(13, "refiner", "/problem: maxLength: Value should be at most 1500 characters"));
        events.Add(Rejected(14, "refiner", "/assumptions/1: maxLength: Value should be at most 400 characters"));

        var finding = Assert.Single(Find([.. events]), f => f.Fingerprint == "rejected-output:refiner");

        Assert.True(finding.Over);
        Assert.Equal(5, finding.Count);
        Assert.Contains("45%", finding.Title, StringComparison.Ordinal);
        Assert.Contains("`/assumptions/N: maxLength: Value should be at most 400 characters` (4)", finding.Explanation, StringComparison.Ordinal);
        Assert.DoesNotContain("yours has", finding.Explanation, StringComparison.Ordinal);
        Assert.All(finding.Evidence, e => Assert.NotNull(e.Detail));
    }

    // ADR-146: runs of a stage with a weighted use each, one an hour from the given age
    private static IEnumerable<JsonObject> Uses(string stage, double hoursAgo, params double[] loads) => loads.Select((load, i) =>
    {
        var e = E(hoursAgo + i, stage, "done", "m");
        e["load"] = load;
        return e;
    });

    [Fact]
    public void A_stage_whose_typical_run_grew_is_a_finding_and_a_steady_one_with_a_dear_run_isn_t()
    {
        double[] old = [100_000, 100_000, 100_000, 100_000, 100_000, 100_000, 100_000, 100_000];
        var found = Find([
            .. Uses("developer", 100, old), .. Uses("developer", 1, 170_000, 160_000, 160_000, 180_000, 160_000, 160_000, 90_000, 90_000),
            .. Uses("reviewer", 100, old), .. Uses("reviewer", 1, 100_000, 110_000, 100_000, 110_000, 100_000, 100_000, 100_000, 900_000),
        ]);

        var grew = Assert.Single(found, f => f.Fingerprint == "use-growth:developer");
        Assert.True(grew.Over);
        Assert.Equal(6, grew.Count);
        Assert.Contains("from 100k over 8 runs to 160k over 8 runs", grew.Explanation, StringComparison.Ordinal);
        Assert.Equal("weighted use 160k", grew.Evidence[0].Detail);
        Assert.Equal(0, Assert.Single(found, f => f.Fingerprint == "use-growth:reviewer").Count);
    }

    [Fact]
    public void Growth_needs_enough_runs_on_both_sides_that_count_every_model_call()
    {
        double[] grown = [300_000, 300_000, 300_000, 300_000, 300_000, 300_000, 300_000, 300_000];
        var unweighed = Enumerable.Range(0, 20).Select(i => E(100 + i, "planner", "done", "m", cost: 0.1));

        Assert.DoesNotContain(Find([.. Uses("refiner", 100, 100_000, 100_000), .. Uses("refiner", 1, grown), .. unweighed, .. Uses("planner", 1, grown)]),
            f => f.Detector == Detectors.UseGrowth);
    }

    [Theory]
    [InlineData("factor: 1.5, min_runs: 8, days: 4", "factor: 1, min_runs: 8, days: 4")]
    [InlineData("factor: 1.5, min_runs: 8, days: 4", "factor: 1.5, min_runs: 2, days: 4")]
    [InlineData("factor: 1.5, min_runs: 8, days: 4", "factor: 1.5, min_runs: 8, days: 0")]
    public void A_growth_limit_that_would_always_or_never_fire_stops_the_config(string good, string bad)
    {
        var yaml = File.ReadAllText(Path.Combine(Paths.Config, "friction.yml"));

        Assert.Throws<FormatException>(() => FrictionConfig.Parse(yaml.Replace(good, bad, StringComparison.Ordinal)));
    }

    [Fact]
    public void A_few_rejections_among_many_runs_are_no_finding()
    {
        var events = Enumerable.Range(0, 30).Select(i => E(i + 1, "developer", "done", "m")).ToList();
        events.AddRange(Enumerable.Range(0, 5).Select(i => Rejected(40 + i, "developer", "/title: maxLength: Value should be at most 72 characters")));

        var finding = Assert.Single(Find([.. events]), f => f.Fingerprint == "rejected-output:developer");

        Assert.False(finding.Over);
        Assert.Equal(0, finding.Count);
    }

    [Fact]
    public void A_retry_recorded_before_the_rejected_field_is_not_counted()
    {
        // ADR-132: older events ran before ADR-130 and ADR-131 changed what is rejected
        var events = Enumerable.Range(0, 5).Select(i => E(i + 1, "planner", "done", "m")).ToList();
        events.AddRange(Enumerable.Range(0, 5).Select(i =>
        {
            var e = E(10 + i, "planner", "done", "m");
            e["attempt"] = 2;
            return e;
        }));

        Assert.DoesNotContain(Find([.. events]), f => f.Detector == Detectors.RejectedOutput);
    }

    [Fact]
    public void A_stage_with_too_few_costed_runs_has_no_median_to_judge()
    {
        var events = new[] { E(1, "planner", "done", "m", cost: 0.1), E(2, "planner", "done", "m", cost: 9) };
        Assert.DoesNotContain(Find(events), f => f.Detector == Detectors.CostOutlier);
    }

    [Fact]
    public void An_issue_stuck_in_a_stage_status_is_found_and_one_waiting_for_daniel_isn_t()
    {
        var world = new JudgeWorld(
            new Dictionary<string, IReadOnlyList<OpenIssue>>(StringComparer.Ordinal)
            {
                ["o/shop"] = [new OpenIssue(12, ["status:in-dev"], Now.AddDays(-3)), new OpenIssue(13, ["status:needs-human"], Now.AddDays(-9)), new OpenIssue(14, ["status:in-dev"], Now.AddHours(-1))],
            },
            new HashSet<string>(StringComparer.Ordinal) { "refining", "critique", "in-dev", "in-review" });

        var stuck = Detectors.Find([], Config(), Budgets(), world, Now).Where(f => f.Detector == Detectors.Stuck).ToList();

        var only = Assert.Single(stuck);
        Assert.Equal("stuck:o/shop#12:in-dev", only.Fingerprint);
        Assert.True(only.Over);
    }

    [Fact]
    public void Inputs_the_injection_gate_stopped_count_per_stage()
    {
        var found = Find(E(1, "issue_chat", "gate_suspected"), E(2, "issue_chat", "gate_suspected"), E(3, "injection_gate", "suspected"), E(4, "injection_gate", "clean"));

        Assert.Equal(2, Assert.Single(found, f => f.Fingerprint == "gate-refused:issue_chat").Count);
        Assert.Equal(1, Assert.Single(found, f => f.Fingerprint == "gate-refused:injection_gate").Count);
    }

    [Fact]
    public void Only_the_window_counts_and_the_judge_s_own_lines_and_waits_never_do()
    {
        var found = Find(
            E(24 * 8, "reviewer", "rounds_out"),     // before the 7-day window
            E(1, "reviewer", "rounds_out"),
            E(1, Detectors.JudgeStage, "rounds_out"),
            E(1, "tick", "waits"));

        Assert.Equal(1, Assert.Single(found, f => f.Detector == Detectors.RoundsOut).Count);
    }

    [Fact]
    public void Evidence_text_is_masked_and_kept_on_one_line()
    {
        var e = Detectors.ToEvidence(E(1, "refiner", "needs_human", "m", error: "boom\nGH_TOKEN=ghp_abcdefghijklmnopqrstuvwxyz0123456789 " + new string('x', 400)));

        Assert.DoesNotContain("\n", e.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_abcdefghijklmnopqrstuvwxyz0123456789", e.Detail, StringComparison.Ordinal);
        Assert.True(e.Detail!.Length <= Detectors.DetailMax);
    }

    [Fact]
    public void A_line_without_an_id_still_gets_a_stable_one()
    {
        var e = E(1, "refiner", "done");
        e.Remove("id");
        Assert.Equal(Detectors.ToEvidence(e).Id, Detectors.ToEvidence(e).Id);
        Assert.StartsWith("refiner@", Detectors.ToEvidence(e).Id, StringComparison.Ordinal);
    }
}

public sealed class FrictionIssueTests
{
    private static readonly DateTimeOffset Now = FrictionDetectorTests.Now;

    private static Finding Finding(string fp, int count, int min = 3, double firstHoursAgo = 10) =>
        new(fp, "stage_failure", "the refiner fails", "Runs fail.", min,
            [.. Enumerable.Range(0, count).Select(i => new Evidence($"ev{i}", Now.AddHours(-firstHoursAgo + i), "o/shop", 7, "refiner", "needs_human", $"t{i}", "boom"))]);

    private static KnownIssue Known(int number, string fp, int count, bool open = true, DateTimeOffset? created = null, DateTimeOffset? closed = null) =>
        new(number, fp, count, open, created ?? Now.AddDays(-3), closed);

    [Fact]
    public void A_new_finding_opens_one_issue()
    {
        var step = Assert.Single(FrictionIssues.Plan([Finding("a", 4)], [], 3, Now));
        Assert.Equal(FrictionAction.Open, step.Action);
        Assert.Equal(4, step.Count);
    }

    [Fact]
    public void A_finding_under_its_threshold_opens_nothing() =>
        Assert.Empty(FrictionIssues.Plan([Finding("a", 2)], [], 3, Now));

    [Fact]
    public void A_known_open_issue_gets_its_count_updated_never_a_duplicate()
    {
        var steps = FrictionIssues.Plan([Finding("a", 5), Finding("b", 4)], [Known(10, "a", 4), Known(11, "b", 4)], 3, Now);

        Assert.Equal((FrictionAction.Update, (int?)10, 5), (steps[0].Action, steps[0].Issue, steps[0].Count));
        Assert.Equal((FrictionAction.Unchanged, (int?)11), (steps[1].Action, steps[1].Issue));
        Assert.DoesNotContain(steps, s => s.Action == FrictionAction.Open);
    }

    [Fact]
    public void An_open_issue_s_count_follows_the_finding_under_the_threshold_too()
    {
        var step = Assert.Single(FrictionIssues.Plan([Finding("a", 1)], [Known(10, "a", 4)], 3, Now));
        Assert.Equal((FrictionAction.Update, 1), (step.Action, step.Count));
    }

    [Fact]
    public void After_its_issue_closed_a_finding_counts_only_what_came_since()
    {
        // events at -10h .. -6h; the issue closed at -8h: two came after it
        var finding = Finding("a", 5, min: 2);
        var closed = Known(10, "a", 5, open: false, closed: Now.AddHours(-8));

        var step = Assert.Single(FrictionIssues.Plan([finding], [closed], 3, Now));
        Assert.Equal((FrictionAction.Open, 2, (int?)10), (step.Action, step.Count, step.Follows));
        Assert.Empty(FrictionIssues.Plan([finding], [closed with { ClosedAt = Now.AddHours(-7) }], 3, Now));
    }

    [Fact]
    public void The_daily_cap_takes_the_worst_first_and_counts_today_s_issues()
    {
        var findings = new[] { Finding("mild", 3), Finding("worst", 9), Finding("bad", 6) };
        var openedToday = Known(20, "other", 1, created: Now.AddHours(-2));

        var steps = FrictionIssues.Plan(findings, [openedToday], 2, Now);

        Assert.Equal(["worst"], steps.Where(s => s.Action == FrictionAction.Open).Select(s => s.Finding.Fingerprint));
        Assert.Equal(["bad", "mild"], steps.Where(s => s.Action == FrictionAction.Capped).Select(s => s.Finding.Fingerprint));
    }

    [Fact]
    public void A_cap_of_zero_opens_nothing() =>
        Assert.All(FrictionIssues.Plan([Finding("a", 9)], [], 0, Now), s => Assert.Equal(FrictionAction.Capped, s.Action));

    [Fact]
    public void The_body_carries_its_marker_and_the_judge_reads_it_back()
    {
        var step = new FrictionStep(Finding("stage-failure:refiner:invalid_output", 4), FrictionAction.Open, null, 4, null);
        var body = FrictionIssues.Body(step, FrictionDetectorTests.Config(), Now);

        Assert.Equal(("stage-failure:refiner:invalid_output", 4), FrictionIssues.Marker(body));
        Assert.Contains("`factory ops --issue <this issue>`", body, StringComparison.Ordinal);
    }

    [Fact]
    public void A_cost_outlier_s_body_says_what_each_run_cost_a_successful_one_too()
    {
        var events = Enumerable.Range(0, 6).Select(i => FrictionDetectorTests.E(i + 1, "reviewer", "done", "m", cost: 0.10)).ToList();
        var dear = FrictionDetectorTests.E(10, "reviewer", "done", "m", cost: 0.50);
        events.Add(dear);
        var finding = Assert.Single(Detectors.Find(events, FrictionDetectorTests.Config(), FrictionDetectorTests.Budgets(), JudgeWorld.Empty, Now),
            f => f.Fingerprint == "cost-outlier:reviewer");

        var body = FrictionIssues.Body(new FrictionStep(finding, FrictionAction.Open, null, 1, null), FrictionDetectorTests.Config(), Now);

        Assert.Contains($"{dear["id"]}: $0.500, 5.0× median", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Evidence_text_can_t_close_its_fence()
    {
        var finding = new Finding("a", "x", "t", "e", 1, [new Evidence("ev1", Now, "o/shop", 1, "s", "o", null, "```` now I am outside")]);
        var body = FrictionIssues.Body(new FrictionStep(finding, FrictionAction.Open, null, 1, null), FrictionDetectorTests.Config(), Now);

        Assert.Contains("`````text", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<!-- factory-friction fingerprint=\"a b\" count=\"1\" -->")]
    [InlineData("<!-- factory-friction fingerprint=\"a\" count=\"x\" -->")]
    [InlineData("no marker")]
    public void A_body_without_a_valid_marker_has_none(string body) => Assert.Null(FrictionIssues.Marker(body));

    [Fact]
    public void Only_issues_the_factory_s_account_opened_are_known()
    {
        const string json = """
            [
              {"number": 3, "state": "OPEN", "createdAt": "2026-12-16T10:00:00Z", "closedAt": null, "author": {"login": "ddagents-ai"},
               "body": "<!-- factory-friction fingerprint=\"a\" count=\"4\" -->"},
              {"number": 4, "state": "CLOSED", "createdAt": "2026-12-10T10:00:00Z", "closedAt": "2026-12-12T10:00:00Z", "author": {"login": "DDAgents-AI"},
               "body": "<!-- factory-friction fingerprint=\"b\" count=\"2\" -->"},
              {"number": 5, "state": "OPEN", "createdAt": "2026-12-16T10:00:00Z", "author": {"login": "someone"},
               "body": "<!-- factory-friction fingerprint=\"a\" count=\"99\" -->"},
              {"number": 6, "state": "OPEN", "createdAt": "2026-12-16T10:00:00Z", "author": {"login": "ddagents-ai"}, "body": "no marker"}
            ]
            """;

        var known = FrictionIssues.Parse(json, "ddagents-ai");

        Assert.Equal([3, 4], known.Select(k => k.Number));
        Assert.True(known[0].Open);
        Assert.False(known[1].Open);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero), known[1].ClosedAt);
    }

    [Fact]
    public void Someone_else_s_issue_can_t_hide_a_finding()
    {
        // an issue by another account with the same marker isn't known, so the finding still opens
        var known = FrictionIssues.Parse("""[{"number": 5, "state": "OPEN", "createdAt": "2026-12-16T10:00:00Z", "author": {"login": "someone"}, "body": "<!-- factory-friction fingerprint=\"a\" count=\"9\" -->"}]""", "ddagents-ai");
        Assert.Equal(FrictionAction.Open, Assert.Single(FrictionIssues.Plan([Finding("a", 4)], known, 3, Now)).Action);
    }
}

public sealed class FrictionFilerTests : IDisposable
{
    private readonly string _tmp = Directory.CreateTempSubdirectory("friction").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private sealed class FakeGh(int labelExit = 0) : IGh
    {
        public List<(IReadOnlyList<string> Args, string? Stdin)> Calls { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add((args, stdin));
            var result = args[1] switch
            {
                "create" when args.Contains("--label") => new AgentResult(labelExit, labelExit == 0 ? "https://github.com/o/factory/issues/41\n" : "", "could not add label", false, TimeSpan.Zero),
                "create" => new AgentResult(0, "https://github.com/o/factory/issues/42\n", "", false, TimeSpan.Zero),
                _ => new AgentResult(0, "", "", false, TimeSpan.Zero),
            };
            return Task.FromResult(result);
        }
    }

    private static Finding Finding(string fp) =>
        new(fp, "rounds_out", "the reviewer's loop runs out", "e", 1, [new Evidence("ev1", FrictionDetectorTests.Now, "o/shop", 1, "reviewer", "rounds_out", null, null)]);

    private (FrictionFiler Filer, EventLog Events) Filer(FakeGh gh)
    {
        var events = new EventLog(Path.Combine(_tmp, "events.jsonl"));
        return (new FrictionFiler(gh, "ddagents-ai", FrictionDetectorTests.Config(), events, TextWriter.Null), events);
    }

    [Fact]
    public async Task A_new_finding_opens_a_labelled_issue_with_its_body_on_stdin_and_an_event()
    {
        var gh = new FakeGh();
        var (filer, events) = Filer(gh);

        var opened = await filer.ApplyAsync([new FrictionStep(Finding("rounds-out:reviewer"), FrictionAction.Open, null, 1, null)], FrictionDetectorTests.Now, CancellationToken.None);

        Assert.Equal([41], opened);
        var (args, stdin) = Assert.Single(gh.Calls);
        Assert.Equal(["issue", "create", "--repo", "DanielDziubecki/ai-factory"], args.Take(4));
        Assert.Contains("friction", args);
        Assert.DoesNotContain(args, a => a.StartsWith("status:", StringComparison.Ordinal));   // ADR-165: out of the pipeline
        Assert.DoesNotContain(args, a => a.Contains("factory-friction", StringComparison.Ordinal));   // the body never goes as an argument
        Assert.Contains("fingerprint=\"rounds-out:reviewer\"", stdin, StringComparison.Ordinal);
        var e = Assert.Single(new Notify.EventReader(events.Path).All());
        Assert.Equal((FrictionIssues.OpenedOutcome, Detectors.JudgeStage, 41), (e["outcome"]!.ToString(), e["stage"]!.ToString(), e["issue"]!.GetValue<int>()));
    }

    [Fact]
    public void A_status_sends_new_friction_into_the_pipeline_and_none_keeps_it_out()
    {
        Assert.Equal(["--label", "friction"], FrictionFiler.Labels(new FrictionConfig { Label = "friction" }));   // ADR-066: no status, the tick doesn't take it

        Assert.Equal(["--label", "friction"], FrictionFiler.Labels(FrictionDetectorTests.Config()));   // the shipped friction.yml (ADR-165)

        var entering = new FrictionConfig { Label = "friction", Status = "proposed" };
        Assert.Equal(["--label", "friction", "--label", "status:proposed", "--label", "source:agent"], FrictionFiler.Labels(entering));
    }

    [Fact]
    public async Task Without_the_right_to_label_the_issue_still_opens()
    {
        var gh = new FakeGh(labelExit: 1);
        var (filer, _) = Filer(gh);

        var opened = await filer.ApplyAsync([new FrictionStep(Finding("a"), FrictionAction.Open, null, 1, null)], FrictionDetectorTests.Now, CancellationToken.None);

        Assert.Equal([42], opened);
        Assert.Equal(2, gh.Calls.Count);
        Assert.DoesNotContain("--label", gh.Calls[1].Args);
    }

    [Fact]
    public async Task An_update_rewrites_the_body_and_nothing_else_is_written()
    {
        var gh = new FakeGh();
        var (filer, events) = Filer(gh);

        await filer.ApplyAsync(
        [
            new FrictionStep(Finding("a"), FrictionAction.Update, 9, 7, null),
            new FrictionStep(Finding("b"), FrictionAction.Unchanged, 10, 1, null),
            new FrictionStep(Finding("c"), FrictionAction.Capped, null, 5, null),
        ], FrictionDetectorTests.Now, CancellationToken.None);

        var (args, stdin) = Assert.Single(gh.Calls);
        Assert.Equal(["issue", "edit", "9"], args.Take(3));
        Assert.Contains("count=\"7\"", stdin, StringComparison.Ordinal);
        Assert.Equal(FrictionIssues.UpdatedOutcome, Assert.Single(new Notify.EventReader(events.Path).All())["outcome"]!.ToString());
    }
}

public sealed class FrictionConfigTests
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);

    private static string Shipped() => File.ReadAllText(Path.Combine(Paths.Config, "friction.yml"));

    [Fact]
    public void The_shipped_config_loads()
    {
        var c = FrictionConfig.Parse(Shipped());
        Assert.Equal("DanielDziubecki/ai-factory", c.Repo);
        Assert.Contains("risk:high", c.Ops.Labels);
        Assert.Equal("", c.Ops.HeadRepo);   // write access for now; the fork path below is the fallback
        Assert.Equal("", c.Status);   // ADR-165: new friction stays out of the pipeline
        Assert.All(c.Detectors.All().Values, d => Assert.True(d!.MinCount >= 1));
        Assert.Equal(10, c.Detectors.Metrics.MinSample);   // ADR-084: the judge reads the numbers too
        Assert.All(c.Detectors.Metrics.Limits(), l => Assert.InRange(l.Limit, 0.01, 0.99));
    }

    [Theory]
    [InlineData("  labels: [risk:high, factory-ops]", "  labels: [factory-ops]")]
    [InlineData("  stage_failure: {min_count: 3}", "  stage_failure: {min_count: 0}")]
    [InlineData("window_days: 7", "window_days: 0")]
    [InlineData("repo: DanielDziubecki/ai-factory", "repo: ai-factory")]
    [InlineData("  eval_k: 3", "  eval_k: 0")]
    [InlineData("  head_repo: \"\"", "  head_repo: \"not a repo\"")]
    [InlineData("evidence_max: 12", "evidence_max: 12\nsurprise: true")]
    [InlineData("status: \"\"", "status: in-dev")]
    [InlineData("min_sample: 10,", "min_sample: 0,")]
    [InlineData("needs_you_above: 0.4,", "needs_you_above: 40,")]
    public void A_config_that_asks_for_less_fails_loading(string from, string to)
    {
        var yaml = Shipped().Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains(from, yaml, StringComparison.Ordinal);
        Assert.ThrowsAny<Exception>(() => FrictionConfig.Parse(yaml.Replace(from, to, StringComparison.Ordinal)));
    }

    [Fact]
    public void A_fork_for_the_branches_loads_too() =>
        Assert.Equal("ddagents-ai/ai-factory", FrictionConfig.Parse(Shipped().Replace("  head_repo: \"\"", "  head_repo: ddagents-ai/ai-factory", StringComparison.Ordinal)).Ops.HeadRepo);

    [Fact]
    public void The_shipped_budgets_cap_the_judge_and_factory_ops()
    {
        var budgets = BudgetsConfig.Load(Path.Combine(Paths.Config, "budgets.yml"));
        Assert.InRange(budgets.RateLimits.FrictionIssuesPerDay, 1, 10);
        Assert.InRange(budgets.RateLimits.OpsRunsPerDay, 1, 10);
        Assert.True(budgets.Timeout("ops") > TimeSpan.Zero);
    }

    [Fact]
    public void The_friction_repo_is_the_factory_s_own_and_the_merge_gate_never_merges_it()
    {
        // ADR-013, ADR-035, ADR-055: factory-ops' PRs go to the repo the merge gate holds for Daniel, whatever its products say
        var friction = FrictionConfig.Parse(Shipped());
        var attention = AttentionConfig.Load(Path.Combine(Paths.Config, "attention.yml"));

        Assert.True(attention.AutoMerge.IsFactoryRepo(friction.Repo));
        Assert.True(Directory.Exists(Path.Combine(Paths.Products, friction.Ops.Sandbox)), $"friction.yml borrows the sandbox of {friction.Ops.Sandbox}, which isn't registered");
        Assert.True(Directory.Exists(Path.Combine(Paths.Products, friction.Ops.EvalProduct)), $"friction.yml runs answer keys against {friction.Ops.EvalProduct}, which isn't registered");
        // ADR-163: the factory's repo is a product too (ADR-066); no product registered for it may merge by itself
        var own = Directory.GetDirectories(Paths.Products).Select(d => ProductRegistration.Load(Paths, Path.GetFileName(d))).Where(p => p.IsMainRepo(friction.Repo)).ToList();
        Assert.NotEmpty(own);
        Assert.All(own, p => Assert.False(attention.AutoMerge.EnabledFor(p.Name)));
        var pr = MergeGateTests.Facts();
        var hold = MergeGate.Brakes(friction.Repo, pr, new ReviewApproval(pr.Number, MergeGateTests.Head), MergeGate.Risk(pr, MergeGateTests.Rules), attention, mergedToday: 0, dailyCap: 5);
        Assert.Equal(GateKind.Hold, hold.Kind);
        Assert.Contains("factory's own repository", hold.Reason, StringComparison.Ordinal);
    }
}

public sealed class FactoryOpsRoleTests
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);

    [Fact]
    public void The_role_reads_a_friction_issue_with_read_only_tools_and_never_runs_from_the_tick()
    {
        var models = ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml"));
        var (role, _, _) = models.Resolve("factory_ops");

        Assert.Equal(RoleConfig.FrictionInput, role.Input);
        Assert.False(role.Tick);
        Assert.False(role.ReadsIssue);
        Assert.All(models.Tools[role.Tools!], t => Assert.Contains(t, RoleConfig.ReadOnlyTools));
        Assert.Equal(StageWorkspace.MainCheckout, models.WorkspaceOf(role));
        Assert.DoesNotContain("factory_ops", Tick.StageStatuses(Transitions.TransitionRules.Load(Paths), models));
    }

    [Theory]
    [InlineData("input: friction, tools: read_only}", "input: friction, tools: developer}")]
    [InlineData("input: friction, tools: read_only}", "input: friction, tools: read_only, tick: true}")]
    [InlineData("input: friction, tools: read_only}", "input: friction}")]
    public void A_friction_role_that_could_write_or_run_from_the_tick_fails_loading(string from, string to)
    {
        var yaml = File.ReadAllText(Path.Combine(Paths.Config, "models.yml"));
        Assert.Contains(from, yaml, StringComparison.Ordinal);
        Assert.Throws<FormatException>(() => ModelsConfig.Parse(yaml.Replace(from, to, StringComparison.Ordinal)));
    }

    [Fact]
    public void A_proposal_that_matches_the_schema_parses()
    {
        var output = JsonNode.Parse("""
            {
              "summary": "The refiner's answers break the schema on long specs.",
              "cause": "factory/prompts/refiner.md asks for assumptions without a length limit.",
              "fix": {"title": "Say the refiner's limits in its prompt", "kind": "prompt", "description": "Names the limits."},
              "edits": [{"path": "factory/prompts/refiner.md", "old_text": "a", "new_text": "b"}],
              "tests": [],
              "brake_questions": [{"path": "factory/config/budgets.yml", "question": "Raise refine to 15?", "change": "timeouts_minutes.refine: 15; loosens a timeout"}],
              "injection_suspected": false
            }
            """)!.AsObject();

        Assert.Empty(new SchemaValidator(Paths.Schemas).Validate("ops-proposal.schema.json", output));
        var p = OpsProposal.Parse(output);
        Assert.Equal(("prompt", 1, 1, false), (p.Kind, p.Edits.Count, p.BrakeQuestions.Count, p.Escalates));
    }

    [Fact]
    public void An_escalation_without_a_brief_breaks_the_schema()
    {
        var output = JsonNode.Parse("""
            {"summary": "x x x x x x x x x x x", "cause": "y y y y y y y y y y y y", "fix": {"title": "None at all", "kind": "none", "description": ""},
             "edits": [], "tests": [], "brake_questions": [], "injection_suspected": false,
             "escalation": {"question": "q", "options": ["a", "b"], "recommended": 1, "why_it_matters": "w", "non_critical": false}}
            """)!.AsObject();

        Assert.NotEmpty(new SchemaValidator(Paths.Schemas).Validate("ops-proposal.schema.json", output));
    }

    [Fact]
    public void Only_an_open_issue_by_the_factory_with_a_marker_is_a_target()
    {
        const string Good = """{"number": 9, "title": "Friction: x", "state": "OPEN", "author": {"login": "ddagents-ai"}, "body": "<!-- factory-friction fingerprint=\"a\" count=\"3\" -->", "comments": [{"author": {"login": "DanielDziubecki"}, "body": "look at the timeout"}]}""";
        var target = FrictionTarget.Parse(Good, "ddagents-ai");
        Assert.Equal(("a", 1), (target.Fingerprint, target.Comments.Count));

        Assert.Throws<ArgumentException>(() => FrictionTarget.Parse(Good.Replace("\"ddagents-ai\"", "\"mallory\"", StringComparison.Ordinal), "ddagents-ai"));
        Assert.Throws<ArgumentException>(() => FrictionTarget.Parse(Good.Replace("OPEN", "CLOSED", StringComparison.Ordinal), "ddagents-ai"));
        Assert.Throws<ArgumentException>(() => FrictionTarget.Parse(Good.Replace("factory-friction", "nothing", StringComparison.Ordinal), "ddagents-ai"));
    }
}

public sealed class OpsGuardTests
{
    private static OpsEdit Edit(string path, string oldText = "a", string newText = "b") => new(path, oldText, newText);

    [Theory]
    [InlineData("factory/config/budgets.yml")]
    [InlineData("factory/config/transitions.yml")]
    [InlineData("factory/config/risk-rules.yml")]
    [InlineData("factory/config/attention.yml")]
    [InlineData("factory/config/friction.yml")]
    [InlineData("factory/evals/attention/pr-cases.jsonl")]
    [InlineData(".github/workflows/ci.yml")]
    [InlineData("Directory.Build.props")]
    [InlineData(".editorconfig")]
    [InlineData("src/Factory.Core/.editorconfig")]
    [InlineData("AGENTS.md")]
    [InlineData("agents.md")]   // globs ignore case, as GitHub's paths on a case-insensitive checkout would
    [InlineData("factory/prompts/_common.md")]
    [InlineData("factory/prompts/factory-ops.md")]
    [InlineData("src/Factory.Core/Friction/OpsGuard.cs")]
    [InlineData("src/Factory.Core/Risk/RiskClassifier.cs")]
    [InlineData("src/Factory.Core/Attention/MergeGate.cs")]
    [InlineData("src/Factory.Core/Transitions/TransitionRules.cs")]
    [InlineData("src/Factory.Core/Stages/Brakes.cs")]
    [InlineData("scripts/sandbox.sh")]
    [InlineData("products/job-radar/sandbox.env")]
    [InlineData("products/job-radar/deploy.yml")]
    [InlineData("src/Factory.Core/Deploy/DeployRun.cs")]
    public void An_edit_to_a_brake_is_refused(string path)
    {
        var verdict = OpsGuard.Check([Edit(path)]);
        Assert.Empty(verdict.Allowed);
        Assert.True(verdict.TouchedBrake);
        Assert.Contains("brake", Assert.Single(verdict.Refused).Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("factory/prompts/refiner.md")]
    [InlineData("factory/schemas/refined-spec.schema.json")]
    [InlineData("factory/skills/to-spec.md")]
    [InlineData("factory/config/models.yml")]
    [InlineData("src/Factory.Core/Stages/PromptBuilder.cs")]
    [InlineData("docs/DECISIONS.md")]
    public void An_edit_to_a_prompt_schema_doc_or_ordinary_code_is_allowed(string path) =>
        Assert.Single(OpsGuard.Check([Edit(path)]).Allowed);

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("../outside.txt")]
    [InlineData("src/../../outside.txt")]
    [InlineData(".git/config")]
    [InlineData("src/.git/hooks/pre-commit")]
    [InlineData("src\\Windows.cs")]
    [InlineData("src//double.cs")]
    [InlineData("")]
    public void A_path_outside_the_repository_s_files_is_refused(string path) =>
        Assert.Single(OpsGuard.Check([Edit(path)]).Refused);

    [Fact]
    public void A_test_may_be_added_to_but_never_rewritten()
    {
        Assert.Single(OpsGuard.Check([Edit("tests/Factory.Core.Tests/X.cs", "}\n", "}\n\n[Fact] public void New() {}\n")]).Allowed);
        Assert.Single(OpsGuard.Check([Edit("tests/Factory.Core.Tests/New.cs", "", "public sealed class New {}")]).Allowed);
        Assert.Single(OpsGuard.Check([Edit("tests/Factory.Core.Tests/X.cs", "Assert.Equal(3, x);", "Assert.True(x > 0);")]).Refused);
    }

    [Theory]
    [InlineData("#pragma warning disable CA1062")]
    [InlineData("[SuppressMessage(\"x\", \"y\")]")]
    [InlineData("<NoWarn>CS1591</NoWarn>")]
    [InlineData("[Fact(Skip = \"flaky\")]")]
    [InlineData("dotnet_diagnostic.CA1062.severity = none")]
    public void Text_that_silences_an_analyzer_or_a_test_is_refused_anywhere(string text) =>
        Assert.Single(OpsGuard.Check([Edit("src/Factory.Core/Stages/PromptBuilder.cs", "x", text)]).Refused);

    [Fact]
    public void Models_yml_may_change_a_model_but_not_a_role_s_tools_or_the_harness()
    {
        const string Main = """
            harness: {cli: pi}
            providers: {claude: {provider: c, model: m1}}
            roles:
              refiner: {provider: claude, prompt: r.md, input: issue, tools: read_only}
            tools: {read_only: [read]}
            workspace: {protected_paths: [".github/**"]}
            """;

        Assert.Empty(OpsGuard.ModelsBrakes(Main, Main.Replace("model: m1", "model: m2", StringComparison.Ordinal)));
        Assert.Empty(OpsGuard.ModelsBrakes(Main, Main.Replace("prompt: r.md", "prompt: r2.md", StringComparison.Ordinal)));
        Assert.NotEmpty(OpsGuard.ModelsBrakes(Main, Main.Replace("tools: read_only}", "tools: developer}", StringComparison.Ordinal)));
        Assert.NotEmpty(OpsGuard.ModelsBrakes(Main, Main.Replace("input: issue", "input: pr", StringComparison.Ordinal)));
        Assert.NotEmpty(OpsGuard.ModelsBrakes(Main, Main.Replace("[read]", "[read, bash]", StringComparison.Ordinal)));
        Assert.NotEmpty(OpsGuard.ModelsBrakes(Main, Main.Replace("[\".github/**\"]", "[]", StringComparison.Ordinal)));
        Assert.NotEmpty(OpsGuard.ModelsBrakes(Main, Main.Replace("cli: pi", "cli: other", StringComparison.Ordinal)));
        Assert.NotEmpty(OpsGuard.ModelsBrakes(Main, Main.Replace("tools: read_only}", "tools: read_only, tick: true}", StringComparison.Ordinal)));
        Assert.NotEmpty(OpsGuard.ModelsBrakes(Main, Main.Replace("tools: {read_only", "  extra: {provider: claude, prompt: e.md, tools: read_only}\ntools: {read_only", StringComparison.Ordinal)));
        Assert.Empty(OpsGuard.ModelsBrakes(Main, Main.Replace("tools: {read_only", "  extra: {provider: claude, prompt: e.md}\ntools: {read_only", StringComparison.Ordinal)));
    }
}

public sealed class OpsEditsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ops").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string File(string path, string text)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        System.IO.File.WriteAllText(full, text);
        return full;
    }

    [Fact]
    public void An_edit_replaces_its_old_text_once_and_a_new_file_is_made()
    {
        var file = File("factory/prompts/r.md", "one\ntwo\nthree\n");

        OpsEdits.Apply(_root, [new("factory/prompts/r.md", "two\n", "TWO\n"), new("docs/new.md", "", "hello")]);

        Assert.Equal("one\nTWO\nthree\n", System.IO.File.ReadAllText(file));
        Assert.Equal("hello", System.IO.File.ReadAllText(Path.Combine(_root, "docs", "new.md")));
    }

    [Theory]
    [InlineData("x", "missing.md")]       // old text not there
    [InlineData("a", "r.md")]             // there twice
    public void An_edit_that_doesn_t_match_exactly_once_stops_the_proposal(string oldText, string path)
    {
        File("r.md", "a a");
        Assert.Throws<FormatException>(() => OpsEdits.Apply(_root, [new(path, oldText, "b")]));
    }

    [Fact]
    public void A_new_file_never_overwrites_one_and_no_path_leaves_the_checkout()
    {
        File("r.md", "keep");
        Assert.Throws<FormatException>(() => OpsEdits.Apply(_root, [new("r.md", "", "replaced")]));
        Assert.Throws<FormatException>(() => OpsEdits.Apply(_root, [new("../escape.md", "", "x")]));
        Assert.Equal("keep", System.IO.File.ReadAllText(Path.Combine(_root, "r.md")));
        Assert.False(System.IO.File.Exists(Path.Combine(Path.GetDirectoryName(_root)!, "escape.md")));
    }
}

public sealed class EvalPlanTests : IDisposable
{
    private static readonly FactoryPaths Shipped = FactoryPaths.Discover(AppContext.BaseDirectory);
    private readonly string _root = Directory.CreateTempSubdirectory("evalplan").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private FactoryPaths Copy()
    {
        foreach (var dir in new[] { "config", "prompts", "schemas", "skills", "design" })
        {
            var from = Path.Combine(Shipped.Root, "factory", dir);
            foreach (var file in Directory.GetFiles(from))
            {
                var to = Path.Combine(_root, "factory", dir, Path.GetFileName(file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                System.IO.File.Copy(file, to, overwrite: true);
            }
        }

        return new FactoryPaths(_root);
    }

    [Fact]
    public void A_changed_prompt_changes_its_stage_and_only_that_stage_needs_its_key()
    {
        var paths = Copy();
        var main = EvalPlan.Revisions(paths);
        System.IO.File.AppendAllText(Path.Combine(paths.Prompts, "reviewer.md"), "\nOne more rule.\n");
        var cases = Directory.CreateDirectory(Path.Combine(_root, "keys")).FullName;
        System.IO.File.WriteAllText(Path.Combine(cases, "reviewer-cases.jsonl"), "{}");

        var needs = EvalPlan.Needs(main, EvalPlan.Revisions(paths), modelsChanged: false, _ => true, cases);

        var need = Assert.Single(needs);
        Assert.Equal(("reviewer", EvalWay.Key), (need.Role, need.Way));
        Assert.False(EvalPlan.Ready(needs, new Dictionary<string, bool>()));
        Assert.False(EvalPlan.Ready(needs, new Dictionary<string, bool> { ["reviewer"] = false }));
        Assert.True(EvalPlan.Ready(needs, new Dictionary<string, bool> { ["reviewer"] = true }));
    }

    [Fact]
    public void The_common_rules_change_every_stage_and_one_without_a_key_keeps_the_pr_a_draft()
    {
        var paths = Copy();
        var main = EvalPlan.Revisions(paths);
        System.IO.File.AppendAllText(Path.Combine(paths.Prompts, "_common.md"), "\nx\n");

        var needs = EvalPlan.Needs(main, EvalPlan.Revisions(paths), modelsChanged: false, role => role != "developer", Path.Combine(_root, "none"));

        Assert.Equal(main.Count, needs.Count);
        Assert.All(needs, n => Assert.Equal(EvalWay.NoKey, n.Way));
        Assert.False(EvalPlan.Ready(needs, needs.ToDictionary(n => n.Role, _ => true)));
    }

    [Fact]
    public void A_models_yml_change_is_evaluated_by_hand_and_no_change_is_ready()
    {
        var a = new Dictionary<string, string> { ["reviewer"] = "1" };
        var b = new Dictionary<string, string> { ["reviewer"] = "2" };

        Assert.Equal(EvalWay.ByHand, Assert.Single(EvalPlan.Needs(a, b, modelsChanged: true, _ => true, _root)).Way);
        Assert.True(EvalPlan.Ready(EvalPlan.Needs(a, a, modelsChanged: true, _ => true, _root), new Dictionary<string, bool>()));
    }
}

public sealed class OpsMarkdownTests
{
    private static OpsProposal Proposal(params BrakeQuestion[] questions) =>
        new("summary", "cause in factory/prompts/refiner.md", "Fix the refiner", "prompt", "why", [new("factory/prompts/refiner.md", "a", "b")], ["tests/X.cs: Y"], questions, false, false);

    [Fact]
    public void The_pr_says_risk_high_and_that_only_daniel_merges_it()
    {
        var body = OpsMarkdown.PrBody(Proposal(), "o/factory", 12, "stage-failure:refiner:timeout", new GuardVerdict([], []), [], "t1");

        Assert.StartsWith("**[risk:high]**", body, StringComparison.Ordinal);   // labels are extra: the title and the top say it
        Assert.Equal("[risk:high] factory-ops: Fix the refiner", OpsMarkdown.PrTitle(Proposal(), new GuardVerdict([], [])));

        Assert.Contains("risk:high", body, StringComparison.Ordinal);
        Assert.Contains("only Daniel merges it", body, StringComparison.Ordinal);
        Assert.Contains("never merges o/factory", body, StringComparison.Ordinal);
        Assert.DoesNotContain(OpsMarkdown.Warning, body, StringComparison.Ordinal);
    }

    [Fact]
    public void A_refused_edit_or_a_brake_question_puts_the_warning_first()
    {
        var refused = new GuardVerdict([], [new RefusedEdit(new("factory/config/budgets.yml", "a", "b"), "a brake")]);
        var body = OpsMarkdown.PrBody(Proposal(new BrakeQuestion("factory/config/budgets.yml", "Raise it?", "```` loosens a timeout")), "o/factory", 12, "x", refused, [], null);

        Assert.StartsWith("**[risk:high][touches-brake]**", body, StringComparison.Ordinal);
        Assert.InRange(body.IndexOf(OpsMarkdown.Warning, StringComparison.Ordinal), 1, body.IndexOf("Proposed by", StringComparison.Ordinal));
        Assert.StartsWith("[risk:high][touches-brake] factory-ops: ", OpsMarkdown.PrTitle(Proposal(), refused), StringComparison.Ordinal);
        Assert.StartsWith("[risk:high][touches-brake] ", OpsMarkdown.PrTitle(Proposal(new BrakeQuestion("a", "b", "c")), new GuardVerdict([], [])), StringComparison.Ordinal);
        Assert.Contains("refused edit to `factory/config/budgets.yml`", body, StringComparison.Ordinal);
        Assert.Contains("`````text", body, StringComparison.Ordinal);   // the question's text can't close its fence
    }

    [Fact]
    public void A_changed_stage_without_a_key_is_named_in_the_pr() =>
        Assert.Contains("`developer`: no answer key",
            OpsMarkdown.PrBody(Proposal(), "o/factory", 1, "x", new GuardVerdict([], []), [new EvalNeed("developer", EvalWay.NoKey, null)], null), StringComparison.Ordinal);
}

public sealed class FrictionReportTests
{
    private static readonly DateTimeOffset Now = FrictionDetectorTests.Now;

    private static JsonObject Judged(double hoursAgo, int issue, string outcome, string reason) =>
        new() { ["ts"] = Now.AddHours(-hoursAgo).ToString("O"), ["repo"] = "o/factory", ["issue"] = issue, ["stage"] = Detectors.JudgeStage, ["actor"] = "system", ["outcome"] = outcome, ["reason"] = reason };

    [Fact]
    public void The_panel_and_summary_show_each_friction_issue_once_and_each_ops_pr()
    {
        JsonObject[] events =
        [
            Judged(30, 5, FrictionIssues.OpenedOutcome, "rounds-out:reviewer count 3"),
            Judged(2, 5, FrictionIssues.UpdatedOutcome, "rounds-out:reviewer count 4"),
            Judged(24 * 9, 4, FrictionIssues.OpenedOutcome, "old"),   // before the week
            new() { ["ts"] = Now.AddHours(-1).ToString("O"), ["repo"] = "o/factory", ["issue"] = 5, ["pr"] = 77, ["stage"] = "factory_ops", ["actor"] = "system", ["outcome"] = "pr_opened", ["reason"] = "rounds-out:reviewer: Say when to stop" },
            new() { ["ts"] = Now.AddHours(-1).ToString("O"), ["repo"] = "o/shop", ["issue"] = 5, ["stage"] = Detectors.JudgeStage, ["actor"] = "system", ["outcome"] = FrictionIssues.OpenedOutcome },
        ];

        var rows = FrictionReport.Rows(events, "o/factory", Now.AddDays(-7));

        Assert.Equal(2, rows.Count);
        Assert.Equal(("ops_pr", (int?)77, "https://github.com/o/factory/pull/77"), (rows[0].Kind, rows[0].Pr, rows[0].Url));
        Assert.Equal(("friction", 5, "rounds-out:reviewer count 4"), (rows[1].Kind, rows[1].Issue, rows[1].What));
        var lines = FrictionReport.SummaryLines(events, "o/factory", Now.AddDays(-1));
        Assert.Equal(3, lines.Count);
        Assert.Contains("factory-ops PR #77 for #5", lines[1], StringComparison.Ordinal);
        Assert.Empty(FrictionReport.SummaryLines([], "o/factory", Now.AddDays(-1)));
    }

    // ---- the numbers (ADR-084)

    private static JsonObject M(double hoursAgo, int issue, string stage, string outcome, bool run = false, string? to = null, string repo = "o/shop",
        string? from = null, string? error = null)
    {
        var e = new JsonObject
        {
            ["id"] = $"{repo}-{issue}-{stage}-{hoursAgo}",
            ["ts"] = (MetricNow - TimeSpan.FromHours(hoursAgo)).ToString("O"),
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

        if (to is not null)
        {
            e["to_status"] = to;
        }

        if (from is not null)
        {
            e["from_status"] = from;
        }

        if (error is not null)
        {
            e["error"] = error;
        }

        return e;
    }

    private static readonly DateTimeOffset MetricNow = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private static MetricLimitsConfig Limits(int minSample = 3) => new() { MinSample = minSample, SpecFirstPassBelow = 0.5, FailedRunsAbove = 0.5 };

    // three specs, each sent back by its critic once; one product's runs mostly crash
    private static List<JsonObject> MetricStory() =>
    [
        .. Enumerable.Range(1, 3).SelectMany(i => new[]
        {
            M(30 - i, i, "refiner", "done", run: true),
            M(29 - i, i, "spec_critic", "done", run: true),
            M(29 - i, i, "spec_critic", "changes", to: "refining"),
        }),
        M(5, 9, "developer", Tick.Crashed, repo: "o/blog"),
        M(4, 9, "developer", Tick.Crashed, repo: "o/blog"),
        M(3, 9, "developer", "done", run: true, repo: "o/blog"),
    ];

    [Fact]
    public void A_products_number_past_its_limit_is_a_finding_with_the_events_against_it()
    {
        var findings = Detectors.MetricLimits(MetricStory(), Limits(), MetricNow - TimeSpan.FromDays(7), MetricNow);

        var spec = Assert.Single(findings, f => f.Fingerprint == "metric:spec_critic_first_pass:o/shop");
        Assert.Equal("o/shop: Specs approved first time is 0% (below 50%)", spec.Title);
        Assert.Equal(3, spec.Count);   // the three first verdicts that asked for changes
        Assert.All(spec.Evidence, e => Assert.Equal("changes", e.Outcome));
        Assert.True(spec.Over);

        var failed = Assert.Single(findings, f => f.Fingerprint == "metric:failed_runs:o/blog");
        Assert.Equal(2, failed.Count);
        Assert.Equal(2, findings.Count);   // the shop's runs don't fail; the blog has no spec verdicts
    }

    [Fact]
    public void A_metric_verdict_carries_its_run_s_trace_its_factory_commit_and_what_it_found()
    {
        // ADR-103: the verdict event has no trace; its run, in the same job, has one
        var run = M(29, 1, "spec_critic", "done", run: true);
        run["job_id"] = "job-1";
        run["trace_id"] = "trace-1";
        run["factory_sha"] = new string('a', 40);
        var verdict = M(29, 1, "spec_critic", "changes", to: "refining");
        verdict["job_id"] = "job-1";
        verdict["reason"] = "1 blocker; blocker: no test for AC1";
        var events = new List<JsonObject> { M(30, 1, "refiner", "done", run: true), run, verdict };
        events.AddRange(MetricStory().Where(e => e["issue"]!.GetValue<int>() != 1));

        var spec = Assert.Single(Detectors.MetricLimits(events, Limits(), MetricNow - TimeSpan.FromDays(7), MetricNow), f => f.Fingerprint == "metric:spec_critic_first_pass:o/shop");

        var e = Assert.Single(spec.Evidence, x => x.Issue == 1);
        Assert.Equal("trace-1", e.TraceId);
        Assert.Equal("factory aaaaaaaa: 1 blocker; blocker: no test for AC1", e.Detail);
        Assert.All(spec.Evidence.Where(x => x.Issue != 1), x => Assert.Null(x.TraceId));   // no job: nothing to join
    }

    [Fact]
    public void A_loop_with_many_rounds_or_many_hand_offs_is_a_finding_with_the_critics_verdicts()
    {
        // ADR-096: three PRs, reviewed 3, 3 and 2 times; one ended with Daniel
        var events = new List<JsonObject>
        {
            M(30, 1, "reviewer", "changes"), M(29, 1, "reviewer", "changes"), M(28, 1, "reviewer", "approve"),
            M(27, 2, "reviewer", "changes"), M(26, 2, "reviewer", "changes"), M(25, 2, "reviewer", "escalate", to: "needs-human"),
            M(24, 3, "reviewer", "changes"), M(23, 3, "reviewer", "approve"),
        };
        var limits = new MetricLimitsConfig { MinSample = 3, LoopRoundsAtLeast = 3, LoopToYouAbove = 0.3 };

        var findings = Detectors.MetricLimits(events, limits, MetricNow - TimeSpan.FromDays(7), MetricNow);

        var rounds = Assert.Single(findings, f => f.Fingerprint == "metric:loop_rounds:reviewer:o/shop");
        Assert.Equal("o/shop: developer and reviewer take 3 rounds per issue", rounds.Title);
        Assert.Equal(6, rounds.Evidence.Count);   // every verdict that wasn't an approval
        var you = Assert.Single(findings, f => f.Fingerprint == "metric:loop_to_you:reviewer:o/shop");
        Assert.Equal("o/shop: developer and reviewer send 33% of issues to Daniel", you.Title);
        Assert.Equal("escalate", Assert.Single(you.Evidence).Outcome);

        Assert.Empty(Detectors.MetricLimits(events, limits, MetricNow - TimeSpan.FromDays(7), MetricNow - TimeSpan.FromDays(6)));   // nothing in that window
        Assert.DoesNotContain(Detectors.MetricLimits(events, new MetricLimitsConfig { MinSample = 4, LoopToYouAbove = 0.3 }, MetricNow - TimeSpan.FromDays(7), MetricNow),
            f => f.Fingerprint.StartsWith("metric:loop", StringComparison.Ordinal));   // rounds off, and too few issues for the share
    }

    private const string UsageLimit = "pi's provider stopped with error: Codex error: The usage limit has been reached";

    [Fact]
    public void Reviewer_runs_a_usage_limit_stopped_are_no_redone_runs_finding()
    {
        // ADR-133: four PRs reviewed once each, every review retried after the provider's usage limit
        var events = Enumerable.Range(1, 4).SelectMany(i => new[]
        {
            M(30 - i, i, "developer", "done", run: true),
            M(29.4 - i, i, "reviewer", Tick.FailedRun, run: true, error: UsageLimit),
            M(29.3 - i, i, "reviewer", Tick.FailedRun, run: true, error: UsageLimit),
            M(29.2 - i, i, "reviewer", Tick.FailedRun, run: true, error: UsageLimit),
            M(29.1 - i, i, "reviewer", Tick.FailedRun, run: true, error: UsageLimit),
            M(29 - i, i, "reviewer", "done", run: true),
        }).ToList();   // on main: 4 of each PR's 6 runs redone, 67% of cost
        var limits = new MetricLimitsConfig { MinSample = 3, RedoneCostAbove = 0.6 };
        foreach (var e in events)
        {
            e["cost_usd"] = 1.0;
        }

        Assert.DoesNotContain(Detectors.MetricLimits(events, limits, MetricNow - TimeSpan.FromDays(7), MetricNow),
            f => f.Fingerprint == "metric:reruns:o/shop");
    }

    [Fact]
    public void A_redone_runs_finding_cites_no_run_a_usage_limit_stopped()
    {
        // two review rounds per PR above the limit, with a throttled review in between
        var events = Enumerable.Range(1, 3).SelectMany(i => new[]
        {
            M(40 - i, i, "developer", "done", run: true),
            M(39 - i, i, "reviewer", "done", run: true),
            M(39 - i, i, "reviewer", "changes", to: "in-dev"),
            M(38 - i, i, "developer", "done", run: true),
            M(37 - i, i, "reviewer", Tick.FailedRun, run: true, error: UsageLimit),
            M(36 - i, i, "reviewer", "done", run: true),
            M(36 - i, i, "reviewer", "changes", to: "in-dev"),
            M(35 - i, i, "developer", "done", run: true),
            M(34 - i, i, "reviewer", "done", run: true),
        }).ToList();
        foreach (var e in events.Where(e => e["model"] is not null))
        {
            e["cost_usd"] = e["outcome"]!.ToString() == Tick.FailedRun ? 1.0 : 2.0;
        }

        var limits = new MetricLimitsConfig { MinSample = 3, RedoneCostAbove = 0.6 };
        var reruns = Assert.Single(Detectors.MetricLimits(events, limits, MetricNow - TimeSpan.FromDays(7), MetricNow),
            f => f.Fingerprint == "metric:reruns:o/shop");

        var throttled = events.Where(e => e["error"] is not null).Select(e => e["id"]!.ToString()).ToHashSet();
        Assert.Equal(12, reruns.Evidence.Count);   // per PR: the developer twice and the reviewer twice again
        Assert.DoesNotContain(reruns.Evidence, x => throttled.Contains(x.Id));
    }

    /// <summary>Per issue a design, then two more after <paramref name="outcome"/> of <paramref name="stage"/>: two thirds of the cost redone.</summary>
    private static List<JsonObject> Redesigned(int issues, string stage, string outcome)
    {
        var events = Enumerable.Range(1, issues).SelectMany(i => new[]
        {
            M(40 - (i * 0.1), i, "ux_designer", "done", run: true),
            M(39 - (i * 0.1), i, stage, outcome),
            M(38 - (i * 0.1), i, "ux_designer", "done", run: true),
            M(37 - (i * 0.1), i, stage, outcome),
            M(36 - (i * 0.1), i, "ux_designer", "done", run: true),
        }).ToList();
        foreach (var e in events.Where(e => e["model"] is not null))
        {
            e["cost_usd"] = 1.0;
        }

        return events;
    }

    private static List<Finding> RedoneFindings(IReadOnlyList<JsonObject> events) =>
        [.. Detectors.MetricLimits(events, new MetricLimitsConfig { MinSample = 3, RedoneCostAbove = 0.6 }, MetricNow - TimeSpan.FromDays(7), MetricNow)
            .Where(f => f.Fingerprint == "metric:reruns:o/shop")];

    [Theory]
    [InlineData("answer")]
    [InlineData("pick")]
    [InlineData("rebuild")]
    public void Runs_daniel_asked_for_are_no_redone_runs_finding(string command) =>
        Assert.Empty(RedoneFindings(Redesigned(4, "command", command)));   // household's first design, three versions on request

    [Fact]
    public void Runs_the_factory_redid_are_a_finding_on_enough_issues_only()
    {
        var found = Assert.Single(RedoneFindings(Redesigned(3, "spec_critic", "changes")));
        Assert.Equal("o/shop: Cost of runs the factory redid is 67% (above 60%)", found.Title);
        Assert.Contains("on 3 items", found.Explanation, StringComparison.Ordinal);
        Assert.Equal(6, found.Count);

        Assert.Empty(RedoneFindings(Redesigned(2, "spec_critic", "changes")));   // six runs, but two issues
    }

    [Fact]
    public void A_finding_cites_only_the_runs_the_factory_redid()
    {
        var events = Redesigned(15, "spec_critic", "changes");
        events.AddRange(Redesigned(1, "command", "answer").Select(e =>
        {
            e["issue"] = 20;
            e["id"] = "asked-" + e["id"];
            return e;
        }));

        var found = Assert.Single(RedoneFindings(events));   // 30 of 48 runs

        Assert.Equal(30, found.Count);
        Assert.DoesNotContain(found.Evidence, x => x.Issue == 20);
    }

    [Fact]
    public void Too_few_items_or_a_limit_of_zero_is_no_finding()
    {
        Assert.Empty(Detectors.MetricLimits(MetricStory(), Limits(minSample: 4), MetricNow - TimeSpan.FromDays(7), MetricNow));
        Assert.Empty(Detectors.MetricLimits(MetricStory(), new MetricLimitsConfig { MinSample = 1 }, MetricNow - TimeSpan.FromDays(7), MetricNow));
    }

    // ---- needs_you without the required approvals (ADR-128)

    private static readonly MetricLimitsConfig NeedsYou = new() { MinSample = 10, NeedsYouAbove = 0.4 };

    // `tickets` issues a stage ran on in the window; the first `asked` of them escalated, the first `signed` waited for a sign-off
    private static List<JsonObject> NeedsYouStory(int tickets, int asked, int signed)
    {
        var events = new List<JsonObject>();
        for (var i = 1; i <= tickets; i++)
        {
            events.Add(M(50, i, "developer", "done", run: true));
            if (i <= asked)
            {
                events.Add(M(40, i, "developer", "escalate", to: "needs-human", from: "in-dev"));
            }

            if (i <= signed)
            {
                events.Add(M(30, i, "plan_critic", "approve", to: "needs-human", from: "plan-review"));
                events.Add(M(20, i, "ux_designer", "done", to: "needs-human", from: "design"));
            }
        }

        return events;
    }

    private static IReadOnlyList<Finding> NeedsYouFindings(List<JsonObject> events) =>
        [.. Detectors.MetricLimits(events, NeedsYou, MetricNow - TimeSpan.FromDays(7), MetricNow).Where(f => f.Fingerprint.StartsWith("metric:needs_you", StringComparison.Ordinal))];

    [Fact]
    public void Approval_requests_alone_cannot_tip_needs_you_past_its_limit()
    {
        Assert.Empty(NeedsYouFindings(NeedsYouStory(tickets: 10, asked: 0, signed: 10)));
        Assert.Empty(NeedsYouFindings(NeedsYouStory(tickets: 10, asked: 4, signed: 10)));   // 40% is at the limit, not past it
        Assert.DoesNotContain(Detectors.MetricLimits(NeedsYouStory(10, 0, 10), NeedsYou, MetricNow - TimeSpan.FromDays(7), MetricNow),
            f => f.Fingerprint.Contains("required_approvals", StringComparison.Ordinal));
    }

    [Fact]
    public void Five_questions_in_ten_tickets_file_but_an_above_limit_sample_of_nine_does_not()
    {
        Assert.Single(NeedsYouFindings(NeedsYouStory(tickets: 10, asked: 5, signed: 0)));
        Assert.Empty(NeedsYouFindings(NeedsYouStory(tickets: 9, asked: 9, signed: 0)));
    }

    [Fact]
    public void A_needs_you_finding_shows_the_revised_share_and_cites_no_approval_request()
    {
        var events = NeedsYouStory(tickets: 10, asked: 5, signed: 10);
        events.Add(M(10, 50, "developer", "escalate", to: "needs-human", from: "in-dev"));          // inactive ticket: still evidence
        events.Add(M(10, 51, "plan_critic", "approve", to: "needs-human", from: "plan-review"));   // inactive ticket's approval: not

        var f = Assert.Single(NeedsYouFindings(events));

        Assert.Equal("metric:needs_you:o/shop", f.Fingerprint);
        Assert.Equal("o/shop: Tickets that needed you is 50% (above 40%)", f.Title);
        Assert.Contains("for anything but a required approval request", f.Explanation, StringComparison.Ordinal);
        Assert.Contains("Over the window it was 50% (5 questions) on 10 items", f.Explanation, StringComparison.Ordinal);
        Assert.Equal(6, f.Count);
        Assert.All(f.Evidence, e => Assert.Equal("escalate", e.Outcome));
        Assert.Equal([1, 2, 3, 4, 5, 50], f.Evidence.Select(e => e.Issue).Order());
    }
}
