using System.Text.Json;
using Factory.Core.GitHub;
using Factory.Core.Notify;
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

/// <summary>A comment on an issue: who wrote it and what it says (untrusted).</summary>
public sealed record CommandRequest(string Repo, int Issue, string Author, string Body);

public sealed record CommandDecision(CommandStatus Status, string? Command, string? From, string? To, string Reason);

/// <summary>
/// Applies a human's comment command to an issue, as the factory (ADR-022). The order is the
/// safety: the author against FACTORY_HUMANS, the command's form, the issue's one status label
/// read from GitHub, the escalation's origin from the factory's own event log, the move against
/// transitions.yml. Only then the label moves and the event is appended. Nobody else gets a
/// reply, so a stranger's comments cost one parse and nothing more.
/// </summary>
public sealed class CommandHandler(TransitionRules rules, IReadOnlySet<string> humans, EventLog events, IGh gh, TimeProvider? clock = null)
{
    private const string StatusPrefix = "status:";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<CommandDecision> HandleAsync(CommandRequest request, bool apply, CancellationToken cancellationToken)
    {
        var parsed = CommandParser.Parse(request.Body);
        if (parsed.Command is null && parsed.Error is null)
        {
            return new(CommandStatus.Ignored, null, null, null, "not a command");
        }

        if (!humans.Contains(request.Author))
        {
            return new(CommandStatus.Ignored, null, null, null, "the author is not in FACTORY_HUMANS");
        }

        if (parsed.Command is not { } command)
        {
            return await RejectAsync(request, null, null, parsed.Error!, apply, cancellationToken);
        }

        var statuses = await StatusLabelsAsync(request, cancellationToken);
        if (statuses.Count != 1)
        {
            return await RejectAsync(request, command, null,
                $"the issue has {statuses.Count} status labels; a command needs exactly one", apply, cancellationToken);
        }

        var from = statuses[0];
        if (from != TransitionRules.NeedsHuman)
        {
            return await RejectAsync(request, command, null,
                $"the issue isn't waiting for a human (status:{TransitionRules.NeedsHuman})", apply, cancellationToken);
        }

        var origin = new EventReader(events.Path).OriginOf(request.Repo, request.Issue);
        var target = rules.Resolve(from, TransitionRules.HumanActor, command.On, origin);
        if (target.To is not { } to)
        {
            return await RejectAsync(request, command, from, target.Reason, apply, cancellationToken);
        }

        if (!apply)
        {
            return new(CommandStatus.Accepted, command.Name, from, to, target.Reason);
        }

        var edit = await gh.RunAsync(request.Repo,
            ["issue", "edit", Number(request), "--repo", request.Repo, "--remove-label", StatusPrefix + from, "--add-label", StatusPrefix + to],
            null, cancellationToken);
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
        });

        var replied = await ReplyAsync(request, $"Applied {command.Name} from {request.Author}: status:{from} → status:{to}.", cancellationToken);
        return new(CommandStatus.Applied, command.Name, from, to, target.Reason + (replied ? "" : " (the reply wasn't posted)"));
    }

    private async Task<CommandDecision> RejectAsync(CommandRequest request, HumanCommand? command, string? from, string reason, bool apply, CancellationToken cancellationToken)
    {
        if (apply)
        {
            await ReplyAsync(request, $"Not applied{(command is null ? "" : " " + command.Name)}: {reason}. Nothing changed.", cancellationToken);
        }

        return new(CommandStatus.Rejected, command?.Name, from, null, reason);
    }

    /// <summary>The issue's bare status names, read from GitHub now rather than from the event payload.</summary>
    private async Task<List<string>> StatusLabelsAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        var view = await gh.RunAsync(request.Repo, ["issue", "view", Number(request), "--repo", request.Repo, "--json", "labels"], null, cancellationToken);
        if (view.ExitCode != 0)
        {
            throw new InvalidOperationException($"gh issue view failed: {SecretMasker.Mask(view.Stderr.Trim())}");
        }

        try
        {
            using var doc = JsonDocument.Parse(view.Stdout);
            return doc.RootElement.GetProperty("labels").EnumerateArray()
                .Select(l => l.GetProperty("name").GetString() ?? "")
                .Where(n => n.StartsWith(StatusPrefix, StringComparison.Ordinal))
                .Select(n => n[StatusPrefix.Length..])
                .ToList();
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
        var result = await gh.RunAsync(request.Repo, ["issue", "comment", Number(request), "--repo", request.Repo, "--body-file", "-"], text, cancellationToken);
        return result.ExitCode == 0;
    }

    private static string Number(CommandRequest request) => request.Issue.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
