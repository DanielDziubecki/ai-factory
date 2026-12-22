using System.Text.RegularExpressions;
using Factory.Core.Plans;

namespace Factory.Core.Stages;

/// <summary>
/// The comments of an idea its planner and plan critic read (ADR-143): everything except the factory's own
/// superseded plans and critiques. The planner gets the latest plan, the critic the latest two, so it can tell
/// what the last round changed; both get the latest critique. Every decision, question, remark and comment by
/// anyone else stays, so nothing Daniel settled is lost.
/// A plan or a critique counts only from an account <see cref="GitHub.RepoWriters"/> trusts: a stranger's copy
/// pushes no real one out, and stays in the thread as the untrusted text it is.
/// </summary>
public static partial class PlanThread
{
    public const string Planner = "idea_planner";

    /// <summary>The 1-based numbers of the comments the role reads, in thread order; null for a role that isn't an idea's planner or critic.</summary>
    public static IReadOnlyList<int>? Comments(string role, IssueSnapshot snapshot, IReadOnlySet<string> trusted)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(trusted);
        if (role is not (Planner or IdeaPlan.CriticRole))
        {
            return null;
        }

        var plans = Numbers(snapshot, c => trusted.Contains(c.Author) && IsPlan(c.Body));
        var critiques = Numbers(snapshot, c => trusted.Contains(c.Author) && IsCritique(c.Body));
        var superseded = plans.SkipLast(role == Planner ? 1 : 2).Concat(critiques.SkipLast(1)).ToHashSet();
        return [.. Enumerable.Range(1, snapshot.Comments.Count).Where(n => !superseded.Contains(n))];
    }

    /// <summary>A plan as <see cref="OutputMarkdown"/> writes it: a milestone's heading first, and the idea planner's footer. Its question is none.</summary>
    public static bool IsPlan(string body) => MilestoneHeading().IsMatch(body) && DeveloperThread.By(body, Planner);

    /// <summary>The plan critic's verdict: `## Critique: …` first, and its footer.</summary>
    public static bool IsCritique(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return body.TrimStart().StartsWith("## Critique: ", StringComparison.Ordinal) && DeveloperThread.By(body, IdeaPlan.CriticRole);
    }

    private static List<int> Numbers(IssueSnapshot snapshot, Func<IssueComment, bool> matches) =>
        [.. snapshot.Comments.Select((c, i) => (Comment: c, Number: i + 1)).Where(x => matches(x.Comment)).Select(x => x.Number)];

    [GeneratedRegex(@"^\s*## M[0-9]+: ", RegexOptions.CultureInvariant)]
    private static partial Regex MilestoneHeading();
}
