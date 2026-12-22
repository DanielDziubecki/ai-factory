using System.Text.Json.Nodes;
using Factory.Core.Stages;
using Factory.Core.Ui;

namespace Factory.Core.Tests;

public sealed class ModelsLimitsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private const string Models = """
        providers:
          claude:
            provider: claude-code
            model: claude-opus-5-5
            share: 1
          codex:
            provider: openai-codex
            model: gpt-6.2-sol
            share: 1
            fallback: [qwen, claude]
          qwen:
            provider: qwen-token-plan-individual
            model: qwen4-max
            share: 0.5
        roles:
          developer:
            provider: claude
            pool: [claude, codex, qwen]
            prompt: developer.md
            budget: dev
          reviewer:
            provider: codex
            pool: [codex, claude, qwen]
            prompt: reviewer.md
            budget: review
            input: pr
          spec_critic:
            provider: claude
            model: claude-sonnet-5-5
            prompt: spec-critic.md
            budget: critique
        """;

    private const string Budgets = """
        rate_limits:
          stage_runs_per_day: 1000
          auto_merges_per_day: 5
          wip_in_dev: 5
          wip_refining: 3
          retry_after_minutes: 30
          tick_parallel: 4
          chat_turns_per_day: 500
        per_ticket_usd: 100
        monthly_usd: 1000
        circuit_breakers:
          stage_failure_rate_1h: 0.2
        """;

    private static ModelsConfig M() => ModelsConfig.Parse(Models);

    private static BudgetsConfig B() => BudgetsConfig.Parse(Budgets);

    private static JsonObject Run(double hoursAgo, string model, string stage = "developer", long tokensIn = 0, long tokensOut = 0,
        string? fallbackFrom = null, string? error = null, string outcome = "done", double? cost = null)
    {
        var e = new JsonObject
        {
            ["ts"] = Now.AddHours(-hoursAgo).ToString("o"),
            ["stage"] = stage,
            ["model"] = model,
            ["family"] = model.Split('/')[0],
            ["outcome"] = outcome,
            ["tokens_in"] = tokensIn,
            ["tokens_out"] = tokensOut,
            ["load"] = (double)(tokensIn + tokensOut),
        };
        if (fallbackFrom is not null)
        {
            e["fallback_from"] = fallbackFrom;
        }

        if (error is not null)
        {
            e["error"] = error;
        }

        if (cost is not null)
        {
            e["cost_usd"] = cost;
        }

        return e;
    }

    private static ProviderRow P(ModelsLimitsView v, string name) => v.Providers.Single(p => p.Name == name);

    private static JsonObject Dev(double hoursAgo, string model, int issue, string outcome = "done", long ms = 600_000)
    {
        var e = Run(hoursAgo, model, outcome: outcome);
        e["repo"] = "o/shop";
        e["issue"] = issue;
        e["duration_ms"] = ms;
        return e;
    }

    // the reviewer's move of the issue: an event without a model, as the stage writes it
    private static JsonObject Review(double hoursAgo, int issue, string to) => new()
    {
        ["ts"] = Now.AddHours(-hoursAgo).ToString("o"),
        ["repo"] = "o/shop",
        ["issue"] = issue,
        ["stage"] = "reviewer",
        ["outcome"] = "done",
        ["to_status"] = to,
    };

    [Fact]
    public void A_provider_s_developer_quality_counts_its_results_and_the_reviews_that_sent_its_work_back()
    {
        // ADR-122: #1 and #2 by qwen, #3 by claude; qwen's #1 is sent back once, then approved after claude fixed it
        var events = new List<JsonObject>
        {
            Dev(10, "qwen-token-plan-individual/qwen4-max", 1, ms: 1_200_000),
            Review(9.5, 1, "in-dev"),
            Dev(9, "claude-code/claude-opus-5-5", 1, ms: 600_000),
            Review(8.5, 1, "ready-to-merge"),
            Dev(8, "qwen-token-plan-individual/qwen4-max", 2, outcome: "escalate", ms: 1_800_000),
            Dev(7, "claude-code/claude-opus-5-5", 3, ms: 600_000),
            Review(6.5, 3, "in-dev"),
            Review(6, 3, "ready-to-merge"),
            Run(5, "openai-codex/gpt-6.2-sol", stage: "reviewer"),
        };

        var v = ModelsLimits.Build(M(), B(), events, Now);
        var qwen = v.Providers.Single(p => p.Name == "qwen").Developer!;
        var claude = v.Providers.Single(p => p.Name == "claude").Developer!;

        Assert.Equal((2, 1, 1, 1, 25.0), (qwen.Runs, qwen.Results, qwen.Reviews, qwen.SentBack, qwen.MeanMinutes));
        Assert.Equal(50, qwen.ResultPct);
        Assert.Equal(100, qwen.SentBackPct);
        Assert.Equal((2, 2, 3, 1, 10.0), (claude.Runs, claude.Results, claude.Reviews, claude.SentBack, claude.MeanMinutes));
        Assert.Equal(33.3, claude.SentBackPct);
        Assert.Null(v.Providers.Single(p => p.Name == "codex").Developer);   // it reviewed, it wrote no code
    }

    [Fact]
    public void Developer_quality_leaves_out_runs_older_than_7_days()
    {
        var v = ModelsLimits.Build(M(), B(), [Dev(24 * 8, "qwen-token-plan-individual/qwen4-max", 1), Review(24 * 8 - 1, 1, "in-dev")], Now);

        Assert.Null(v.Providers.Single(p => p.Name == "qwen").Developer);
    }

    [Fact]
    public void Every_provider_shows_its_model_share_fallbacks_and_the_roles_that_may_run_on_it()
    {
        var v = ModelsLimits.Build(M(), B(), [], Now);

        Assert.Equal(["claude", "codex", "qwen"], v.Providers.Select(p => p.Name));
        var claude = P(v, "claude");
        Assert.Equal("claude-code", claude.Provider);
        Assert.Equal("claude-opus-5-5", claude.Model);
        Assert.Equal(["developer", "reviewer", "spec_critic (claude-sonnet-5-5)"], claude.Roles);
        Assert.Equal(["developer", "reviewer"], P(v, "codex").Roles);
        Assert.Equal(["qwen", "claude"], P(v, "codex").Fallback);
        Assert.Equal(0.5, P(v, "qwen").Share);
    }

    [Fact]
    public void No_token_count_or_share_is_shown_for_a_provider()
    {
        // ADR-150: a share of the factory's own tokens read as a subscription's meter, which nobody knows here
        var fields = typeof(ProviderRow).GetProperties().Select(p => p.Name).ToList();
        Assert.DoesNotContain(fields, n => n.Contains("Token", StringComparison.Ordinal) || n.Contains("Load", StringComparison.Ordinal));

        var js = File.ReadAllText(Path.Combine(FactoryPaths.Discover(AppContext.BaseDirectory).Root, "src", "Factory.Cli", "ui", "app.js"));
        foreach (var gone in new[] { "fmtTokens", "token_share", "mean_tokens", "load_pct", "tokens7d" })
        {
            Assert.DoesNotContain(gone, js, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Runs_today_count_from_midnight_utc()
    {
        var events = new[]
        {
            Run(1, "claude-code/claude-opus-5-5"),
            Run(11, "claude-code/claude-opus-5-5"),
            Run(13, "claude-code/claude-opus-5-5"), // yesterday
        };

        Assert.Equal(2, P(ModelsLimits.Build(M(), B(), events, Now), "claude").RunsToday);
    }

    [Fact]
    public void A_fallback_marks_the_provider_it_left_as_hitting_its_limit()
    {
        var events = new[] { Run(2, "claude-code/claude-opus-5-5", fallbackFrom: "openai-codex") };

        var v = ModelsLimits.Build(M(), B(), events, Now);

        Assert.Equal(Now.AddHours(-2), P(v, "codex").LastLimitHit);
        Assert.True(P(v, "codex").LimitHitRecently);
        Assert.Null(P(v, "claude").LastLimitHit);
    }

    [Fact]
    public void A_run_that_failed_on_its_own_usage_limit_is_a_limit_hit_and_an_old_one_is_not_recent()
    {
        var events = new[]
        {
            Run(10, "qwen-token-plan-individual/qwen4-max", outcome: "failed", error: "pi's provider stopped with error: usage limit reached"),
            Run(9, "qwen-token-plan-individual/qwen4-max", outcome: "failed", error: "a test failed"),
        };

        var qwen = P(ModelsLimits.Build(M(), B(), events, Now), "qwen");

        Assert.Equal(Now.AddHours(-10), qwen.LastLimitHit);
        Assert.False(qwen.LimitHitRecently);
    }

    [Fact]
    public void A_limit_wait_runs_from_the_hit_to_the_provider_s_next_answer_and_counts_per_window()
    {
        // ADR-129: Codex hit its limit 30 h ago and answered 26 h ago (4 h, outside the day); it hit again 3 h ago,
        // where a fallback to Claude left it, and hasn't answered since (3 h, up to now)
        const string limit = "pi's provider stopped with error: Codex error: The usage limit has been reached";
        var events = new[]
        {
            Run(30, "openai-codex/gpt-6.2-sol", stage: "reviewer", outcome: "needs_human", error: limit),
            Run(26, "openai-codex/gpt-6.2-sol", stage: "reviewer"),
            Run(3, "claude-code/claude-opus-5-5", stage: "reviewer", fallbackFrom: "openai-codex"),
            Run(1, "claude-code/claude-opus-5-5", stage: "reviewer"),
        };

        var v = ModelsLimits.Build(M(), B(), events, Now);

        Assert.Equal(3, P(v, "codex").WaitHoursDay);
        Assert.Equal(7, P(v, "codex").WaitHoursWeek);
        Assert.Equal(0, P(v, "claude").WaitHoursWeek);
    }

    [Fact]
    public void A_provider_that_said_when_its_limit_resets_shows_the_date()
    {
        // ADR-152: codex was left first, then qwen, and claude did the run
        var run = Run(6, "claude-code/claude-opus-5-5", fallbackFrom: "openai-codex");
        run["limit_resets"] = new JsonObject { ["qwen-token-plan-individual"] = "2027-01-20T16:00:00+00:00" };

        var v = ModelsLimits.Build(M(), B(), [run], Now.AddHours(1));

        Assert.Equal(new DateTimeOffset(2027, 1, 20, 16, 0, 0, TimeSpan.Zero), P(v, "qwen").LimitResetsAt);
        Assert.Equal(Now.AddHours(-6), P(v, "qwen").LastLimitHit);
        Assert.Equal(7, P(v, "qwen").WaitHoursDay);
        Assert.Null(P(v, "codex").LimitResetsAt);
    }

    [Fact]
    public void A_fallback_that_hit_its_own_limit_too_puts_both_providers_on_their_limit()
    {
        // ADR-129: 2026-12-21, a reviewer run went from Qwen to Codex and Codex answered with its usage limit too
        var events = new[]
        {
            Run(2, "openai-codex/gpt-6.2-sol", stage: "reviewer", fallbackFrom: "qwen-token-plan-individual", outcome: "needs_human",
                error: "pi's provider stopped with error: Codex error: The usage limit has been reached"),
        };

        var v = ModelsLimits.Build(M(), B(), events, Now);

        Assert.Equal(2, P(v, "codex").WaitHoursDay);
        Assert.Equal(2, P(v, "qwen").WaitHoursDay);
        Assert.Equal(Now.AddHours(-2), P(v, "codex").LastLimitHit);
    }

    [Fact]
    public void A_wait_with_no_answer_since_is_cut_to_each_window()
    {
        // a hit 200 h ago and no answer since: the day counts 24 h of it, the week 168 h
        var events = new[]
        {
            Run(200, "qwen-token-plan-individual/qwen4-max", outcome: "needs_human", error: "usage limit reached"),
        };

        var qwen = P(ModelsLimits.Build(M(), B(), events, Now), "qwen");

        Assert.Equal(24, qwen.WaitHoursDay);
        Assert.Equal(168, qwen.WaitHoursWeek);
    }

    [Fact]
    public void Limits_come_from_budgets_yml_with_what_today_and_this_month_used()
    {
        var events = new[]
        {
            Run(1, "claude-code/claude-opus-5-5", cost: 1.25),
            Run(2, "claude-code/claude-sonnet-5-5", stage: "issue_chat", cost: 0.5),
            Run(24 * 3, "claude-code/claude-opus-5-5", cost: 2), // this month, not today
        };

        var limits = ModelsLimits.Build(M(), B(), events, Now).Limits.ToDictionary(l => l.Key);

        Assert.Equal(1000, limits["rate_limits.stage_runs_per_day"].Limit);
        Assert.Equal(2, limits["rate_limits.stage_runs_per_day"].Used);
        Assert.Equal(500, limits["rate_limits.chat_turns_per_day"].Limit);
        Assert.Equal(1, limits["rate_limits.chat_turns_per_day"].Used);
        Assert.Equal(0, limits["rate_limits.auto_merges_per_day"].Used);
        Assert.Equal(1000, limits["monthly_usd"].Limit);
        Assert.Equal(3.75, limits["monthly_usd"].Used);
        Assert.Equal(4, limits["rate_limits.tick_parallel"].Limit);
        Assert.Null(limits["rate_limits.tick_parallel"].Used);
        Assert.Equal(20, limits["circuit_breakers.stage_failure_rate_1h"].Limit);
        Assert.Equal(30, limits["rate_limits.retry_after_minutes"].Limit);
    }

    [Fact]
    public void A_run_without_a_family_counts_under_the_provider_before_the_slash_of_its_model()
    {
        var e = Run(1, "openai-codex/gpt-6.2-sol", tokensIn: 10);
        e.Remove("family");

        var codex = P(ModelsLimits.Build(M(), B(), [e], Now), "codex");

        Assert.Equal(1, codex.RunsToday);
    }
}
