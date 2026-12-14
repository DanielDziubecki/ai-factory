using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Transitions;

namespace Factory.Core.Stages;

/// <summary>A comment on an issue or PR; its URL (with <c>#issuecomment-ID</c>) when gh gave one.</summary>
public sealed record IssueComment(string Author, string Body, string? Url = null);

/// <summary>
/// Where a stage result moves an issue: the outcome it moves on, the status (null when there is
/// no move, with the reason), the flags to add, and a note for the comment when the factory itself
/// changed the move.
/// </summary>
public sealed record IssueDecision(string? On, string? To, string Reason, IReadOnlyList<string> Flags, string? Note);

/// <summary>An issue as GitHub showed it when the stage started: all of it untrusted.</summary>
public sealed record IssueSnapshot(string Title, string Body, bool Open, IReadOnlyList<string> Labels, IReadOnlyList<IssueComment> Comments, string Author = "ghost")
{
    private const string StatusPrefix = "status:";

    public IReadOnlyList<string> Statuses =>
        Labels.Where(l => l.StartsWith(StatusPrefix, StringComparison.Ordinal)).Select(l => l[StatusPrefix.Length..]).ToList();

    /// <summary>Parses `gh issue view --json title,body,state,labels,comments,author`.</summary>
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
                        Login(c),
                        c.GetProperty("body").GetString() ?? "",
                        c.TryGetProperty("url", out var url) ? url.GetString() : null)).ToList()
                    : [],
                Login(root));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException("gh issue view returned no issue", ex);
        }
    }

    /// <summary>An item's author login as GitHub gives it; "ghost" when the account is gone or missing.</summary>
    private static string Login(JsonElement item) =>
        item.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("login", out var login)
            ? login.GetString() is { Length: > 0 } l ? l : "ghost"
            : "ghost";
}

