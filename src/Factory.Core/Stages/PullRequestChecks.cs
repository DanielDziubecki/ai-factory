using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Core.GitHub;
using Factory.Core.Notify;

namespace Factory.Core.Stages;

/// <summary>Where the checks on a PR's head stand, as the reviewer's gate reads them (ADR-036).</summary>
public enum CiState
{
    /// <summary>No check reported: the repo runs none, so there is nothing to wait for.</summary>
    None,
    Pending,
    Passed,
    Failed,
}

/// <summary>One check on a PR's head: its name, where it stands (pass, fail, cancel or pending) and its page.</summary>
public sealed record CiCheck(string Name, string Bucket, string Link);

/// <summary>
/// The CI gate before a review (ADR-036): when a check failed, the issue goes back to the developer with
/// the failed jobs' log tails as a review, without a model run. While the checks run, the review waits,
/// unless the merge gate waits for them anyway (<see cref="ReviewsBeside"/>, ADR-151).
/// </summary>
public static partial class PullRequestChecks
{
    /// <summary>The most of one failed job's log a send-back carries.</summary>
    public const int LogTailLines = 60;

    public const int LogTailChars = 3000;

    /// <summary>The most failed jobs whose logs a send-back carries; the rest are named.</summary>
    public const int LoggedJobs = 3;

    /// <summary>
    /// The check runs on the PR's head commit, the latest of each, from the REST API: `gh pr checks
    /// --json` needs a newer gh than Ubuntu's, and the API answers the same with any.
    /// </summary>
    public static async Task<IReadOnlyList<CiCheck>> ReadAsync(IGh gh, string repo, string headSha, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gh);
        if (!PullRequests.IsSha(headSha))
        {
            throw new ArgumentException("the checks are read for a full commit");
        }

