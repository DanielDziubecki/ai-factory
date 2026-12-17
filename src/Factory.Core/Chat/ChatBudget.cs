using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Core.Notify;
using Factory.Core.Stages;

namespace Factory.Core.Chat;

/// <summary>
/// Whether a chat turn may run (ADR-054), from the factory's own event log, the way the stages' brakes
/// read it: a turn is a model run, so the month's budget, the day's stage runs and the ticket's budget
/// hold it like a stage, and the chats have a daily limit of their own, the issue chat and the idea chat
/// together (ADR-064). A draft has no ticket (issue null), so no ticket budget holds it. Null when it may
/// run; otherwise why not, in the factory's words.
/// </summary>
public static class ChatBudget
{
    public static string? Refusal(IReadOnlyList<JsonObject> events, BudgetsConfig budgets, string repo, int? issue, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(budgets);
        if (budgets.MonthlyUsd > 0 && Spend.Month(events, now) is var month && month >= budgets.MonthlyUsd)
        {
            return $"this month's estimated spend is {Usd(month)} of {Usd(budgets.MonthlyUsd)} (budgets.yml monthly_usd)";
        }

        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var runs = events.Where(e => Spend.Ts(e) is { } ts && ts >= today && ts <= now
            && e["model"] is JsonValue && e["outcome"]?.ToString() != "budget_exceeded" && !EventReader.IsWait(e)).ToList();
        var limit = budgets.RateLimits.StageRunsPerDay;
        if (limit > 0 && runs.Count >= limit)
        {
            return $"the daily limit of {Num(limit)} model runs is reached (budgets.yml rate_limits.stage_runs_per_day)";
        }

        var chats = budgets.RateLimits.ChatTurnsPerDay;
        var turns = runs.Count(e => IssueChat.IsChat(e["stage"]?.ToString()));
        if (chats <= 0 || turns >= chats)
        {
            return $"the daily limit of {Num(Math.Max(0, chats))} chat turns is reached (budgets.yml rate_limits.chat_turns_per_day)";
        }

        if (issue is { } number && budgets.PerTicketUsd > 0 && Spend.Ticket(events, repo, number) is var ticket && ticket >= budgets.PerTicketUsd)
        {
            return $"this ticket's estimated spend is {Usd(ticket)} of {Usd(budgets.PerTicketUsd)} (budgets.yml per_ticket_usd)";
        }

        return null;
    }

    private static string Usd(double usd) => "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}
