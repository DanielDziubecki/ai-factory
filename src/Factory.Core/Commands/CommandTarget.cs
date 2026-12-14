using System.Globalization;
using System.Text.Json;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Stages;

namespace Factory.Core.Commands;

/// <summary>Where a comment's command applies: the issue, and the factory PR it was written on, if any.</summary>
public sealed record CommandTarget(int Issue, int? FromPr, string? Refused)
{
    /// <summary>
    /// A comment on an issue applies to that issue. A comment on a PR applies to the issue its
    /// branch is for (ADR-039), but only for a factory branch (`factory/N-…`) in the repo itself,
    /// never a fork's: anyone can open a PR whose branch is named like the factory's.
    /// </summary>
    public static async Task<CommandTarget> ResolveAsync(IGh gh, string repo, int number, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gh);
        var n = number.ToString(CultureInfo.InvariantCulture);
        var item = await gh.RunAsync(repo, ["api", $"repos/{repo}/issues/{n}"], null, cancellationToken);
        if (item.ExitCode != 0)
        {
            throw new InvalidOperationException($"reading #{n} failed: {SecretMasker.Mask(item.Stderr.Trim())}");
        }

        if (!IsPullRequest(item.Stdout))
        {
            return new(number, null, null);
        }

        var pr = await gh.RunAsync(repo, ["api", $"repos/{repo}/pulls/{n}"], null, cancellationToken);
        if (pr.ExitCode != 0)
        {
            throw new InvalidOperationException($"reading PR #{n} failed: {SecretMasker.Mask(pr.Stderr.Trim())}");
        }

        return FromPull(repo, number, pr.Stdout);
    }

    public static bool IsPullRequest(string issueJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(issueJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("pull_request", out var p) && p.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("the issue answer isn't JSON", ex);
        }
    }

    /// <summary>The target for a command on PR <paramref name="number"/>, from `repos/R/pulls/N`.</summary>
    public static CommandTarget FromPull(string repo, int number, string pullJson)
    {
        const string NotOurs = "commands go on the issue, or on a PR the factory opened from a factory/ branch of this repo";
        try
        {
            using var doc = JsonDocument.Parse(pullJson);
            var head = doc.RootElement.GetProperty("head");
            var branch = head.GetProperty("ref").GetString() ?? "";
            var from = head.TryGetProperty("repo", out var r) && r.ValueKind == JsonValueKind.Object && r.TryGetProperty("full_name", out var f)
                ? f.GetString()
                : null;
            if (!string.Equals(from, repo, StringComparison.OrdinalIgnoreCase) || MergeWatch.IssueOf(branch) is not { } issue)
            {
                return new(number, number, NotOurs);
            }

            return new(issue, number, null);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException("the pull request answer has no head branch", ex);
        }
    }
}
