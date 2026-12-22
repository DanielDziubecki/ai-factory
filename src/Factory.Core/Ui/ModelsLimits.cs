using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Core.Attention;
using Factory.Core.Chat;
using Factory.Core.Stages;

namespace Factory.Core.Ui;

/// <summary>
/// One provider of models.yml as the panel shows it (ADR-115): its model, the roles that may run on it, its
/// share, and what the factory's own events say of it: tokens in the last 7 days and its part of the weighted load ADR-107 picks by (ADR-139),
/// runs today and the last time it answered with its usage or rate limit. `WaitHoursDay` and `WaitHoursWeek` are how
/// long it was at its limit in the last 24 hours and 7 days (ADR-129): from a limit hit to its next answer. Nothing is read from the provider,
/// so this is the factory's use, not the subscription's own meter.
/// </summary>
public sealed record ProviderRow(
    string Name, string Provider, string Model, double Share, IReadOnlyList<string> Roles, IReadOnlyList<string> Fallback,
    long Tokens7d, double LoadPct, int RunsToday, DateTimeOffset? LastLimitHit, bool LimitHitRecently,
    DeveloperQuality? Developer = null, double WaitHoursDay = 0, double WaitHoursWeek = 0);

/// <summary>
/// How the provider's developer runs of the last 7 days went (ADR-122): how many ended with a result, how many of the
/// reviews that followed one of its results sent the work back to development, and its mean run time. Null when it
/// ran no developer stage in the window.
/// </summary>
public sealed record DeveloperQuality(int Runs, int Results, int Reviews, int SentBack, double MeanMinutes)
{
    public double ResultPct => Runs > 0 ? Math.Round(100.0 * Results / Runs, 1) : 0;

