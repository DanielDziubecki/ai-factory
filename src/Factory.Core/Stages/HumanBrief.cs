using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Core.Notify;

namespace Factory.Core.Stages;

/// <summary>
/// Why an issue stopped for Daniel and what Daniel has to decide, in two or three sentences (ADR-052).
/// A stage that sends the work to a human writes its own <c>brief</c> in its structured output;
/// where no model answered (no valid output, the budget or the injection gate stopped it, the
/// factory's checks failed) the sentence is the factory's own, from code. The move to needs-human
/// records it in the event's <c>summary</c>, which the page shows above the commands. A brief is
/// model text: masked, on one line, cut, and never more than text on the page.
/// </summary>
public static class HumanBrief
{
    /// <summary>The schemas' maxLength for <c>brief</c>.</summary>
    public const int Max = 300;

    /// <summary>event.schema.json's maxLength for <c>summary</c>: a brief with the factory's sentence before it.</summary>
    public const int Stored = 500;

    /// <summary>How much of a check's or the merge gate's reason a sentence quotes.</summary>
    public const int ReasonMax = 160;

    /// <summary>
    /// The output's own brief; for an output without one (made before ADR-052, or a model that left
    /// it out where the schema doesn't ask for it), its escalation's question. Null when it has neither.
    /// </summary>
    public static string? Of(JsonObject? output)
    {
        if (output is null)
        {
            return null;
        }

        if (Text(output["brief"]) is { } brief)
        {
            return Clean(brief, Max);
        }

        var question = output["escalation"] is JsonObject e ? Text(e["question"])
            : output["open_questions"] is JsonArray { Count: > 0 } q && q[0] is JsonObject first ? Text(first["question"])
            : null;
        return question is null ? null : Clean("It asks: " + question, Max);
    }

    /// <summary>A stage asked a human (escalate, or a spec's open questions).</summary>
    public static string Escalated(string role, JsonObject? output) =>
        Of(output) ?? $"The {Name(role)} asked a question it can't settle alone. It is in the {Name(role)}'s last comment on the issue: answer it there.";

    /// <summary>A loop ran out of rounds (budgets.yml loops): the factory's sentence, then the stage's brief of its last verdict.</summary>
    public static string RoundsOut(string role, string on, int round, int limit, string bound, JsonObject? output) =>
        Clean(
            $"The {Name(role)} still asks for {on.Replace('_', ' ')} after round {Num(round)} of {Num(limit)} (budgets.yml loops.{bound}), so the factory stopped the loop. "
            + (Of(output) ?? "Its last comment lists what remains: decide whether that is worth more rounds, or settle it yourself."),
            Stored);

    /// <summary>A stage ran and gave no valid output (ADR-046).</summary>
    public static string NoOutput(string role) =>
        $"The {Name(role)} ran but gave no answer the factory could use, so the work stopped; the error is in the issue's last comment. "
        + $"Decide whether to run it again with a hint (/answer) or end the ticket (/reject).";

    /// <summary>The ticket reached budgets.yml per_ticket_usd before the stage's model ran (ADR-040).</summary>
    public static string OverBudget(string role, double spent, double limit) =>
        $"This ticket's stages cost an estimated {Usd(spent)}, which reached budgets.yml per_ticket_usd {Usd(limit)}, so the {Name(role)} didn't run. "
        + $"Decide whether it is worth another {Usd(limit)} (/answer) or should end (/reject).";

    /// <summary>The same, for a move recorded without the amounts (before ADR-052).</summary>
    public static string OverBudget(string role) =>
        $"This ticket's stages reached budgets.yml per_ticket_usd, so the {Name(role)} didn't run. "
        + "Decide whether it is worth another budget (/answer) or should end (/reject).";

    /// <summary>The injection gate stopped the stage before its model ran (ADR-024).</summary>
    public static string Injection() =>
        "The injection gate found text aimed at the factory's agents in the issue or its comments, so no model ran. "
        + "Check and edit that text, then send it back (/answer) or end it (/reject).";

    /// <summary>The developer's work failed the factory's own checks (ADR-026).</summary>
    public static string ChecksFailed(string reason) =>
        Clean($"The developer's work failed the factory's checks ({Clean(reason, ReasonMax)}), so nothing was pushed. "
            + "Decide whether to send it back to development with a hint (/answer) or end it (/reject).", Stored);

    /// <summary>The merge gate found the approved PR can't merge as it is: a failed check or a conflict (ADR-035).</summary>
    public static string CantMerge(int? pr, string? reason) =>
        Clean($"{(pr is { } n ? $"PR #{Num(n)}" : "Its PR")} was approved but can't merge as it is: {Clean(reason ?? "see the merge gate's comment", ReasonMax)}. "
            + "Send it back to development (/answer) or end it (/reject).", Stored);

    /// <summary>Untrusted text for an event or the page: secrets masked, one line without control characters, cut.</summary>
    public static string Clean(string text, int max = Stored)
    {
        ArgumentNullException.ThrowIfNull(text);
        return StatusReport.Line(SecretMasker.Mask(text.Length > 8 * max ? text[..(8 * max)] : text), max);
    }

    /// <summary>A role as a person reads it: spec_critic → spec critic.</summary>
    public static string Name(string role) => role.Replace('_', ' ');

    private static string? Text(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static string Usd(double usd) => "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}
