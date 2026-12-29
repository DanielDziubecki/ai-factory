using System.Globalization;
using System.Text.Json;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Core.Commands;

public enum CommandStatus
{
    /// <summary>Not a command, or not from FACTORY_HUMANS: nothing read, nothing written.</summary>
    Ignored,

    /// <summary>A command from a human that can't be applied; the reply says why.</summary>
    Rejected,

    /// <summary>Allowed, but a dry run: nothing written.</summary>
    Accepted,

    /// <summary>The label moved and the event is in the log.</summary>
    Applied,
}

/// <summary>Where a command came from: a comment on GitHub, or the Apply button of `factory ui`'s issue chat (ADR-054).</summary>
public enum CommandVia
{
    /// <summary>A comment on the issue or its PR, by a login checked against FACTORY_HUMANS.</summary>
    Comment,

    /// <summary>
    /// `factory ui`: the panel's own guards (tailnet or SSH tunnel, Host and Origin checks, the page's token)
    /// stand where FACTORY_HUMANS stands for a comment. The author is <see cref="TransitionRules.HumanActor"/>.
    /// </summary>
    Panel,

    /// <summary>
    /// The factory itself, in an MVP (ADR-112): the recommended option of a stage's question the stage marked
    /// non-critical. Only the executor makes such a request, right after the stage's own escalation; the
    /// author is <see cref="TransitionRules.SystemActor"/>, and the move is the one Daniel's command would make.
    /// </summary>
    MvpDefault,
}

/// <summary>
/// A comment on an issue: who wrote it and what it says (untrusted). From the panel (ADR-054), the
/// author is `human` and <c>Reason</c> is the short reason the decision comment on the issue carries.
/// </summary>
public sealed record CommandRequest(string Repo, int Issue, string Author, string Body, CommandVia Via = CommandVia.Comment, string? Reason = null);

public sealed record CommandDecision(CommandStatus Status, string? Command, string? From, string? To, string Reason);

/// <summary>
/// Applies a human's comment command to an issue, as the factory (ADR-022). The order is the
/// safety: the author against FACTORY_HUMANS, the command's form, the issue's one status label
/// read from GitHub, the escalation's origin from the factory's own event log, the move against
/// transitions.yml (or, for a plan the factory posted, its record: /approve builds the plan).
/// Only then the label moves and the event is appended. Nobody else gets a
/// reply, so a stranger's comments cost one parse and nothing more.
/// </summary>
public sealed class CommandHandler(TransitionRules rules, IReadOnlySet<string> humans, EventLog events, IGh gh, TimeProvider? clock = null, PlanStore? plans = null)
{
    private const string StatusPrefix = "status:";
    private const string ReadyToMerge = "ready-to-merge";

