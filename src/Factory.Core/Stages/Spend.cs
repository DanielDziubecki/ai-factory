using System.Globalization;
using System.Text.Json.Nodes;

namespace Factory.Core.Stages;

/// <summary>A share of failed stage runs: how many ran and how many of them failed.</summary>
public sealed record FailureRate(int Runs, int Failures)
{
    public double Rate => Runs == 0 ? 0 : (double)Failures / Runs;
}

/// <summary>
/// What the factory spent, in estimated USD, from the events' <c>cost_usd</c> (ADR-010, ADR-040),
/// and how its stage runs went. Only the factory's own event log, never issue text; an event
/// without <c>cost_usd</c> (older ones, label moves, refusals) counts as 0. Lines the tick writes
/// about itself (<c>stage: tick</c>) and status repairs are not stage runs and never count.
/// </summary>
public static class Spend
{
    /// <summary>The outcome of the move to needs-human when a ticket reached budgets.yml per_ticket_usd.</summary>
    public const string TicketOutcome = "ticket_budget_exceeded";

    /// <summary>The stage name of the lines the tick writes about itself, which are not stage runs.</summary>
    public const string TickStage = "tick";

    /// <summary>The event's estimated cost, 0 without one.</summary>
    public static double Cost(JsonObject e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return e["cost_usd"] is JsonValue v && v.TryGetValue<double>(out var usd) && usd > 0 ? usd : 0;
    }

    /// <summary>All products' spend in the UTC month <paramref name="now"/> is in.</summary>
    public static double Month(IEnumerable<JsonObject> events, DateTimeOffset now)
    {
        var start = new DateTimeOffset(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var end = start.AddMonths(1);
        return events.Where(e => Ts(e) is { } ts && ts >= start && ts < end).Sum(Cost);
    }

    /// <summary>
    /// One ticket's spend since its last budget stop: a human who sends it back after the stop
    /// gives it another per_ticket_usd, the way an answer gives a loop another round count.
    /// </summary>
    public static double Ticket(IEnumerable<JsonObject> events, string repo, int issue)
    {
        var mine = events.Where(e => e["repo"]?.ToString() == repo && IssueOf(e) == issue).ToList();
        var stop = mine.FindLastIndex(e => e["outcome"]?.ToString() == TicketOutcome && e["to_status"] is JsonValue);
        return mine.Skip(stop + 1).Sum(Cost);
    }

    /// <summary>
    /// Stage runs that ended in the hour before <paramref name="now"/>, all products: each run's
    /// event (it names its model) and each crash (ADR-038). A run fails when it had no valid
    /// output (<c>needs_human</c>, a throttled run included) or crashed. A daily-limit refusal
    /// names a model but ran nothing, so it isn't a run. One issue's failures count once (ADR-070):
    /// that issue already went to Daniel, and the breaker is for what breaks many issues at once.
    /// </summary>
    /// <summary>The outcome of Daniel's reset of the failure-rate breaker from the panel (ADR-082).</summary>
    public const string BreakerReset = "breaker_reset";

    public static FailureRate LastHour(IEnumerable<JsonObject> events, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(events);
        var all = events as IReadOnlyCollection<JsonObject> ?? [.. events];
        var from = now - TimeSpan.FromHours(1);
        // ADR-082: Daniel's reset starts the window again; runs before it no longer count
        var reset = all.Where(e => e["stage"]?.ToString() == Tick.Ui && e["outcome"]?.ToString() == BreakerReset)
            .Select(Ts).Where(t => t is { } at && at <= now).Max();
        if (reset is { } r && r > from)
        {
            from = r;
        }

        // a chat turn (ADR-054, ADR-064) is no stage run: it counts against the day's runs and the spend, not this breaker
        var runs = all.Where(e => e["stage"]?.ToString() is { } stage && stage != TickStage && stage != StatusRepair.Stage && !Chat.IssueChat.IsChat(stage)
                && Ts(e) is { } ts && ts > from && ts <= now
                && (e["outcome"]?.ToString() == Tick.Crashed
                    || (e["model"] is JsonValue && e["outcome"]?.ToString() is { } outcome && outcome != "budget_exceeded")))
            .ToList();
        // ADR-127: a run a provider's usage limit stopped retries by itself after the pause: it isn't a failure
        var failures = runs.Where(e => e["outcome"]?.ToString() is Tick.Crashed or Tick.FailedRun && !Tick.IsThrottled(e))
            .Select((e, i) => IssueOf(e) is { } issue ? $"{e["repo"]}#{issue}" : $"run {i}")   // a failure with no issue counts alone
            .Distinct(StringComparer.Ordinal)
            .Count();
        return new(runs.Count, failures);
    }

    /// <summary>The event's time, or null when it has none that parses.</summary>
    public static DateTimeOffset? Ts(JsonObject e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return DateTimeOffset.TryParse(e["ts"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts) ? ts : null;
    }

    private static int? IssueOf(JsonObject e) => e["issue"] is JsonValue n && n.TryGetValue<int>(out var number) ? number : null;
}
