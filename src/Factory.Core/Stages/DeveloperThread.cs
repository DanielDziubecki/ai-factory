using Factory.Core.Commands;

namespace Factory.Core.Stages;

/// <summary>
/// The comments of an issue the developer reads (ADR-031): the refiner's latest spec and, after it,
/// the spec critic's and the developer's own comments, the reviewer's latest review, and the human
/// commands that answer them (<c>/answer</c>, <c>/pick</c>, <c>/approve</c>). Earlier spec rounds,
/// critiques of them, older reviews, the gate's notes, remarks and anything by an account without
/// write access are left out.
/// A factory comment counts only from an account <see cref="GitHub.RepoWriters"/> trusts, so a
/// stranger who copies the refiner's footer writes no spec.
/// </summary>
public static class DeveloperThread
{
    public const string Refiner = "refiner";
    public const string SpecCritic = "spec_critic";
    public const string Developer = "developer";
    public const string Reviewer = "reviewer";

    /// <summary>The 1-based numbers of the comments the developer reads, in thread order.</summary>
    /// <exception cref="InvalidOperationException">No comment by a trusted account is the refiner's spec.</exception>
    public static IReadOnlyList<int> Comments(IssueSnapshot snapshot, IReadOnlySet<string> trusted)
    {
        var comments = snapshot.Comments;
        var spec = -1;
        for (var i = comments.Count - 1; i >= 0; i--)
        {
            if (trusted.Contains(comments[i].Author) && IsSpec(comments[i].Body))
            {
                spec = i;
                break;
            }
        }

        if (spec < 0)
        {
            throw new InvalidOperationException(
                "the issue has no spec for the developer to build: no comment by an account with write access "
                + "starts with `## Spec` and carries the refiner's footer, so the developer didn't run");
        }

        // a review's findings are fixed in the next round, so only the latest review still asks for work
        var review = -1;
        for (var i = comments.Count - 1; i > spec; i--)
        {
            if (trusted.Contains(comments[i].Author) && IsReview(comments[i].Body))
            {
                review = i;
                break;
            }
        }

        var keep = new List<int> { spec + 1 };
        for (var i = spec + 1; i < comments.Count; i++)
        {
            var c = comments[i];
            if (trusted.Contains(c.Author) && (By(c.Body, SpecCritic) || By(c.Body, Developer) || IsAnswer(c.Body) || i == review))
            {
                keep.Add(i + 1);
            }
        }

        return keep;
    }

    /// <summary>A refined spec as <see cref="OutputMarkdown"/> writes it: its first line `## Spec`, and the refiner's footer.</summary>
    public static bool IsSpec(string body) =>
        Lines(body).FirstOrDefault(l => l.Trim().Length > 0) == "## Spec" && By(body, Refiner);

    /// <summary>A reviewer's issue comment: its first line `## Review: …` (the reviewer's contract), or the reviewer's footer.</summary>
    public static bool IsReview(string body) =>
        Lines(body).FirstOrDefault(l => l.Trim().Length > 0)?.StartsWith("## Review:", StringComparison.Ordinal) == true || By(body, Reviewer);

    /// <summary>Whether a line of the comment, from its first column, is the footer of the factory's <paramref name="role"/> stage.</summary>
    public static bool By(string body, string role)
    {
        var footer = OutputMarkdown.FooterStart(role);
        return Lines(body).Any(l => l.StartsWith(footer, StringComparison.Ordinal) && l.Length > footer.Length && l[footer.Length] is '.' or ',');
    }

    // a decision made in `factory ui` is the same answer, posted by the factory's account (ADR-054)
    private static bool IsAnswer(string body) =>
        (CommandParser.Parse(body).Command?.Kind ?? PanelDecision.KindOf(body)) is CommandKind.Answer or CommandKind.Pick or CommandKind.Approve or CommandKind.Rebuild;

    private static string[] Lines(string body) => body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
}
