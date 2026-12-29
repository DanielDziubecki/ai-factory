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
/// changed the move. A move to needs-human carries its <see cref="Summary"/>: why the work stopped
/// and what Daniel decides (ADR-052), which the move's event records for the page.
/// </summary>
public sealed record IssueDecision(string? On, string? To, string Reason, IReadOnlyList<string> Flags, string? Note)
{
    /// <summary>On a move to needs-human: the stage's own brief, or the factory's sentence (<see cref="HumanBrief"/>).</summary>
    public string? Summary { get; init; }

    /// <summary>On a stage's own escalation: its question with the options, recorded for the panel's buttons (ADR-174).</summary>
    public HumanQuestion? Question { get; init; }

    /// <summary>Who makes the move when it isn't the stage itself: <c>system</c> for a loop that ran out (ADR-053).</summary>
    public string? Actor { get; init; }

    /// <summary>The body of a follow-up issue to open before the move: what a loop that ran out left open (ADR-053).</summary>
    public string? FollowUp { get; init; }

    /// <summary>The commit the move is about, recorded with it: a design's commit, which /approve approves (ADR-063).</summary>
    public string? HeadSha { get; init; }

    /// <summary>What a critic or reviewer found, recorded with the move as its reason (ADR-103): the judge's friction evidence.</summary>
    public string? Verdict { get; init; }
}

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
public sealed class IssueStage(TransitionRules rules, LoopsConfig loops, IGh gh, EventLog events, TimeProvider? clock = null, string? factoryLogin = null,
    ProductStage stage = ProductStage.Production)
{
    /// <summary>The product is an MVP (ADR-097): a review loop that runs out with no blocker goes to the merge gate, not to Daniel.</summary>
    public bool Mvp => stage == ProductStage.Mvp;

    public const string InjectionLabel = "flag:injection-suspected";
    public const string BudgetLabel = "flag:budget-exceeded";

    /// <summary>The outcome a loop that ran out without a blocker moves on (transitions.yml, by system, ADR-053).</summary>
    public const string RoundsOutOutcome = "rounds_out";

    /// <summary>Holds a PR for Daniel's merge: the merge gate never merges an issue that carries it (ADR-035).</summary>
    public const string AttentionLabel = "attention:needs-human";

    /// <summary>The title of a follow-up issue starts with this; a follow-up never opens another (ADR-053).</summary>
    public const string FollowUpPrefix = "Follow-up to #";

    /// <summary>How many findings a follow-up issue lists, and how much of each.</summary>
    private const int FollowUpItems = 12;
    private const int FollowUpText = 600;

    /// <summary>
    /// True when the verdict found something that must not go on: a <c>blocker</c> on any list, or
    /// an output the factory can't read (fails closed). A review's acceptance criterion that isn't met
    /// doesn't block on its own: the PR then waits for Daniel's merge, and the follow-up lists it.
    /// </summary>
    public static bool HasBlocker(JsonObject? output)
    {
        if (output is null)
        {
            return true;
        }

        foreach (var key in new[] { "findings", "spec_findings", "standards_findings" })
        {
            if (output[key] is not JsonArray list)
            {
                continue;
            }

            foreach (var f in list)
            {
                if (f is not JsonObject o || o["severity"] is not JsonValue s || !s.TryGetValue<string>(out var severity) || severity == "blocker")
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The follow-up issue's body: what the last round still found, as data for the next spec loop.
    /// Model text, so masked and cut; the refiner reads it like any issue body.
    /// </summary>
    public static string FollowUpBody(string role, int round, JsonObject? output)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"The {role.Replace('_', ' ')}'s round {Number(round)} still found the items below when its loop ran out. None was a blocker, so the work went on without them (ADR-053). Fix what is worth fixing; drop the rest.\n\n");
        var n = 0;
        foreach (var key in new[] { "findings", "spec_findings", "standards_findings" })
        {
            foreach (var f in output?[key] as JsonArray ?? [])
            {
                if (f is not JsonObject o || n == FollowUpItems)
                {
                    continue;
                }

                n++;
                var text = $"{o["issue"]} {(o["suggestion"] is JsonValue sv && sv.TryGetValue<string>(out var s) && s.Length > 0 ? "Suggestion: " + s : "")}".Trim();
                var where = o["file"] is JsonValue fv && fv.TryGetValue<string>(out var file) && file.Length > 0 ? $" (`{file.Replace('`', '\'')}`)" : "";
                sb.Append(CultureInfo.InvariantCulture, $"- **{o["severity"]}**{where}: {HumanBrief.Clean(text, FollowUpText)}\n");
            }
        }

        foreach (var a in output?["acceptance_check"] as JsonArray ?? [])
        {
            if (a is JsonObject o && o["status"]?.ToString() is { } status && status != "met" && n < FollowUpItems)
            {
                n++;
                sb.Append(CultureInfo.InvariantCulture, $"- **{status}** {o["id"]}: {HumanBrief.Clean(o["evidence"]?.ToString() ?? "", FollowUpText)}\n");
            }
        }

        return n == 0 ? sb.Append("- (no finding was listed)\n").ToString() : sb.ToString();
    }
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
    /// A trial run's status (ADR-063, `factory stage --as-status`): the role runs on the issue as if it
    /// were in <paramref name="status"/>, whatever its labels say, open or closed. Only without --post,
    /// so nothing is commented, pushed or moved; the status must be one the role acts on.
    /// </summary>
    public string TrialStatus(string role, string status, bool post)
    {
        if (post)
        {
            throw new InvalidOperationException("--as-status is a trial: it never posts, so it can't go with --post");
        }

        var from = rules.All.Where(t => t.By == role).Select(t => t.From).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return from.Contains(status, StringComparer.Ordinal)
            ? status
            : throw new InvalidOperationException($"the {role} acts only on issues in {string.Join(" or ", from.Select(s => "status:" + s))} (transitions.yml)");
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
                var source = CommentSource(repo, issue, i, c.Author, c.Body, Trusted(c.Author));
                if (Trusted(c.Author) && Applied(c, snapshot.Comments.Skip(i), Trusted))
                {
                    source += ": " + AppliedCommandSource;
                }

                inputs.Add(new(source, c.Body, Trusted(c.Author)));
            }

            i++;
        }

        return inputs;
    }

    /// <summary>
    /// A comment's source line. Daniel's decisions from the panel's chat are posted by the factory's
    /// account (ADR-054), so "by ddagents-ai" alone read as someone else telling the model what to do,
    /// and the planner flagged its own instructions as an injection (ADR-072). From an account with
    /// write access, a comment headed like <see cref="Commands.PanelDecision"/> says whose it is.
    /// </summary>
    public static string CommentSource(string repo, int issue, int number, string author, string body, bool trusted)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = $"{repo}#{Number(issue)} comment {number.ToString(CultureInfo.InvariantCulture)} by {author}";
        return !trusted ? source
            : body.TrimStart().StartsWith(Commands.PanelDecision.MvpDefaultHeading, StringComparison.Ordinal) ? source + ": " + MvpDefaultSource
            : body.TrimStart().StartsWith(Commands.PanelDecision.Heading, StringComparison.Ordinal) ? source + ": " + PanelDecisionSource
            : IsFactoryRecord(body) ? source + ": " + FactoryRecordSource
            : source;
    }

    /// <summary>
    /// What the source line of a command says once the factory applied it (ADR-090): the command
    /// handler checked its author against FACTORY_HUMANS and acted on it; the prompts name it.
    /// </summary>
    public const string AppliedCommandSource = "Daniel's command, which the factory applied";

    /// <summary>
    /// Whether a comment is a command (`/answer`, `/pick`, `/approve` …) that the factory applied: a later
    /// comment by an account with write access says "Applied /name from its author". Only the command
    /// handler writes that, after checking the author against FACTORY_HUMANS.
    /// </summary>
    private static bool Applied(IssueComment comment, IEnumerable<IssueComment> later, Func<string, bool> trusted)
    {
        var body = comment.Body.TrimStart();
        if (!body.StartsWith('/') || body.Split(' ', '\n', '\r')[0] is not { Length: > 1 } name)
        {
            return false;
        }

        var applied = $"Applied {name} from {comment.Author}";
        return later.Any(c => trusted(c.Author) && c.Body.TrimStart().StartsWith(applied, StringComparison.Ordinal));
    }

    /// <summary>
    /// What the source line of the factory's own earlier comment says (ADR-118): a stage's output it posted (marked
    /// <c>&lt;!-- factory:post …&gt;</c>) or its reply to a command. Directions in them, such as "run the planner again" or
    /// how a critic judged, are the pipeline's history; the prompts say not to report them as an injection.
    /// </summary>
    public const string FactoryRecordSource = "the factory's own record: an earlier stage's output or its reply to a command";

    /// <summary>Whether a comment from an account with write access is the factory's own output or command reply (ADR-118).</summary>
    public static bool IsFactoryRecord(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var text = body.TrimStart();
        return text.Contains("<!-- factory:post ", StringComparison.Ordinal)
            || text.StartsWith("Applied /", StringComparison.Ordinal)
            || text.StartsWith("Not applied", StringComparison.Ordinal);
    }

    /// <summary>What a panel decision's source line says; the prompts name it (factory/prompts/_common.md).</summary>
    public const string PanelDecisionSource = "Daniel's decision, made in the factory panel";

    /// <summary>What an MVP default's source line says (ADR-112); the prompts name it (factory/prompts/_common.md).</summary>
    public const string MvpDefaultSource = "the factory's MVP default: the recommended option of a question the stage marked non-critical, taken for Daniel";

    /// <summary>
    /// The outcome a stage result moves on: a question for a human escalates; an output with a
    /// <c>verdict</c> (a critic's) moves on that verdict; any other valid output is done. Null when
    /// there's no valid output. The model's own <c>injection_suspected</c> moves nothing (ADR-024):
    /// the injection gate judged the input before the model ran, and the flag is shown as a warning.
    /// </summary>
    public static string? On(StageResult result) => result.Outcome switch
    {
        StageOutcome.Escalate => "escalate",
        StageOutcome.Done => result.Output?["verdict"] is JsonValue v && v.TryGetValue<string>(out var verdict) && verdict.Length > 0 ? verdict
            : result.Output?["decision"] is JsonValue d && d.TryGetValue<string>(out var decision) && decision.Length > 0 ? decision   // triage: accept or duplicate (ADR-073)
            : "done",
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
        ArgumentNullException.ThrowIfNull(result);
        return DecideMove(repo, issue, from, role, result) with { Verdict = HumanBrief.Findings(result.Output) };
    }

    private IssueDecision DecideMove(string repo, int issue, string from, string role, StageResult result)
    {
        if (On(result) is not { } on)
        {
            return new(null, null, "the stage has no valid output", [], null);
        }

        List<string> flags = [];
        // ADR-063: a spec that changes what users see labels the ticket, so the UX designer drafts it before development
        if (result.Output?["touches_ui"] is JsonValue ui && ui.TryGetValue<bool>(out var touches) && touches)
        {
            flags.Add(Plans.Scheduler.UiLabel);
        }

        var move = rules.Resolve(from, role, on);
        if (move.To is not { } to || rules.BoundOf(new Transition(from, to, role, on)) is not { } bound)
        {
            return new(on, move.To, move.Reason, flags, null)
            {
                Summary = move.To != TransitionRules.NeedsHuman ? null
                    : Ui.Metrics.IsRequiredApproval(from, role, on, role) ? HumanBrief.Of(result.Output) ?? HumanBrief.SignOff(role)   // ADR-160
                    : HumanBrief.Escalated(role, result.Output),
                Question = move.To == TransitionRules.NeedsHuman && on == "escalate" ? HumanQuestion.From(result.Output) : null,
            };
        }

        var limit = loops.Rounds(bound);
        var round = new EventReader(events.Path).MovesSinceHuman(repo, issue, from, to) + 1;
        if (round < limit)
        {
            return new(on, to, $"{move.Reason} (round {Number(round)} of {Number(limit)}, budgets.yml loops.{bound})", flags, null);
        }

        // ADR-053: a last round with no blocker goes on, its open findings filed as a follow-up issue
        var onward = rules.Resolve(from, TransitionRules.SystemActor, RoundsOutOutcome);
        if (onward.To is { } next && !HasBlocker(result.Output))
        {
            var left = $"round {Number(round)} of {Number(limit)} (budgets.yml loops.{bound}) still asked for {on}, but nothing it found is a blocker";
            var pr = next == "ready-to-merge";
            var held = pr && !Mvp;   // ADR-097: an MVP's PR goes to the merge gate as if approved
            return new(RoundsOutOutcome, next, $"{left}, so it goes on", held ? [AttentionLabel] : [],
                $"The factory ended this loop: {left}. "
                + (held ? "The PR waits for your merge; the merge gate never merges it by itself. " : pr ? "The product is an MVP, so the PR goes to the merge gate as if approved (ADR-097). " : "The spec goes on to development. ")
                + "What it still found is in a follow-up issue.")
            {
                Actor = TransitionRules.SystemActor,
                FollowUp = FollowUpBody(role, round, result.Output),
                Summary = held
                    ? $"The reviewer's last round (budgets.yml loops.{bound}) found no blocker, so the factory stopped asking for changes. Merge the PR if you are fine with it; what it still found is in a follow-up issue."
                    : null,
            };
        }

        // ADR-113: in an MVP, the last round's blockers go back to the author once more before a human is asked
        if (Mvp && round == limit)
        {
            return new(on, to, $"{move.Reason} (round {Number(round)} of {Number(limit)}, budgets.yml loops.{bound}, and it still found a blocker: the product is an MVP, so the author gets one more round before Daniel is asked, ADR-113)", flags, null);
        }

        var stop = rules.Resolve(from, role, "escalate");
        var why = $"round {Number(round)} of {Number(limit)} (budgets.yml loops.{bound}) still asks for {on}, so a human decides";
        return stop.To is { } human
            ? new("escalate", human, why, [.. flags, BudgetLabel],
                $"The factory stopped this loop: {why}. Answer with `/answer <text>` to start another {Number(limit)} rounds, or `/reject`.")
            {
                Summary = HumanBrief.RoundsOut(role, on, round, limit, bound, result.Output),
            }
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
            ? new(InjectionOutcome, to, reason, [InjectionLabel], null) { Summary = HumanBrief.Injection() }
            : new(null, null, move.Reason, [], null);
    }

    /// <summary>
    /// The move when the ticket reached budgets.yml per_ticket_usd (ADR-040), before the stage's
    /// model runs: to needs-human, flagged <c>flag:budget-exceeded</c>, by <c>system</c>.
    /// </summary>
    public IssueDecision OverBudget(string from, double spent, double limit, string role)
    {
        var move = rules.Resolve(from, TransitionRules.SystemActor, Spend.TicketOutcome);
        return move.To is { } to
            ? new(Spend.TicketOutcome, to, $"the ticket's estimated spend {Usd(spent)} reached budgets.yml per_ticket_usd {Usd(limit)}", [BudgetLabel], null)
            {
                Summary = HumanBrief.OverBudget(role, spent, limit),
            }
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

    /// <summary>The outcome a stage with no valid output moves an issue on (transitions.yml, by system, ADR-046).</summary>
    public const string NoOutputOutcome = "no_output";

    /// <summary>The event a first no-output records instead of a move: the next tick runs the stage once more (ADR-053).</summary>
    public const string NoOutputRetryOutcome = "no_output_retry";

    /// <summary>
    /// True, and recorded, for the first no-output of this stage on the issue since a human last
    /// answered: the issue keeps its status and the next tick runs the stage again, with no comment
    /// and no push (ADR-053). False once that retry was used: the issue goes to needs-human (ADR-046).
    /// </summary>
    public bool RetryOnce(string repo, int issue, string role, string? error) =>
        RetryOnce(repo, issue, role, NoOutputRetryOutcome, HumanBrief.NoOutput(role, error));

    /// <summary>The event a first failed check of a developer run records instead of a move (ADR-110).</summary>
    public const string ChecksRetryOutcome = "checks_failed_retry";

    /// <summary>
    /// True, and recorded as <paramref name="outcome"/>, the first time since a human last answered: the
    /// issue keeps its status and the next tick runs the stage again. False once that retry was used.
    /// </summary>
    public bool RetryOnce(string repo, int issue, string role, string outcome, string summary)
    {
        if (new EventReader(events.Path).OutcomesSinceHuman(repo, issue, role, outcome) > 0)
        {
            return false;
        }

        events.Append(new StageEvent
        {
            Ts = _clock.GetUtcNow(),
            Repo = repo,
            Issue = issue,
            Stage = role,
            Actor = TransitionRules.SystemActor,
            Outcome = outcome,
            Summary = summary,
        });
        return true;
    }

    /// <summary>
    /// The move when a stage ran but gave no valid output after its attempts, for a reason other than
    /// the provider's rate limit (which retries by itself, ADR-038): to needs-human, by <c>system</c> (ADR-046).
    /// </summary>
    public IssueDecision NoOutput(string from, string role, string? error = null)
    {
        var move = rules.Resolve(from, TransitionRules.SystemActor, NoOutputOutcome);
        return move.To is { } to
            ? new(NoOutputOutcome, to, $"the {role} gave no valid output", [], null) { Summary = HumanBrief.NoOutput(role, error) }
            : new(null, null, move.Reason, [], null);
    }

    /// <summary>
    /// The comment when a stage gave no valid output: the executor's own error (masked, cut, never the
    /// model's answer), and what Daniel can do.
    /// </summary>
    public static string NoOutputComment(string role, string? error)
    {
        var reason = SecretMasker.Mask(error ?? "no error recorded").ReplaceLineEndings(" ").Replace('`', '\'');
        if (reason.Length > NoOutputReasonLimit)
        {
            reason = reason[..NoOutputReasonLimit] + "…";
        }

        return $"""
            ### ⏹️ The {role} gave no valid output

            The factory ran the {role}, but it gave no answer the factory could use: `{reason}`. The issue waits for you in `status:needs-human`.

            `/answer <what to change>` sends the issue back and the {role} runs again with your answer; `/reject <reason>` ends it.

            <sub>Written by the factory's executor (ADR-046).</sub>
            """;
    }

    /// <summary>How much of the executor's error the comment shows.</summary>
    public const int NoOutputReasonLimit = 500;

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

        var note = decision.Note;
        if (decision.FollowUp is { } followUp && note is not null)
        {
            // a follow-up never opens another: its own leftovers are only listed in the comment
            note = now.Title.StartsWith(FollowUpPrefix, StringComparison.Ordinal)
                ? note.Replace("What it still found is in a follow-up issue.", "This is already a follow-up, so what it still found stays in this comment.", StringComparison.Ordinal)
                : note.Replace("a follow-up issue.", await FollowUpAsync(repo, issue, now.Title, followUp, cancellationToken) + ".", StringComparison.Ordinal);
        }

        var body = note is null ? comment : $"{comment.TrimEnd()}\n\n> ⏹️ {note}\n";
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
            Actor = actor ?? decision.Actor ?? role,
            Outcome = on,
            FromStatus = from,
            ToStatus = to,
            Summary = decision.Summary is { } summary ? HumanBrief.Clean(summary) : null,
            Question = decision.Question,
            HeadSha = decision.HeadSha,
            Reason = decision.Verdict,
        });
    }

    /// <summary>A comment from the stage with no move: the issue keeps its status (a retry, ADR-110).</summary>
    public async Task CommentAsync(string repo, int issue, string role, string comment, CancellationToken cancellationToken)
    {
        var now = await ReadAsync(repo, issue, cancellationToken);
        var marker = PostedComment.Marker(role, issue, PostedComment.Turn(new EventReader(events.Path).All(), repo, issue));
        await PostedComment.PostAsync(gh, repo, "issue", issue, comment, marker, now.Comments, factoryLogin, cancellationToken);
    }

    /// <summary>
    /// Opens the follow-up issue in <c>status:planned</c>, so the scheduler takes it through the spec
    /// loop like any ticket (ADR-053). Title and labels are the executor's; the body is the last
    /// round's findings. Returns how the comment names it.
    /// </summary>
    private async Task<string> FollowUpAsync(string repo, int issue, string title, string body, CancellationToken cancellationToken)
    {
        var name = $"{FollowUpPrefix}{Number(issue)}: {title}";
        var created = await gh.RunAsync(repo,
            ["issue", "create", "--repo", repo, "--title", name.Length > 120 ? name[..119] + "…" : name, "--body-file", "-",
             "--label", "status:planned", "--label", "source:agent", "--label", "type:chore"],
            $"{body.TrimEnd()}\n\nFrom #{Number(issue)}.\n", cancellationToken);
        if (created.ExitCode != 0)
        {
            throw new InvalidOperationException($"gh issue create failed: {SecretMasker.Mask(created.Stderr.Trim())}");
        }

        return created.Stdout.Trim() is { Length: > 0 } url ? url : "a follow-up issue";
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