/// <summary>
/// A stage that works on one issue (models.yml `input: issue`), as the factory (ADR-022): it reads
/// the issue from GitHub, refuses unless the issue's one status is one the role moves from in
/// transitions.yml, and afterwards posts the result as a comment, moves the label the way
/// transitions.yml says and records that move. The move is recorded only once GitHub made it.
/// With the factory's login, a retried stage edits the comment it already posted in this turn
/// instead of posting a second one (<see cref="PostedComment"/>, ADR-040).
/// </summary>
public sealed class IssueStage(TransitionRules rules, LoopsConfig loops, IGh gh, EventLog events, TimeProvider? clock = null, string? factoryLogin = null)
{
    public const string InjectionLabel = "flag:injection-suspected";
    public const string BudgetLabel = "flag:budget-exceeded";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<IssueSnapshot> ReadAsync(string repo, int issue, CancellationToken cancellationToken)
    {
        var view = await gh.RunAsync(repo, ["issue", "view", Number(issue), "--repo", repo, "--json", "title,body,state,labels,comments,author"], null, cancellationToken);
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

    /// <summary>
    /// The issue and each comment as its own untrusted block, each naming where it came from and
    /// who wrote it. A block whose author is in <paramref name="trusted"/> (write access to the
    /// repo, <see cref="RepoWriters"/>) is marked trusted: the injection gate skips it (ADR-027).
    /// With <paramref name="only"/>, just those comments (1-based, as <see cref="DeveloperThread"/>
    /// picks them), each keeping its number in the thread.
    /// </summary>
    public static IReadOnlyList<StageInput> Inputs(string repo, int issue, IssueSnapshot snapshot, IReadOnlySet<string>? trusted = null, IReadOnlyCollection<int>? only = null)
    {
        bool Trusted(string login) => trusted?.Contains(login) == true;
        var inputs = new List<StageInput> { new($"{repo}#{Number(issue)} (title and body) by {snapshot.Author}", $"# {snapshot.Title}\n\n{snapshot.Body}", Trusted(snapshot.Author)) };
        var i = 1;
        foreach (var c in snapshot.Comments)
        {
            if (only?.Contains(i) != false)
            {
                inputs.Add(new($"{repo}#{Number(issue)} comment {i.ToString(CultureInfo.InvariantCulture)} by {c.Author}", c.Body, Trusted(c.Author)));
            }

            i++;
        }

        return inputs;
    }

    /// <summary>
    /// The outcome a stage result moves on: a question for a human escalates; an output with a
    /// <c>verdict</c> (a critic's) moves on that verdict; any other valid output is done. Null when
    /// there's no valid output. The model's own <c>injection_suspected</c> moves nothing (ADR-024):
    /// the injection gate judged the input before the model ran, and the flag is shown as a warning.
    /// </summary>
    public static string? On(StageResult result) => result.Outcome switch
    {
        StageOutcome.Escalate => "escalate",
        StageOutcome.Done => result.Output?["verdict"] is JsonValue v && v.TryGetValue<string>(out var verdict) && verdict.Length > 0 ? verdict : "done",
        _ => null,
    };

    /// <summary>
    /// Where the result moves the issue, the way transitions.yml says. A move with a <c>bound</c>
    /// counts its earlier rounds in the factory's own event log (never in issue text): the round
    /// that would go past budgets.yml's limit escalates instead, flagged
    /// <c>flag:budget-exceeded</c>, so a loop that doesn't converge stops at a human.
    /// </summary>
    public IssueDecision Decide(string repo, int issue, string from, string role, StageResult result)
    {
        if (On(result) is not { } on)
        {
            return new(null, null, "the stage has no valid output", [], null);
        }

        List<string> flags = [];
        var move = rules.Resolve(from, role, on);
        if (move.To is not { } to || rules.BoundOf(new Transition(from, to, role, on)) is not { } bound)
        {
            return new(on, move.To, move.Reason, flags, null);
        }

        var limit = loops.Rounds(bound);
        var round = new EventReader(events.Path).MovesSinceHuman(repo, issue, from, to) + 1;
        if (round < limit)
        {
            return new(on, to, $"{move.Reason} (round {Number(round)} of {Number(limit)}, budgets.yml loops.{bound})", flags, null);
        }

        var stop = rules.Resolve(from, role, "escalate");
        var why = $"round {Number(round)} of {Number(limit)} (budgets.yml loops.{bound}) still asks for {on}, so a human decides";
        return stop.To is { } human
            ? new("escalate", human, why, [.. flags, BudgetLabel],
                $"The factory stopped this loop: {why}. Answer with `/answer <text>` to start another {Number(limit)} rounds, or `/reject`.")
            : new(null, null, $"{why}, but transitions.yml has no escalation from {from} by {role}", [], null);
    }

    /// <summary>The outcome the injection gate moves an issue on (transitions.yml, by system).</summary>
    public const string InjectionOutcome = "injection_suspected";

    /// <summary>
    /// The move when the injection gate stops a stage before its model runs (ADR-024): to
    /// needs-human, flagged, by <c>system</c>, as transitions.yml lists it for this status.
    /// </summary>
    public IssueDecision Stopped(string from, string reason)
    {
        var move = rules.Resolve(from, TransitionRules.SystemActor, InjectionOutcome);
        return move.To is { } to
            ? new(InjectionOutcome, to, reason, [InjectionLabel], null)
            : new(null, null, move.Reason, [], null);
    }

    /// <summary>
    /// The move when the ticket reached budgets.yml per_ticket_usd (ADR-040), before the stage's
    /// model runs: to needs-human, flagged <c>flag:budget-exceeded</c>, by <c>system</c>.
    /// </summary>
    public IssueDecision OverBudget(string from, double spent, double limit)
    {
        var move = rules.Resolve(from, TransitionRules.SystemActor, Spend.TicketOutcome);
        return move.To is { } to
            ? new(Spend.TicketOutcome, to, $"the ticket's estimated spend {Usd(spent)} reached budgets.yml per_ticket_usd {Usd(limit)}", [BudgetLabel], null)
            : new(null, null, move.Reason, [], null);
    }

    /// <summary>The comment when the per-ticket budget stopped a stage, and what Daniel can do.</summary>
    public static string OverBudgetComment(string role, double spent, double limit) =>
        $"""
        ### ⏹️ The factory stopped before the {role}: this ticket's budget is used up

        The stages on this ticket cost an estimated {Usd(spent)} so far (the events' `cost_usd`, ADR-010), and budgets.yml `per_ticket_usd` is {Usd(limit)}. No model ran for this step.

        `/answer <what to do>` sends the issue back and gives it another {Usd(limit)}; `/reject <reason>` ends it. Remove `{BudgetLabel}` once you've looked.

        <sub>Written by the factory's budget brake (ADR-040).</sub>
        """;

    private static string Usd(double usd) => "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>The comment when the gate stopped a stage: why, without quoting the input, and what Daniel can do.</summary>
    public static string StoppedComment(string role, string reason) =>
        $"""
        ## Stopped before the {role} ran

        The factory's injection gate (Jev, ADR-024) read what the {role} would read, except text by accounts with write access to the repository (ADR-027): the issue and comments by anyone else, the product plan, `AGENTS.md` and the milestone. {reason}. No model saw it.

        Look for text aimed at the factory's agents rather than at the people building the product, and edit or delete it. Then `/answer <what you changed>` sends the issue back; `/reject <reason>` ends it. Remove `flag:injection-suspected` once you've looked. The gate reads the issue again on the next run.

        <sub>Written by the factory's injection gate.</sub>
        """;

    /// <summary>

    /// Checks the issue is still where the run found it, then posts the result, then moves the
    /// label, then records the move: a failed step leaves the earlier ones, and nothing claims a
    /// move that didn't happen.
    /// </summary>
    public async Task ApplyAsync(string repo, int issue, string role, string from, IssueDecision decision, string comment, CancellationToken cancellationToken, string? actor = null)
    {
        if (decision is not { On: { } on, To: { } to })
        {
            throw new InvalidOperationException($"transitions.yml has no move for this result: {decision.Reason}");
        }

        // the run took minutes: a human command or another run may have moved the issue since it
        // was read, and a stale move would leave two statuses or undo theirs
        var now = await ReadAsync(repo, issue, cancellationToken);
        if (!now.Open || now.Statuses is not [var current] || current != from)
        {
            throw new InvalidOperationException($"the issue changed while the {role} ran (it is no longer open with only status:{from}), so nothing was posted");
        }

        var body = decision.Note is null ? comment : $"{comment.TrimEnd()}\n\n> ⏹️ {decision.Note}\n";
        var marker = PostedComment.Marker(role, issue, PostedComment.Turn(new EventReader(events.Path).All(), repo, issue));
        await PostedComment.PostAsync(gh, repo, "issue", issue, body, marker, now.Comments, factoryLogin, cancellationToken);
        var edit = new List<string> { "issue", "edit", Number(issue), "--repo", repo, "--remove-label", "status:" + from, "--add-label", "status:" + to };
        foreach (var flag in decision.Flags)
        {
            edit.AddRange(["--add-label", flag]);
        }

        await RequireAsync(repo, edit, null, "gh issue edit", cancellationToken);
        events.Append(new StageEvent
        {
            Ts = _clock.GetUtcNow(),
            Repo = repo,
            Issue = issue,
            Stage = role,
            Actor = actor ?? role,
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
