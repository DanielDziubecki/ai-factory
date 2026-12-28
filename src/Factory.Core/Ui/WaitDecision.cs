using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Core.Chat;
using Factory.Core.Commands;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Core.Ui;

/// <summary>One button on a wait (ADR-174): its label, the command it sends, and the reason the decision's comment carries.</summary>
public sealed record WaitChoice(string Label, string Command, string Reason, bool Recommended = false);

/// <summary>
/// The buttons of one wait (ADR-174): the sign-off of a finished plan or design, or the options of a stage's question.
/// <see cref="Wait"/> is the id of the move that made the issue wait: a press carries it back, and a press on
/// an older wait is refused, so a page left open never approves a plan or design it didn't show.
/// </summary>
public sealed record WaitDecision(string Wait, string? Question, IReadOnlyList<WaitChoice> Choices)
{
    /// <summary>
    /// The buttons for an issue that waits in needs-human now, from its last recorded move; null when there are none.
    /// Only a decision that needs no words of Daniel's gets one, and only a command the issue takes now
    /// (<see cref="ChatCommands"/>). A move without an id (before ADR-041) can't be told from a later one, so it has none.
    /// </summary>
    public static WaitDecision? Of(TransitionRules rules, IEnumerable<JsonObject> events, string repo, int issue, PlanRecord? plan)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(events);
        var moved = events.LastOrDefault(e => e["repo"]?.ToString() == repo
            && e["issue"] is JsonValue n && n.TryGetValue<int>(out var number) && number == issue && e["to_status"] is JsonValue);
        if (moved?["to_status"]?.ToString() != TransitionRules.NeedsHuman || moved["id"]?.ToString() is not { Length: > 0 } wait)
        {
            return null;
        }

        var from = moved["from_status"]?.ToString();
        var allowed = ChatCommands.Allowed(rules, [TransitionRules.NeedsHuman], from, plan);
        var stage = moved["stage"]?.ToString();
        if (Metrics.IsRequiredApproval(from, stage, moved["outcome"]?.ToString(), moved["actor"]?.ToString()))
        {
            var what = stage == IdeaPlan.CriticRole ? "plan" : "design";
            // an idea's plan is approved from its record; without one /approve would do something else
            return allowed.Contains(CommandKind.Approve) && (what != "plan" || plan is not null)
                ? new(wait, null, [new($"Approve the {what}", "/approve", $"The {what} was approved with the panel's button.", Recommended: true)])
                : null;
        }

        if (HumanQuestion.Read(moved) is not { } question || !allowed.Contains(CommandKind.Pick))
        {
            return null;
        }

        return new(wait, question.Text, [.. question.Options.Select((option, i) =>
        {
            var number = (i + 1).ToString(CultureInfo.InvariantCulture);
            return new WaitChoice($"{number}. {option}", $"/pick {number}", $"Option {number}: {option}", Recommended: question.Recommended == i + 1);
        })]);
    }

    /// <summary>The choice a press asks for, from the wait as it is now; otherwise why it is refused.</summary>
    public static (WaitChoice? Choice, string? Refusal) Find(WaitDecision? now, string wait, string command)
    {
        if (now is null || now.Wait != wait)
        {
            return (null, "this wait is over or changed since the page showed it; look at it again");
        }

        return now.Choices.FirstOrDefault(c => c.Command == command) is { } choice ? (choice, null) : (null, "this isn't one of the wait's choices");
    }
}
