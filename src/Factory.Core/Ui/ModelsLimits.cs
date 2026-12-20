using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Core.Attention;
using Factory.Core.Chat;
using Factory.Core.Stages;

namespace Factory.Core.Ui;

/// <summary>
/// One provider of models.yml as the panel shows it (ADR-115): its model, the roles that may run on it, its
/// share, and what the factory's own events say of it: tokens in the last 7 days (the load ADR-107 picks by),
/// runs today and the last time it answered with its usage or rate limit. Nothing is read from the provider,
/// so this is the factory's use, not the subscription's own meter.
/// </summary>
public sealed record ProviderRow(
    string Name, string Provider, string Model, double Share, IReadOnlyList<string> Roles, IReadOnlyList<string> Fallback,
    long Tokens7d, double LoadPct, int RunsToday, DateTimeOffset? LastLimitHit, bool LimitHitRecently);

/// <summary>One of budgets.yml's limits: what it limits, its value, and how much of it is used now when the events tell.</summary>
public sealed record LimitRow(string Name, string Key, double Limit, double? Used, string Unit);

public sealed record ModelsLimitsView(DateTimeOffset Now, IReadOnlyList<ProviderRow> Providers, IReadOnlyList<LimitRow> Limits);

/// <summary>Which models the factory can run on and how much of its limits it uses (ADR-115). Pure, so every number is tested.</summary>
public static class ModelsLimits
{
    /// <summary>A limit hit within this long is shown as recent: the provider may still be paused.</summary>
    public static readonly TimeSpan Recent = TimeSpan.FromHours(5);

    public static ModelsLimitsView Build(ModelsConfig models, BudgetsConfig budgets, IReadOnlyList<JsonObject> events, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(budgets);
        ArgumentNullException.ThrowIfNull(events);
        var since = now - ProviderBalance.Window;
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var tokens = new Dictionary<string, long>(StringComparer.Ordinal);
        var runs = new Dictionary<string, int>(StringComparer.Ordinal);
        var hits = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var e in events)
        {
            if (Spend.Ts(e) is not { } at || at > now)
            {
                continue;
            }

            if (Family(e) is { } family)
            {
                if (at >= since)
                {
                    tokens[family] = tokens.GetValueOrDefault(family) + Count(e, "tokens_in") + Count(e, "tokens_out");
                }

                if (at >= today)
                {
                    runs[family] = runs.GetValueOrDefault(family) + 1;
                }

                // a run that failed on its own provider's limit, with no fallback to go on with
                if (e["fallback_from"] is null && Tick.IsThrottledError(e["error"]?.ToString()))
                {
                    Hit(hits, family, at);
                }
            }

            // a run that went on with a fallback: the provider it left hit its limit (ADR-085)
            if (e["fallback_from"]?.ToString() is { Length: > 0 } from)
            {
                Hit(hits, from, at);
            }
        }

        var total = tokens.Values.Sum();
        var providers = models.Providers.Select(p =>
        {
            var family = p.Value.Provider;
            var used = tokens.GetValueOrDefault(family);
            DateTimeOffset? hit = hits.TryGetValue(family, out var h) ? h : null;
            return new ProviderRow(
                p.Key, family, p.Value.Model ?? "", p.Value.Share, RolesOf(models, p.Key), p.Value.Fallback,
                used, total > 0 ? Math.Round(100.0 * used / total, 1) : 0, runs.GetValueOrDefault(family), hit,
                hit is { } t && now - t <= Recent);
        }).ToList();

        var r = budgets.RateLimits;
        var runsToday = Dashboard.RunsToday(events, now);
        var chatsToday = events.Count(e => Spend.Ts(e) is { } t && t >= today && t <= now && e["model"] is JsonValue
            && IssueChat.IsChat(e["stage"]?.ToString()));
        var limits = new List<LimitRow>
        {
            new("Model runs today", "rate_limits.stage_runs_per_day", r.StageRunsPerDay, runsToday, "runs"),
            new("Chat turns today", "rate_limits.chat_turns_per_day", r.ChatTurnsPerDay, chatsToday, "turns"),
            new("Merges without you today", "rate_limits.auto_merges_per_day", r.AutoMergesPerDay, MergeGate.MergedToday(events, now), "merges"),
            new("Spend this month (estimate)", "monthly_usd", budgets.MonthlyUsd, Math.Round(Spend.Month(events, now), 2), "USD"),
            new("Spend per ticket (estimate)", "per_ticket_usd", budgets.PerTicketUsd, null, "USD"),
            new("Agents at once", "rate_limits.tick_parallel", Math.Max(1, r.TickParallel), null, "stages"),
            new("Tickets in development at once", "rate_limits.wip_in_dev", r.WipInDev, null, "tickets"),
            new("Tickets in refinement at once", "rate_limits.wip_refining", r.WipRefining, null, "tickets"),
            new("Pause after a limit hit or crash", "rate_limits.retry_after_minutes", r.RetryAfter.TotalMinutes, null, "minutes"),
            new("Failed runs that stop the factory", "circuit_breakers.stage_failure_rate_1h", Math.Round(100 * budgets.CircuitBreakers.StageFailureRate1h, 1), null, "% of the last hour"),
        };
        return new ModelsLimitsView(now, providers, limits);
    }

    /// <summary>The roles that may run on the provider, as "role" or "role (model)" when the role runs its own model.</summary>
    public static IReadOnlyList<string> RolesOf(ModelsConfig models, string provider)
    {
        ArgumentNullException.ThrowIfNull(models);
        return [.. models.Roles
            .Where(r => r.Value.Provider == provider || r.Value.Pool.Contains(provider))
            .OrderBy(r => r.Key, StringComparer.Ordinal)
            .Select(r => r.Value.Provider == provider && r.Value.Model is { Length: > 0 } m ? $"{r.Key} ({m})" : r.Key)];
    }

    private static void Hit(Dictionary<string, DateTimeOffset> hits, string family, DateTimeOffset at)
    {
        if (!hits.TryGetValue(family, out var seen) || at > seen)
        {
            hits[family] = at;
        }
    }

    // the provider family a run used: its `family`, else the part of its model before the slash
    private static string? Family(JsonObject e) =>
        e["family"]?.ToString() is { Length: > 0 } f ? f
        : e["model"]?.ToString() is { } m && m.IndexOf('/', StringComparison.Ordinal) is > 0 and var i ? m[..i] : null;

    private static long Count(JsonObject e, string key) =>
        e[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;

    /// <summary>Invariant text for a number, for messages.</summary>
    public static string Num(double n) => n.ToString("0.##", CultureInfo.InvariantCulture);
}
