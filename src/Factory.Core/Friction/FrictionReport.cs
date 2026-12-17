using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Core.Stages;

namespace Factory.Core.Friction;

/// <summary>
/// A friction issue or a factory-ops PR as `factory ui` and the daily summary show them (ADR-057):
/// built from the events the judge and factory-ops write, never from GitHub text. <c>Kind</c> is
/// <c>friction</c> or <c>ops_pr</c>; the link is made from the factory's repo and the number.
/// </summary>
public sealed record FrictionRow(string Kind, int Issue, int? Pr, string What, DateTimeOffset? At, string Url);

public static class FrictionReport
{
    /// <summary>The newest event of each friction issue and each factory-ops PR in the factory's repo since <paramref name="since"/>, newest first.</summary>
    public static IReadOnlyList<FrictionRow> Rows(IReadOnlyList<JsonObject> events, string repo, DateTimeOffset since)
    {
        ArgumentNullException.ThrowIfNull(events);
        var mine = events.Where(e => string.Equals(e["repo"]?.ToString(), repo, StringComparison.OrdinalIgnoreCase)
            && Spend.Ts(e) is { } ts && ts >= since && e["issue"] is JsonValue).ToList();
        var friction = mine
            .Where(e => e["stage"]?.ToString() == Detectors.JudgeStage
                && e["outcome"]?.ToString() is FrictionIssues.OpenedOutcome or FrictionIssues.UpdatedOutcome)
            .GroupBy(Issue)
            .Select(g => g.Last())
            .Select(e => new FrictionRow("friction", Issue(e), null, What(e), Spend.Ts(e), $"https://github.com/{repo}/issues/{Num(Issue(e))}"));
        var prs = mine
            .Where(e => e["stage"]?.ToString() == "factory_ops" && e["outcome"]?.ToString() == "pr_opened" && e["pr"] is JsonValue)
            .GroupBy(e => e["pr"]!.GetValue<int>())
            .Select(g => g.Last())
            .Select(e => new FrictionRow("ops_pr", Issue(e), e["pr"]!.GetValue<int>(), What(e), Spend.Ts(e), $"https://github.com/{repo}/pull/{Num(e["pr"]!.GetValue<int>())}"));
        return [.. friction.Concat(prs).OrderByDescending(r => r.At)];
    }

    /// <summary>The daily summary's lines (ADR-021): what the judge filed and what factory-ops proposed in the period; none when nothing.</summary>
    public static IReadOnlyList<string> SummaryLines(IReadOnlyList<JsonObject> events, string repo, DateTimeOffset since)
    {
        var rows = Rows(events, repo, since);
        if (rows.Count == 0)
        {
            return [];
        }

        var lines = new List<string> { "The factory's own friction (ADR-057; merging a fix is yours):" };
        lines.AddRange(rows.Select(r => r.Kind == "ops_pr"
            ? $"- factory-ops PR #{Num(r.Pr!.Value)} for #{Num(r.Issue)}: {r.What} {r.Url}"
            : $"- friction #{Num(r.Issue)}: {r.What} {r.Url}"));
        return lines;
    }

    private static int Issue(JsonObject e) => e["issue"]!.GetValue<int>();

    private static string What(JsonObject e) => Detectors.OneLine(Stages.SecretMasker.Mask(e["reason"]?.ToString() ?? e["outcome"]?.ToString() ?? ""), 160);

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}