        var result = await gh.RunAsync(repo, ["api", $"repos/{repo}/commits/{headSha}/check-runs?per_page=100"], null, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"reading the PR's checks failed: {SecretMasker.Mask(result.Stderr.Trim())}");
        }

        return Parse(result.Stdout);
    }

    /// <summary>Parses the check-runs response (`check_runs[]` with name, status, conclusion, html_url).</summary>
    public static IReadOnlyList<CiCheck> Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json)?["check_runs"] is JsonArray runs
                ? runs.OfType<JsonObject>()
                    .Select(r => new CiCheck(S(r, "name"), Bucket(S(r, "status"), S(r, "conclusion")), S(r, "html_url")))
                    .ToList()
                : throw new InvalidOperationException("the check-runs answer has no check_runs list");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("the check-runs answer isn't JSON", ex);
        }
    }

    /// <summary>A run not completed (or stale) is pending; success, neutral and skipped pass; cancelled is cancel; anything else fails.</summary>
    public static string Bucket(string status, string conclusion) =>
        status != "completed" ? "pending"
        : conclusion switch
        {
            "success" or "neutral" or "skipped" => "pass",
            "cancelled" => "cancel",
            "stale" => "pending",
            _ => "fail",
        };

    /// <summary>A failed or cancelled check fails the PR; else any running check makes it wait.</summary>
    public static CiState State(IReadOnlyList<CiCheck> checks)
    {
        ArgumentNullException.ThrowIfNull(checks);
        if (checks.Count == 0)
        {
            return CiState.None;
        }

        if (checks.Any(c => c.Bucket is "fail" or "cancel"))
        {
            return CiState.Failed;
        }

        return checks.Any(c => c.Bucket == "pending") ? CiState.Pending : CiState.Passed;
    }

    /// <summary>
    /// ADR-151: whether a review may start while the checks still run. Only when the merge gate covers the product,
    /// since it alone holds the merge until every check passed and sends a late failure back; when a review's
    /// <c>changes</c> would still go to the developer (<paramref name="changesTo"/>), so the loop's last round reads a
    /// PR with green CI; and once every check in <paramref name="first"/> (the secret scan) passed.
    /// </summary>
    public static bool ReviewsBeside(IReadOnlyList<CiCheck> checks, bool mergeGate, string? changesTo, IReadOnlyList<string> first)
    {
        ArgumentNullException.ThrowIfNull(checks);
        ArgumentNullException.ThrowIfNull(first);
        return mergeGate && changesTo == Attention.MergeGate.InDev && State(checks) == CiState.Pending
            && first.Count > 0 && first.All(name => checks.Any(c => c.Name == name) && checks.Where(c => c.Name == name).All(c => c.Bucket == "pass"));
    }

    /// <summary>The end of each failed job's log, by the check's link; a log GitHub doesn't give is left out.</summary>
    public static async Task<IReadOnlyDictionary<string, string>> TailsAsync(IGh gh, string repo, IReadOnlyList<CiCheck> failed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gh);
        ArgumentNullException.ThrowIfNull(failed);
        var tails = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var check in failed.Take(LoggedJobs))
        {
            if (JobId(check.Link) is not { } job)
            {
                continue;
            }

            var log = await gh.RunAsync(repo, ["run", "view", "--job", job, "--log-failed", "--repo", repo], null, cancellationToken);
            if (log.ExitCode == 0)
            {
                tails[check.Link] = Tail(log.Stdout);
            }
        }

        return tails;
    }

    public static IReadOnlyList<CiCheck> Failed(IReadOnlyList<CiCheck> checks) =>
        [.. checks.Where(c => c.Bucket is "fail" or "cancel")];

    /// <summary>The job id in an Actions check's link (…/actions/runs/R/job/J), or null for any other check.</summary>
    public static string? JobId(string link)
    {
        var m = JobLink().Match(link);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>The end of a job's log: GitHub's timestamps and control characters gone, secrets masked, capped.</summary>
    public static string Tail(string log)
    {
        ArgumentNullException.ThrowIfNull(log);
        var lines = log.Replace("\r", "", StringComparison.Ordinal).Split('\n')
            .Select(l => Timestamp().Replace(JobAndStep().Replace(Ansi().Replace(l, ""), ""), ""))
            .Select(l => new string([.. l.Select(c => char.IsControl(c) && c != '\t' ? ' ' : c)]).TrimEnd())
            .Where(l => l.Length > 0)
            .TakeLast(LogTailLines);
        var text = SecretMasker.Mask(string.Join('\n', lines));
        return text.Length <= LogTailChars ? text : "…" + text[^LogTailChars..];
    }

    /// <summary>
    /// The send-back the developer reads as the latest review (<see cref="DeveloperThread.IsReview"/>):
    /// which checks failed on which commit, and the end of each failed job's log, fenced.
    /// </summary>
    public static string SendBack(PullRequestSnapshot pr, IReadOnlyList<CiCheck> failed, IReadOnlyDictionary<string, string> tails, string role, bool approved = false)
    {
        ArgumentNullException.ThrowIfNull(pr);
        ArgumentNullException.ThrowIfNull(failed);
        ArgumentNullException.ThrowIfNull(tails);
        var sb = new StringBuilder();
        sb.AppendLine("## Review: changes requested").AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"CI failed on {pr.Url} at `{pr.HeadSha}`, {(approved ? $"after the {role} approved it: the code is fine to the {role}, so change only what the checks need" : $"so the {role} didn't review it")}. Make every failed check pass; the end of each failed job's log is below.").AppendLine();
        foreach (var check in failed)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"### `{OneLine(check.Name)}` failed").AppendLine();
            if (check.Link.Length > 0)
            {
                sb.AppendLine(OneLine(check.Link)).AppendLine();
            }

            if (tails.TryGetValue(check.Link, out var tail) && tail.Length > 0)
            {
                var fence = Diagnosis.Fence(tail);
                sb.AppendLine(fence + "text").AppendLine(tail).AppendLine(fence).AppendLine();
            }
        }

        sb.Append(OutputMarkdown.FooterStart(role)).AppendLine(", from CI; no model ran.</sub>");
        return SecretMasker.Mask(sb.ToString());
    }

    /// <summary>The result a send-back moves the issue on: the review's <c>changes</c>, bounded by review_rounds like any review.</summary>
    public static StageResult ChangesResult() =>
        new(StageOutcome.Done, new JsonObject { ["verdict"] = "changes" }, 0, null, null, null);

    private static string OneLine(string text) =>
        new([.. text.Take(200).Select(c => char.IsControl(c) || c == '`' ? ' ' : c)]);

    private static string S(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    [GeneratedRegex(@"/actions/runs/\d+/job/(\d+)(?:$|[/?#])")]
    private static partial Regex JobLink();

    // `gh run view --log-failed` starts each line with the job and the step, tab-separated
    [GeneratedRegex(@"^[^\t]*\t[^\t]*\t")]
    private static partial Regex JobAndStep();

    [GeneratedRegex(@"^\uFEFF?\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?Z ?")]
    private static partial Regex Timestamp();

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]|\^\[\[[0-9;]*m")]
    private static partial Regex Ansi();
}