    public double SentBackPct => Reviews > 0 ? Math.Round(100.0 * SentBack / Reviews, 1) : 0;
}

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
        var loads = new Dictionary<string, double>(StringComparer.Ordinal);
        var runs = new Dictionary<string, int>(StringComparer.Ordinal);
        var hits = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var dev = new Dictionary<string, (int Runs, int Results, int Reviews, int SentBack, double Ms)>(StringComparer.Ordinal);
        var lastDev = new Dictionary<string, string>(StringComparer.Ordinal);   // repo#issue: the family of its last developer result
        foreach (var e in events)
        {
            if (Spend.Ts(e) is not { } at || at > now)
            {
                continue;
            }

            Quality(e, at >= since, dev, lastDev);
            if (Family(e) is { } family)
            {
                if (at >= since && ProviderBalance.LoadOf(e) is { } load)
                {
                    loads[family] = loads.GetValueOrDefault(family) + load;
                    tokens[family] = tokens.GetValueOrDefault(family) + Count(e, "tokens_in") + Count(e, "tokens_out");
                }

                if (at >= today)
                {
                    runs[family] = runs.GetValueOrDefault(family) + 1;
                }

                // a run that ended on the limit of the provider it ran on last (ADR-129: after a fallback too)
                if (Tick.IsThrottledError(e["error"]?.ToString()))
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

        var waits = Waits(events, now);
        var total = loads.Values.Sum();
        var providers = models.Providers.Select(p =>
        {
            var family = p.Value.Provider;
            var used = tokens.GetValueOrDefault(family);
            DateTimeOffset? hit = hits.TryGetValue(family, out var h) ? h : null;
            return new ProviderRow(
                p.Key, family, p.Value.Model ?? "", p.Value.Share, RolesOf(models, p.Key), p.Value.Fallback,
                used, total > 0 ? Math.Round(100.0 * loads.GetValueOrDefault(family) / total, 1) : 0, runs.GetValueOrDefault(family), hit,
                hit is { } t && now - t <= Recent,
                dev.TryGetValue(family, out var d) && d.Runs > 0
                    ? new DeveloperQuality(d.Runs, d.Results, d.Reviews, d.SentBack, Math.Round(d.Ms / d.Runs / 60000, 1)) : null,
                Hours(waits, family, now - TimeSpan.FromDays(1), now), Hours(waits, family, now - TimeSpan.FromDays(7), now));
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

    /// <summary>
    /// When each provider family was at its usage or rate limit (ADR-129): from a limit hit (a run that ended on its limit,
    /// or a fallback that left it) to its next run that answered, or to now while none has. The factory's own view: a
    /// provider nothing asked after a hit stays counted until something does.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<(DateTimeOffset From, DateTimeOffset To)>> Waits(IReadOnlyList<JsonObject> events, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(events);
        var open = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var spans = new Dictionary<string, List<(DateTimeOffset, DateTimeOffset)>>(StringComparer.Ordinal);
        void Start(string family, DateTimeOffset at) => open.TryAdd(family, at);
        void Stop(string family, DateTimeOffset at)
        {
            if (open.Remove(family, out var from))
            {
                (spans.TryGetValue(family, out var l) ? l : spans[family] = []).Add((from, at));
            }
        }

        foreach (var (e, at) in events.Select(e => (e, Spend.Ts(e))).Where(x => x.Item2 is { } t && t <= now)
                     .Select(x => (x.e, x.Item2!.Value)).OrderBy(x => x.Value))
        {
            if (e["fallback_from"]?.ToString() is { Length: > 0 } from)
            {
                Start(from, at);
            }

            if (e["model"] is JsonValue && Family(e) is { } family)
            {
                if (Tick.IsThrottledError(e["error"]?.ToString()))
                {
                    Start(family, at);
                }
                else
                {
                    Stop(family, at);
                }
            }
        }

        foreach (var family in open.Keys.ToList())
        {
            Stop(family, now);
        }

        return spans.ToDictionary(s => s.Key, s => (IReadOnlyList<(DateTimeOffset From, DateTimeOffset To)>)s.Value, StringComparer.Ordinal);
    }

    /// <summary>The hours of the family's limit waits that fall between <paramref name="from"/> and <paramref name="to"/>, to one decimal.</summary>
    public static double Hours(IReadOnlyDictionary<string, IReadOnlyList<(DateTimeOffset From, DateTimeOffset To)>> waits, string family, DateTimeOffset from, DateTimeOffset to)
    {
        ArgumentNullException.ThrowIfNull(waits);
        var total = waits.TryGetValue(family, out var spans)
            ? spans.Sum(s => Math.Max(0, ((s.To < to ? s.To : to) - (s.From > from ? s.From : from)).TotalHours))
            : 0;
        return Math.Round(total, 1);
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

    // ADR-122: a developer run counts for its family; a reviewer's move of the issue counts for the family of the issue's
    // last developer result, and a move back to in-dev is work sent back
    private static void Quality(JsonObject e, bool inWindow, Dictionary<string, (int Runs, int Results, int Reviews, int SentBack, double Ms)> dev,
        Dictionary<string, string> lastDev)
    {
        var stage = e["stage"]?.ToString();
        var key = $"{e["repo"]}#{e["issue"]}";
        if (stage == "developer" && e["model"] is JsonValue && Family(e) is { } family)
        {
            var done = e["outcome"]?.ToString() == "done";
            if (done)
            {
                lastDev[key] = family;
            }

            if (inWindow)
            {
                var d = dev.GetValueOrDefault(family);
                dev[family] = (d.Runs + 1, d.Results + (done ? 1 : 0), d.Reviews, d.SentBack, d.Ms + Count(e, "duration_ms"));
            }
        }
        else if (stage == "reviewer" && e["model"] is null && e["to_status"]?.ToString() is { Length: > 0 } to && inWindow
            && lastDev.TryGetValue(key, out var by))
        {
            var d = dev.GetValueOrDefault(by);
            dev[by] = (d.Runs, d.Results, d.Reviews + 1, d.SentBack + (to == "in-dev" ? 1 : 0), d.Ms);
        }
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
