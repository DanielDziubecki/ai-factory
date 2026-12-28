using System.Text.Json;
using System.Text.Json.Nodes;

namespace Factory.Core.Notify;

/// <summary>Reads the factory's events.jsonl: one JSON object per line, written by the executor.</summary>
public sealed class EventReader(string path)
{
    public IReadOnlyList<JsonObject> All()
    {
        if (!File.Exists(path))
        {
            return [];
        }

        var events = new List<JsonObject>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                if (JsonNode.Parse(line) is JsonObject e)
                {
                    events.Add(e);
                }
            }
            catch (JsonException)
            {
                // a broken line is skipped, not fatal: the log is append-only and must stay readable
            }
        }

        return events;
    }

    /// <summary>
    /// A wait the tick journaled (ADR-041): a record that nothing ran and why, never a run, a move or
    /// an outcome. Whatever asks "what happened last" or counts runs leaves these out.
    /// </summary>
    public static bool IsWait(JsonObject e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return e["stage"]?.ToString() == Stages.Tick.WaitStage && e["outcome"]?.ToString() == Stages.Tick.Waits;
    }

    /// <summary>Every event but the tick's journaled waits: what ran, moved or was decided.</summary>
    public IReadOnlyList<JsonObject> Done() => [.. All().Where(e => !IsWait(e))];

    public JsonObject? ByTrace(string traceId) => All().LastOrDefault(e => e["trace_id"]?.ToString() == traceId);

    public JsonObject? LastWithOutcome(params string[] outcomes) =>
        All().LastOrDefault(e => outcomes.Contains(e["outcome"]?.ToString(), StringComparer.Ordinal));

    /// <summary>
    /// The status an issue's open escalation came from: <c>from_status</c> of the issue's last
    /// recorded status move, if that move went into needs-human. Null if the last move left
    /// needs-human, or none was recorded: an unknown origin allows only <c>rejected</c>.
    /// </summary>
    public string? OriginOf(string repo, int issue) => OriginOf(All(), repo, issue);

    /// <summary>The same, in events already read (the panel reads the log once per view).</summary>
    public static string? OriginOf(IEnumerable<JsonObject> events, string repo, int issue)
    {
        ArgumentNullException.ThrowIfNull(events);
        var last = events.LastOrDefault(e =>
            e["repo"]?.ToString() == repo
            && e["issue"] is JsonValue n && n.TryGetValue<int>(out var number) && number == issue
            && e["to_status"] is JsonValue);
        return last?["to_status"]?.ToString() == "needs-human" ? last["from_status"]?.ToString() : null;
    }

    /// <summary>
    /// The design decision of an issue (ADR-063), from the factory's own moves: Daniel approved a design
    /// when the issue left needs-human for <c>ready</c> while the escalation had come from <c>design</c>,
    /// and the design he approved is the commit recorded with that move into needs-human (null when the
    /// designer had asked a question instead, and Daniel approved going on without one). A later move
    /// into <c>design</c> (changes asked, or the scheduler again) undoes the approval.
    /// </summary>
    public DesignDecision? DesignOf(string repo, int issue)
    {
        DesignDecision? approved = null;
        JsonObject? escalation = null;
        foreach (var e in All().Where(e =>
            e["repo"]?.ToString() == repo
            && e["issue"] is JsonValue n && n.TryGetValue<int>(out var number) && number == issue
            && e["to_status"] is JsonValue))
        {
            var from = e["from_status"]?.ToString();
            var to = e["to_status"]?.ToString();
            if (to == DesignStatus)
            {
                approved = null;
            }

            if (to == "needs-human")
            {
                escalation = e;
            }
            else if (from == "needs-human" && to == "ready" && escalation?["from_status"]?.ToString() == DesignStatus)
            {
                approved = new DesignDecision(escalation["head_sha"]?.ToString() is { Length: 40 } sha ? sha : null);
            }
            else if (from == DesignStatus && to == "ready" && e["outcome"]?.ToString() == "style_approved")
            {
                // ADR-098: an MVP's design in a style Daniel approved, approved by the factory at the commit it pushed
                approved = new DesignDecision(e["head_sha"]?.ToString() is { Length: 40 } own ? own : null);
            }
        }

        return approved;
    }

    /// <summary>
    /// The commit the review had approved when the PR lost a conflict with main (ADR-166), while the issue's last move is
    /// the merge gate sending it back, or Daniel's answer to a PR the gate gave him over such a conflict (ADR-170). Null
    /// after any other move, whose reason may be to change the work.
    /// </summary>
    public ConflictedWork? ConflictOf(string repo, int issue)
    {
        var moves = All().Where(e =>
            e["repo"]?.ToString() == repo
            && e["issue"] is JsonValue n && n.TryGetValue<int>(out var number) && number == issue
            && e["to_status"] is JsonValue).TakeLast(2).ToList();
        var last = moves.LastOrDefault();
        var answered = moves.Count == 2 && last?["stage"]?.ToString() == "command" && last["outcome"]?.ToString() == "answer";
        var conflict = answered ? moves[0] : last;
        return conflict?["stage"]?.ToString() == Attention.MergeGate.EventStage
            && (answered
                ? conflict["outcome"]?.ToString() == Attention.MergeGate.OnNotMergeable && conflict["reason"]?.ToString() == Attention.MergeGate.ConflictReason
                : conflict["outcome"]?.ToString() == Attention.MergeGate.OnConflict)
            && conflict["head_sha"]?.ToString() is { } sha && Stages.PullRequests.IsSha(sha) ? new(sha, answered) : null;
    }

    /// <summary>
    /// The issues whose PR lost a conflict with main before this one's did, the first to lose first (ADR-170); all of them
    /// when this one never did. Only those that last went into development after <paramref name="since"/>, so a stuck one
    /// doesn't hold the rest up. The order is strict: no two issues are each before the other.
    /// </summary>
    public IReadOnlyList<int> ConflictedBefore(string repo, int issue, DateTimeOffset since)
    {
        var order = new List<int>();
        var developed = new Dictionary<int, DateTimeOffset>();
        foreach (var e in All())
        {
            if (e["repo"]?.ToString() != repo || e["issue"] is not JsonValue n || !n.TryGetValue<int>(out var number)
                || e["to_status"]?.ToString() != Attention.MergeGate.InDev)
            {
                continue;
            }

            if (DateTimeOffset.TryParse(e["ts"]?.ToString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var ts))
            {
                developed[number] = ts;
            }

            if (e["stage"]?.ToString() == Attention.MergeGate.EventStage && e["outcome"]?.ToString() == Attention.MergeGate.OnConflict && !order.Contains(number))
            {
                order.Add(number);
            }
        }

        return [.. order.TakeWhile(i => i != issue).Where(i => developed.TryGetValue(i, out var at) && at >= since)];
    }

    /// <summary>The status a ticket's design is drafted in (labels.yml, ADR-063).</summary>
    public const string DesignStatus = "design";

    /// <summary>
    /// How often the issue made the move <paramref name="from"/> → <paramref name="to"/> since a
    /// human last took it out of needs-human: the rounds a loop has used. A human's answer starts
    /// the count again; the loop's earlier rounds were already shown to them.
    /// </summary>
    public int MovesSinceHuman(string repo, int issue, string from, string to)
    {
        var moves = All().Where(e =>
            e["repo"]?.ToString() == repo
            && e["issue"] is JsonValue n && n.TryGetValue<int>(out var number) && number == issue
            && e["to_status"] is JsonValue).ToList();
        var human = moves.FindLastIndex(e => e["from_status"]?.ToString() == "needs-human");
        // ADR-099: the merge gate sending a conflict back is no round of the review loop
        return moves.Skip(human + 1).Count(e => e["from_status"]?.ToString() == from && e["to_status"]?.ToString() == to
            && e["outcome"]?.ToString() != Attention.MergeGate.OnConflict);
    }

    /// <summary>
    /// How many events of <paramref name="stage"/> with <paramref name="outcome"/> the issue has
    /// since a human last took it out of needs-human (ADR-053: the one automatic retry), or last
    /// sent it back with /rebuild (ADR-158: a fresh conflict-rebuild count is Daniel's explicit decision).
    /// </summary>
    public int OutcomesSinceHuman(string repo, int issue, string stage, string outcome)
    {
        var mine = All().Where(e =>
            e["repo"]?.ToString() == repo
            && e["issue"] is JsonValue n && n.TryGetValue<int>(out var number) && number == issue).ToList();
        var human = mine.FindLastIndex(e => e["from_status"]?.ToString() == "needs-human"
            || (e["stage"]?.ToString() == "command" && e["outcome"]?.ToString() == "rebuild"));
        return mine.Skip(human + 1).Count(e => e["stage"]?.ToString() == stage && e["outcome"]?.ToString() == outcome);
    }

    public IReadOnlyList<JsonObject> Since(DateTimeOffset from) =>
        All().Where(e => DateTimeOffset.TryParse(e["ts"]?.ToString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var ts) && ts >= from).ToList();

    /// <summary>
    /// True if fewer than <paramref name="limit"/> stage runs started since midnight UTC
    /// (budgets.yml rate_limits.stage_runs_per_day). A run's event names its model; a budget
    /// refusal isn't a run, and neither are label moves and human commands, which name none.
    /// </summary>
    public bool WithinDailyRuns(int limit, DateTimeOffset now) =>
        limit <= 0 || Since(new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero))
            .Count(e => e["model"] is JsonValue && e["outcome"]?.ToString() != "budget_exceeded" && !IsWait(e)) < limit;
}

/// <summary>Daniel approved the ticket's design (ADR-063); <c>Commit</c> is the design he saw, or null when he went on without one.</summary>
public sealed record DesignDecision(string? Commit);

/// <summary>An approved commit that conflicts with main (ADR-166); <c>Answered</c> when Daniel sent it back with an answer to follow too (ADR-170).</summary>
public sealed record ConflictedWork(string Sha, bool Answered);