    /// <summary>What the event of an MVP default records as its reason (ADR-112).</summary>
    public const string MvpDefaultReason = "mvp_default";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<CommandDecision> HandleAsync(CommandRequest request, bool apply, CancellationToken cancellationToken)
    {
        var parsed = CommandParser.Parse(request.Body);
        if (parsed.Command is null && parsed.Error is null)
        {
            return new(CommandStatus.Ignored, null, null, null, "not a command");
        }

        if (request.Via == CommandVia.Panel)
        {
            // ADR-054: the panel decides as `human`; the page's guards checked who pressed Apply
            if (request.Author != TransitionRules.HumanActor)
            {
                throw new ArgumentException($"a command from the panel is by '{TransitionRules.HumanActor}'", nameof(request));
            }
        }
        else if (request.Via == CommandVia.MvpDefault)
        {
            // ADR-112: the factory takes a recommended option only by /pick, as `system`
            if (request.Author != TransitionRules.SystemActor || parsed.Command?.Kind != CommandKind.Pick)
            {
                throw new ArgumentException($"an MVP default is a /pick by '{TransitionRules.SystemActor}'", nameof(request));
            }
        }
        else if (!humans.Contains(request.Author))
        {
            return new(CommandStatus.Ignored, null, null, null, "the author is not in FACTORY_HUMANS");
        }

        if (parsed.Command is not { } command)
        {
            return await RejectAsync(request, null, null, parsed.Error!, apply, cancellationToken);
        }

        var (statuses, attention) = await LabelsAsync(request, cancellationToken);
        if (statuses.Count != 1)
        {
            return await RejectAsync(request, command, null,
                $"the issue has {statuses.Count} status labels; a command needs exactly one", apply, cancellationToken);
        }

        var from = statuses[0];
        TransitionResolution target;
        if (from == ReadyToMerge && command.Kind == CommandKind.Rebuild)
        {
            // ADR-158: the one command outside needs-human; a held PR is built again on main, no escalation to return to
            target = rules.Resolve(from, TransitionRules.HumanActor, command.On);
        }
        else if (command.Kind == CommandKind.Rebuild)
        {
            return await RejectAsync(request, command, null,
                $"/rebuild acts only on a PR held in status:{ReadyToMerge}", apply, cancellationToken);
        }
        else if (from != TransitionRules.NeedsHuman)
        {
            return await RejectAsync(request, command, null,
                $"the issue isn't waiting for a human (status:{TransitionRules.NeedsHuman})", apply, cancellationToken);
        }
        else
        {
            // a plan the factory posted: /approve builds it, /reject ends it like any other issue; an
            // idea's plan also takes /answer, which sends it back to the planner (ADR-061)
            if (plans?.Load(request.Repo, request.Issue) is { } plan)
            {
                switch (command.Kind)
                {
                    case CommandKind.Approve:
                        return await ApprovePlanAsync(request, command, plan, apply, cancellationToken);
                    case CommandKind.Answer when plan.Idea && plan.Built:
                        return await RejectAsync(request, command, from,
                            "an approval already started building this plan; /approve again finishes it, or /reject", apply, cancellationToken);
                    case CommandKind.Answer when plan.Idea:
                        break;
                    case CommandKind.Answer or CommandKind.Pick:
                        return await RejectAsync(request, command, from,
                            plan.Idea ? "an idea's plan takes /approve, /answer with what to change, or /reject" : "a plan takes /approve, or /reject with a reason",
                            apply, cancellationToken);
                }
            }

            var origin = new EventReader(events.Path).OriginOf(request.Repo, request.Issue);
            target = rules.Resolve(from, TransitionRules.HumanActor, command.On, origin);
        }

        if (target.To is not { } to)
        {
            return await RejectAsync(request, command, from, target.Reason, apply, cancellationToken);
        }

        if (!apply)
        {
            return new(CommandStatus.Accepted, command.Name, from, to, target.Reason);
        }

        List<string> args = ["issue", "edit", Number(request), "--repo", request.Repo, "--remove-label", StatusPrefix + from, "--add-label", StatusPrefix + to];
        if (command.Kind == CommandKind.Rebuild && attention)
        {
            // ADR-158: the PR is no longer held for Daniel
            args.AddRange(["--remove-label", IssueStage.AttentionLabel]);
        }

        var edit = await gh.RunAsync(request.Repo, args, null, cancellationToken);
        if (edit.ExitCode != 0)
        {
            throw new InvalidOperationException($"gh issue edit failed: {SecretMasker.Mask(edit.Stderr.Trim())}");
        }

        events.Append(new StageEvent
        {
            Ts = _clock.GetUtcNow(),
            Repo = request.Repo,
            Issue = request.Issue,
            Stage = "command",
            Actor = request.Author,
            Outcome = command.On,
            FromStatus = from,
            ToStatus = to,
            Reason = request.Via == CommandVia.MvpDefault ? MvpDefaultReason : null,
        });

        var replied = await ReplyAsync(request, $"Applied {command.Name} from {Who(request)}: status:{from} → status:{to}.", cancellationToken);
        return new(CommandStatus.Applied, command.Name, from, to, target.Reason + (replied ? "" : " (the reply wasn't posted)"));
    }

    /// <summary>
    /// Creates the plan's milestones and tickets from the factory's own record, then closes the
    /// plan issue without a status label: it isn't a ticket. An approval that stops halfway says
    /// so, and the next /approve continues it.
    /// </summary>
    private async Task<CommandDecision> ApprovePlanAsync(CommandRequest request, HumanCommand command, PlanRecord record, bool apply, CancellationToken cancellationToken)
    {
        var from = TransitionRules.NeedsHuman;
        var plan = ApprovablePlan.Parse(record.Plan);
        if (plan.InjectionSuspected)
        {
            return await RejectAsync(request, command, from,
                "the planner reported text in its input that tried to instruct it; check the product plan and run the planner again", apply, cancellationToken);
        }

        var what = $"{Count(plan.Milestones.Count, "milestone")} and {Count(plan.TicketCount, "ticket")}";
        if (!apply)
        {
            return new(CommandStatus.Accepted, command.Name, from, null, $"creates {what} from the plan, then closes it");
        }

        // ADR-175: before anything is created; an approval that continues was checked when it started
        var approval = new PlanApproval(gh, plans!);
        if (!record.Built && await approval.WaitProblemAsync(record, plan, cancellationToken) is { } problem)
        {
            return await RejectAsync(request, command, from, problem, apply, cancellationToken);
        }

        try
        {
            await approval.ApplyAsync(record, plan, cancellationToken);
        }
        catch (PlanApprovalException ex)
        {
            await ReplyAsync(request,
                $"Not finished {command.Name}: {ex.Created.ToString(CultureInfo.InvariantCulture)} of {ex.Total.ToString(CultureInfo.InvariantCulture)} tickets created. Post {command.Name} again to create the rest; nothing is created twice.",
                cancellationToken);
            return new(CommandStatus.Rejected, command.Name, from, null, ex.Message);
        }

        // close first: if that fails the issue still waits, and /approve again finishes the job
        await RequireAsync(request, ["issue", "close", Number(request), "--repo", request.Repo, "--reason", "completed"], "gh issue close", cancellationToken);
        await RequireAsync(request, ["issue", "edit", Number(request), "--repo", request.Repo, "--remove-label", StatusPrefix + from], "gh issue edit", cancellationToken);
        events.Append(new StageEvent
        {
            Ts = _clock.GetUtcNow(),
            Repo = request.Repo,
            Issue = request.Issue,
            Stage = "command",
            Actor = request.Author,
            Outcome = command.On,
            FromStatus = from,
        });

        // keys and numbers only: the titles are on the tickets themselves
        var milestones = string.Join(", ", plan.Milestones.Select(m => $"{m.Key} (milestone {record.Milestones[m.Key].ToString(CultureInfo.InvariantCulture)})"));
        var tickets = string.Join(", ", plan.Milestones.SelectMany(m => m.Tickets).Select(t => $"#{record.Tickets[t.Key].ToString(CultureInfo.InvariantCulture)} {t.Key}"));
        var replied = await ReplyAsync(request,
            $"Applied {command.Name} from {Who(request)}: created {milestones} with {Count(plan.TicketCount, "ticket")} in status:planned: {tickets}. This plan is closed.",
            cancellationToken);
        return new(CommandStatus.Applied, command.Name, from, null, $"created {what}" + (replied ? "" : " (the reply wasn't posted)"));
    }

