using System.Globalization;
using System.Text;
using System.Text.Json;
using Factory.Core.GitHub;
using Factory.Core.Transitions;

namespace Factory.Core.Stages;

public sealed record IssueComment(string Author, string Body);

/// <summary>An issue as GitHub showed it when the stage started: all of it untrusted.</summary>
public sealed record IssueSnapshot(string Title, string Body, bool Open, IReadOnlyList<string> Labels, IReadOnlyList<IssueComment> Comments)
{
    private const string StatusPrefix = "status:";

    public IReadOnlyList<string> Statuses =>
        Labels.Where(l => l.StartsWith(StatusPrefix, StringComparison.Ordinal)).Select(l => l[StatusPrefix.Length..]).ToList();

    /// <summary>Parses `gh issue view --json title,body,state,labels,comments`.</summary>
    public static IssueSnapshot Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new IssueSnapshot(
                root.GetProperty("title").GetString() ?? "",
                root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
                root.GetProperty("state").GetString() == "OPEN",
                root.GetProperty("labels").EnumerateArray().Select(l => l.GetProperty("name").GetString() ?? "").ToList(),
                root.TryGetProperty("comments", out var comments)
                    ? comments.EnumerateArray().Select(c => new IssueComment(
                        c.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("login", out var login) ? login.GetString() ?? "ghost" : "ghost",
                        c.GetProperty("body").GetString() ?? "")).ToList()
                    : []);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException("gh issue view returned no issue", ex);
        }
    }
}

/// <summary>
/// A stage that works on one issue (models.yml `input: issue`), as the factory (ADR-022): it reads
/// the issue from GitHub, refuses unless the issue's one status is one the role moves from in
/// transitions.yml, and afterwards posts the result as a comment, moves the label the way
/// transitions.yml says and records that move. The move is recorded only once GitHub made it.
/// </summary>
public sealed class IssueStage(TransitionRules rules, IGh gh, EventLog events, TimeProvider? clock = null)
{
    public const string InjectionLabel = "flag:injection-suspected";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<IssueSnapshot> ReadAsync(string repo, int issue, CancellationToken cancellationToken)
    {
        var view = await gh.RunAsync(repo, ["issue", "view", Number(issue), "--repo", repo, "--json", "title,body,state,labels,comments"], null, cancellationToken);
        return view.ExitCode == 0
            ? IssueSnapshot.Parse(view.Stdout)
            : throw new InvalidOperationException($"gh issue view failed: {SecretMasker.Mask(view.Stderr.Trim())}");
    }

    /// <summary>The issue's bare status, if the role may act on it now; otherwise why not, without quoting the issue.</summary>
    public string RequireStatus(IssueSnapshot snapshot, string role)
    {
        if (!snapshot.Open)
        {
            throw new InvalidOperationException("the issue is closed");
        }

        var statuses = snapshot.Statuses;
        if (statuses.Count != 1)
        {
            throw new InvalidOperationException($"the issue has {statuses.Count} status labels; a stage needs exactly one");
        }

        var from = rules.All.Where(t => t.By == role).Select(t => t.From).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return from.Contains(statuses[0], StringComparer.Ordinal)
            ? statuses[0]
            : throw new InvalidOperationException(
                $"the {role} acts only on issues in {string.Join(" or ", from.Select(s => "status:" + s))} (transitions.yml), and this one isn't");
    }

    /// <summary>The issue and each comment as its own untrusted block, each naming where it came from.</summary>
    public static IReadOnlyList<StageInput> Inputs(string repo, int issue, IssueSnapshot snapshot)
    {
        var inputs = new List<StageInput> { new($"{repo}#{Number(issue)} (title and body)", $"# {snapshot.Title}\n\n{snapshot.Body}") };
        var i = 1;
        foreach (var c in snapshot.Comments)
        {
            inputs.Add(new($"{repo}#{Number(issue)} comment {i.ToString(CultureInfo.InvariantCulture)} by {c.Author}", c.Body));
            i++;
        }

        return inputs;
    }

    /// <summary>
    /// The outcome a stage result moves on: a question for a human, or an output that reported an
    /// injection attempt, escalates; any other valid output is done. Null when there's no valid output.
    /// </summary>
    public static string? On(StageResult result) => result.Outcome switch
    {
        StageOutcome.Escalate => "escalate",
        StageOutcome.Done => result.InjectionSuspected ? "escalate" : "done",
        _ => null,
    };

    public TransitionResolution Decide(string from, string role, StageResult result) =>
        On(result) is { } on ? rules.Resolve(from, role, on) : new TransitionResolution(null, "the stage has no valid output");

    /// <summary>Posts the result, then moves the label, then records the move: a failed step leaves the earlier ones, and nothing claims a move that didn't happen.</summary>
    public async Task ApplyAsync(string repo, int issue, string role, string on, string from, string to, string comment, bool injection, CancellationToken cancellationToken)
    {
        await RequireAsync(repo, ["issue", "comment", Number(issue), "--repo", repo, "--body-file", "-"], comment, "gh issue comment", cancellationToken);
        var edit = new List<string> { "issue", "edit", Number(issue), "--repo", repo, "--remove-label", "status:" + from, "--add-label", "status:" + to };
        if (injection)
        {
            edit.AddRange(["--add-label", InjectionLabel]);
        }

        await RequireAsync(repo, edit, null, "gh issue edit", cancellationToken);
        events.Append(new StageEvent
        {
            Ts = _clock.GetUtcNow(),
            Repo = repo,
            Issue = issue,
            Stage = role,
            Actor = role,
            Outcome = on,
            FromStatus = from,
            ToStatus = to,
        });
    }

    private async Task RequireAsync(string repo, IReadOnlyList<string> args, string? stdin, string what, CancellationToken cancellationToken)
    {
        var result = await gh.RunAsync(repo, args, stdin, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"{what} failed: {SecretMasker.Mask(result.Stderr.Trim())}");
        }
    }

    private static string Number(int issue) => issue.ToString(CultureInfo.InvariantCulture);
}

/// <summary>The repository's file list, from the git tree GitHub returns for main.</summary>
public static class RepoTree
{
    public const int MaxFiles = 3000;

    public static string FileList(string treeJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(treeJson);
            var paths = doc.RootElement.GetProperty("tree").EnumerateArray()
                .Where(e => e.GetProperty("type").GetString() == "blob")
                .Select(e => e.GetProperty("path").GetString() ?? "")
                .Where(p => p.Length > 0)
                .ToList();
            var sb = new StringBuilder();
            foreach (var p in paths.Take(MaxFiles))
            {
                sb.AppendLine(p);
            }

            if (paths.Count > MaxFiles || (doc.RootElement.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True))
            {
                sb.AppendLine("(the list is cut here)");
            }

            return sb.Length == 0 ? "(no files)" : sb.ToString();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException("GitHub returned no file tree", ex);
        }
    }
}
