using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Core.Stages;

namespace Factory.Core.GitHub;

/// <summary>
/// A stage's comment posted at most once per turn (ADR-040). A retried stage (ADR-038: after a 429
/// or a crash between the comment and the label move) carries the same hidden marker: what it
/// posts, the issue, and the turn, which is how many status moves the factory recorded for the
/// issue. If the factory's own account already left a comment with that marker, the retry edits
/// it to the newest text, so the comment matches the move that follows, instead of posting a
/// second one. A marker in anyone else's comment counts for nothing: only the factory's login.
/// </summary>
public static partial class PostedComment
{
    /// <summary>The turn: status moves recorded for the issue (status repairs only put a label back and don't count).</summary>
    public static int Turn(IEnumerable<JsonObject> events, string repo, int issue)
    {
        ArgumentNullException.ThrowIfNull(events);
        return events.Count(e => e["repo"]?.ToString() == repo
            && e["issue"] is JsonValue n && n.TryGetValue<int>(out var number) && number == issue
            && e["to_status"] is JsonValue
            && e["stage"]?.ToString() != StatusRepair.Stage);
    }

    /// <summary>The marker: an HTML comment GitHub doesn't show. <paramref name="what"/> is the factory's own word, never input.</summary>
    public static string Marker(string what, int issue, int turn) =>
        $"<!-- factory:post {what} issue={Num(issue)} turn={Num(turn)} -->";

    /// <summary>The body with the marker as its last line.</summary>
    public static string With(string body, string marker)
    {
        ArgumentNullException.ThrowIfNull(body);
        return $"{body.TrimEnd()}\n\n{marker}\n";
    }

    /// <summary>The REST id of the factory's last comment with the marker, or null.</summary>
    public static long? Find(IEnumerable<IssueComment> comments, string marker, string? factoryLogin)
    {
        ArgumentNullException.ThrowIfNull(comments);
        if (string.IsNullOrEmpty(factoryLogin))
        {
            return null;
        }

        var found = comments.LastOrDefault(c => string.Equals(c.Author, factoryLogin, StringComparison.OrdinalIgnoreCase)
            && c.Body.Contains(marker, StringComparison.Ordinal)
            && Id(c.Url) is not null);
        return found is null ? null : Id(found.Url);
    }

    /// <summary>The REST id in a comment URL (<c>…#issuecomment-123</c>), or null.</summary>
    public static long? Id(string? url) =>
        url is not null && CommentUrl().Match(url) is { Success: true } m
            && long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    /// <summary>
    /// Posts <paramref name="body"/> (marked) on the issue or PR (<paramref name="kind"/>: issue or pr),
    /// or edits the factory's comment that already carries the marker. True when it edited.
    /// </summary>
    public static async Task<bool> PostAsync(IGh gh, string repo, string kind, int number, string body, string marker,
        IEnumerable<IssueComment> existing, string? factoryLogin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gh);
        var marked = With(body, marker);
        if (Find(existing, marker, factoryLogin) is { } id)
        {
            var json = new JsonObject { ["body"] = marked }.ToJsonString();
            var edited = await gh.RunAsync(repo, ["api", "--method", "PATCH", $"repos/{repo}/issues/comments/{id.ToString(CultureInfo.InvariantCulture)}", "--input", "-"], json, cancellationToken);
            return edited.ExitCode == 0
                ? true
                : throw new InvalidOperationException($"gh api (edit comment) failed: {SecretMasker.Mask(edited.Stderr.Trim())}");
        }

        var posted = await gh.RunAsync(repo, [kind, "comment", Num(number), "--repo", repo, "--body-file", "-"], marked, cancellationToken);
        return posted.ExitCode == 0
            ? false
            : throw new InvalidOperationException($"gh {kind} comment failed: {SecretMasker.Mask(posted.Stderr.Trim())}");
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex(@"#issuecomment-([0-9]{1,19})$")]
    private static partial Regex CommentUrl();
}
