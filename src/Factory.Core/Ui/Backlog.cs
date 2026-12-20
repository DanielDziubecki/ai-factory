using System.Globalization;
using System.Text.Json;
using Factory.Core.Plans;

namespace Factory.Core.Ui;

/// <summary>One issue as the backlog counts it (ADR-111): open or closed, its labels, its milestone's title if any.</summary>
public sealed record BacklogIssue(int Number, string Title, bool Closed, IReadOnlyList<string> Labels, string? Milestone = null);

/// <summary>How much of a backlog is done and how much still waits (ADR-111), as counts and whole percents that add up to 100.</summary>
public sealed record BacklogPart(string Name, int Done, int Waiting)
{
    public int Total => Done + Waiting;

    /// <summary>The done share in whole percent, rounded half away from zero; 0 for an empty backlog.</summary>
    public int DonePercent => Backlog.Percent(Done, Total);

    /// <summary>100 minus <see cref="DonePercent"/>, so the two always add up; 0 for an empty backlog.</summary>
    public int WaitingPercent => Total == 0 ? 0 : 100 - DonePercent;
}

/// <summary>A scope's backlog: all of it, and each GitHub milestone's part, by milestone title.</summary>
public sealed record BacklogProgress(BacklogPart All, IReadOnlyList<BacklogPart> Milestones);

/// <summary>
/// How far the backlog is (ADR-111). The backlog is the tickets: issues with a status label, open or
/// closed, but not ideas or their plans (status idea or plan-review, titles "Plan M…") and not
/// rejected ones. Done is merged, deployed, or closed; waiting is the rest. Deterministic.
/// </summary>
public static class Backlog
{
    private const string Status = "status:";

    private static readonly HashSet<string> Left = new(StringComparer.Ordinal) { "idea", "plan-review", "rejected" };

    private static readonly HashSet<string> Finished = new(StringComparer.Ordinal) { "merged", "deployed" };

    /// <summary>The issue's status, without the prefix; null when it has none.</summary>
    public static string? StatusOf(BacklogIssue issue)
    {
        ArgumentNullException.ThrowIfNull(issue);
        return issue.Labels.FirstOrDefault(l => l.StartsWith(Status, StringComparison.Ordinal))?[Status.Length..];
    }

    /// <summary>Whether the issue is a ticket of the backlog.</summary>
    public static bool Counts(BacklogIssue issue)
    {
        ArgumentNullException.ThrowIfNull(issue);
        return StatusOf(issue) is { } s && !Left.Contains(s) && !issue.Title.StartsWith(MilestoneAhead.TitlePrefix, StringComparison.Ordinal);
    }

    /// <summary>Whether a ticket is done: merged, deployed, or closed.</summary>
    public static bool IsDone(BacklogIssue issue)
    {
        ArgumentNullException.ThrowIfNull(issue);
        return issue.Closed || (StatusOf(issue) is { } s && Finished.Contains(s));
    }

    /// <summary>The backlog's progress over these issues, and each milestone's, milestones in title order.</summary>
    public static BacklogProgress Progress(IEnumerable<BacklogIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(issues);
        var tickets = issues.Where(Counts).ToList();
        return new BacklogProgress(Part("", tickets),
            [.. tickets.Where(t => !string.IsNullOrEmpty(t.Milestone))
                .GroupBy(t => t.Milestone!, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => Part(g.Key, g))]);
    }

    private static BacklogPart Part(string name, IEnumerable<BacklogIssue> tickets)
    {
        var list = tickets.ToList();
        var done = list.Count(IsDone);
        return new BacklogPart(name, done, list.Count - done);
    }

    /// <summary>part of whole in whole percent, rounded half away from zero; 0 when the whole is 0.</summary>
    public static int Percent(int part, int whole) =>
        whole <= 0 ? 0 : (int)Math.Round(part * 100d / whole, MidpointRounding.AwayFromZero);

    /// <summary>
    /// The issues of `gh issue list --json number,title,state,labels,milestone`. Fields left out of
    /// the list read as: open, no labels, no milestone.
    /// </summary>
    public static IReadOnlyList<BacklogIssue> Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return [.. doc.RootElement.EnumerateArray().Select(i => new BacklogIssue(
                i.GetProperty("number").GetInt32(),
                i.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                i.TryGetProperty("state", out var s) && string.Equals(s.GetString(), "closed", StringComparison.OrdinalIgnoreCase),
                i.TryGetProperty("labels", out var l) && l.ValueKind == JsonValueKind.Array
                    ? [.. l.EnumerateArray().Select(x => x.GetProperty("name").GetString() ?? "")]
                    : [],
                i.TryGetProperty("milestone", out var m) && m.ValueKind == JsonValueKind.Object && m.TryGetProperty("title", out var mt)
                    ? mt.GetString()
                    : null))];
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException("gh issue list returned no issue list", ex);
        }
    }

    /// <summary>One line: "12 of 40 done (30%), 28 waiting (70%)".</summary>
    public static string Line(BacklogPart part)
    {
        ArgumentNullException.ThrowIfNull(part);
        return string.Create(CultureInfo.InvariantCulture,
            $"{part.Done} of {part.Total} done ({part.DonePercent}%), {part.Waiting} waiting ({part.WaitingPercent}%)");
    }
}