    private async Task RequireAsync(CommandRequest request, IReadOnlyList<string> args, string what, CancellationToken cancellationToken)
    {
        var result = await gh.RunAsync(request.Repo, args, null, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"{what} failed: {SecretMasker.Mask(result.Stderr.Trim())}");
        }
    }

    private static string Count(int n, string noun) => $"{n.ToString(CultureInfo.InvariantCulture)} {noun}{(n == 1 ? "" : "s")}";

    private async Task<CommandDecision> RejectAsync(CommandRequest request, HumanCommand? command, string? from, string reason, bool apply, CancellationToken cancellationToken)
    {
        // a refusal from the panel is shown on the page; only a decision leaves a comment (ADR-054)
        if (apply && request.Via == CommandVia.Comment)
        {
            await ReplyAsync(request, $"Not applied{(command is null ? "" : " " + command.Name)}: {reason}. Nothing changed.", cancellationToken);
        }

        return new(CommandStatus.Rejected, command?.Name, from, null, reason);
    }

    /// <summary>
    /// The issue's bare status names, and whether it carries attention:needs-human, read from GitHub now
    /// rather than from the event payload.
    /// </summary>
    private async Task<(List<string> Statuses, bool Attention)> LabelsAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        var view = await gh.RunAsync(request.Repo, ["issue", "view", Number(request), "--repo", request.Repo, "--json", "labels"], null, cancellationToken);
        if (view.ExitCode != 0)
        {
            throw new InvalidOperationException($"gh issue view failed: {SecretMasker.Mask(view.Stderr.Trim())}");
        }

        try
        {
            using var doc = JsonDocument.Parse(view.Stdout);
            var names = doc.RootElement.GetProperty("labels").EnumerateArray()
                .Select(l => l.GetProperty("name").GetString() ?? "")
                .ToList();
            return (names.Where(n => n.StartsWith(StatusPrefix, StringComparison.Ordinal)).Select(n => n[StatusPrefix.Length..]).ToList(),
                names.Contains(IssueStage.AttentionLabel, StringComparer.Ordinal));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException("gh issue view returned no label list", ex);
        }
    }

    /// <summary>
    /// A reply is a courtesy: if it fails, the move (or refusal) stands and is reported. A reply
    /// never starts with a command, so the factory's own comments can't be read as one.
    /// </summary>
    private async Task<bool> ReplyAsync(CommandRequest request, string text, CancellationToken cancellationToken)
    {
        // a decision made in the panel: one comment that says so, with the command and its reason (ADR-054)
        if (request.Via is CommandVia.Panel or CommandVia.MvpDefault && CommandParser.Parse(request.Body).Command is { } command)
        {
            text = PanelDecision.Comment(command, request.Reason, text, mvpDefault: request.Via == CommandVia.MvpDefault);
        }

        var result = await gh.RunAsync(request.Repo, ["issue", "comment", Number(request), "--repo", request.Repo, "--body-file", "-"], text, cancellationToken);
        return result.ExitCode == 0;
    }

    private static string Who(CommandRequest request) => request.Via switch
    {
        CommandVia.Panel => "the factory panel",
        CommandVia.MvpDefault => "the factory (MVP default)",
        _ => request.Author,
    };

    private static string Number(CommandRequest request) => request.Issue.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
