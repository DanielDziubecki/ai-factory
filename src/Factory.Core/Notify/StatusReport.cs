using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Factory.Core.Stages;

namespace Factory.Core.Notify;

/// <summary>An open issue for the status report: its number, title and labels as GitHub shows them now.</summary>
public sealed record StatusIssue(int Number, string Title, IReadOnlyList<string> Labels)
{
    /// <summary>The GitHub login that opened the issue, where the reader asked for it.</summary>
    public string? Author { get; init; }

    /// <summary>The issues it waits for (ADR-079), from its title and body, where the reader asked for the body.</summary>
    public IReadOnlyList<int> WaitsFor { get; init; } = [];

    public IReadOnlyList<string> Statuses => new OpenIssue(Number, Labels).Statuses;
}

/// <summary>
/// What `factory status` prints: where the pipeline stands right now, from GitHub's open issues
/// and the factory's own event log. Whether a tick runs, today's stage runs against the limit,
/// the issues per status in pipeline order with the last thing that happened to each, what waits
/// for Daniel, and the latest events. Pure: the command gathers the inputs. Titles and errors are
/// shown on one line, without control characters, cut to a fixed length.
/// </summary>
public static class StatusReport
{
    public const int TitleMax = 60;
    public const int ErrorMax = 140;

    public static string Build(string repo, IReadOnlyList<StatusIssue> issues, IReadOnlyList<JsonObject> events, IReadOnlyList<string> statusOrder,
        DateTimeOffset now, int dailyLimit, bool tickRunning, int recent = 10)
    {
        // the tick's journaled waits (ADR-041) say nothing happened: they are neither a last thing nor an event to list
        var mine = events.Where(e => e["repo"]?.ToString() == repo && !EventReader.IsWait(e)).ToList();
        var sb = new StringBuilder();
        var last = mine.LastOrDefault();
        sb.AppendLine(CultureInfo.InvariantCulture, $"{repo}, {now.UtcDateTime:yyyy-MM-dd HH:mm} UTC");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"tick: {(tickRunning ? "running now" : "idle")}; last event {(last is null ? "never" : Ago(last, now) + " ago")}");
        var today = mine.Count(e => IsRun(e) && Ts(e) is { } t && t >= new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero));
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"stage runs today: {today}{(dailyLimit > 0 ? $" of {Num(dailyLimit)} (budgets.yml rate_limits.stage_runs_per_day)" : "")}");

        var byIssue = mine.Where(e => IssueOf(e) is not null).GroupBy(e => IssueOf(e)!.Value).ToDictionary(g => g.Key, g => g.Last());
        var withStatus = issues.Where(i => i.Statuses.Count > 0).ToList();
        sb.AppendLine();
        sb.AppendLine("issues by status:");
        if (withStatus.Count == 0)
        {
            sb.AppendLine("  none open");
        }

        foreach (var group in withStatus.GroupBy(i => i.Statuses.Count == 1 ? i.Statuses[0] : "(several statuses)")
                     .OrderBy(g => Rank(statusOrder, g.Key)).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  {group.Key} ({group.Count()})");
            foreach (var issue in group.OrderBy(i => i.Number))
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"    #{Num(issue.Number)} {Line(issue.Title, TitleMax)}{LastOf(byIssue, issue.Number, now)}");
            }
        }

        var waiting = withStatus.Where(i => i.Statuses is ["needs-human"] || Approved(byIssue, i) || Held(i)).OrderBy(i => i.Number).ToList();
        sb.AppendLine();
        sb.AppendLine("waits for you:");
        if (waiting.Count == 0)
        {
            sb.AppendLine("  nothing");
        }

        foreach (var issue in waiting)
        {
            var e = byIssue.GetValueOrDefault(issue.Number);
            var why = Approved(byIssue, issue)
                ? "the review approved its PR: merge it"
                : Held(issue) ? "the merge gate held its PR for you: " + Line(SecretMasker.Mask(e?["reason"]?.ToString() ?? "see the issue's last comment"), ErrorMax)
                : (e?["error"] ?? e?["reason"])?.ToString() is { Length: > 0 } error ? Line(SecretMasker.Mask(error), ErrorMax) : "see the issue's last comment";
            sb.AppendLine(CultureInfo.InvariantCulture, $"  #{Num(issue.Number)} {Line(issue.Title, TitleMax)}: {why}");
        }

        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"last {Num(recent)} events:");
        foreach (var e in mine.TakeLast(recent))
        {
            var issue = IssueOf(e) is { } n ? $"#{Num(n)} " : "";
            var move = e["from_status"] is not null && e["to_status"] is not null ? $" {e["from_status"]} → {e["to_status"]}" : "";
            sb.AppendLine(CultureInfo.InvariantCulture, $"  {Ago(e, now),7} ago  {issue}{e["stage"]} {e["outcome"]}{move}");
        }

        return sb.ToString();
    }

    // the merge gate's hold (ADR-035): ready-to-merge with attention.yml's needs_human label
    private static bool Held(StatusIssue issue) =>
        issue.Statuses is ["ready-to-merge"] && issue.Labels.Contains("attention:needs-human", StringComparer.Ordinal);

    private static bool Approved(Dictionary<int, JsonObject> byIssue, StatusIssue issue) =>
        issue.Statuses is ["in-review"] && byIssue.GetValueOrDefault(issue.Number) is { } e
        && e["stage"]?.ToString() == "reviewer" && e["outcome"]?.ToString() == Tick.Approved;

    private static string LastOf(Dictionary<int, JsonObject> byIssue, int issue, DateTimeOffset now) =>
        byIssue.GetValueOrDefault(issue) is { } e ? $"  ({e["stage"]} {e["outcome"]}, {Ago(e, now)} ago)" : "";

    // a stage run names its model; label moves and commands don't (EventReader.WithinDailyRuns)
    private static bool IsRun(JsonObject e) => e["model"] is JsonValue && e["outcome"]?.ToString() != "budget_exceeded";

    private static int? IssueOf(JsonObject e) => e["issue"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;

    private static DateTimeOffset? Ts(JsonObject e) =>
        DateTimeOffset.TryParse(e["ts"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var ts) ? ts : null;

    private static int Rank(IReadOnlyList<string> order, string status)
    {
        var i = order.ToList().IndexOf(status);
        return i < 0 ? int.MaxValue : i;
    }

    /// <summary>How long ago, at most two units: "45s", "12m", "3h 05m", "2d 04h".</summary>
    public static string Ago(JsonObject e, DateTimeOffset now) => Ts(e) is { } ts ? Span(now - ts) : "?";

    public static string Span(TimeSpan d)
    {
        if (d < TimeSpan.Zero)
        {
            d = TimeSpan.Zero;
        }

        return d.TotalMinutes < 1 ? $"{Num((int)d.TotalSeconds)}s"
            : d.TotalHours < 1 ? $"{Num((int)d.TotalMinutes)}m"
            : d.TotalDays < 1 ? $"{Num((int)d.TotalHours)}h {d.Minutes:00}m"
            : $"{Num((int)d.TotalDays)}d {d.Hours:00}h";
    }

    /// <summary>One line: control characters become spaces, cut to <paramref name="max"/> characters.</summary>
    public static string Line(string text, int max)
    {
        var line = new string([.. text.Select(c => char.IsControl(c) ? ' ' : c)]).Trim();
        return line.Length <= max ? line : line[..(max - 1)] + "…";
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}
