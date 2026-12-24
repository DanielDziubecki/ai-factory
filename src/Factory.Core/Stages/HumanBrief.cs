using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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

    /// <summary>The plan or design waits for Daniel's routine sign-off (ADR-128, ADR-159): no question was asked.</summary>
    public static string SignOff(string role) =>
        $"The {(role == "ux_designer" ? "design" : "plan")} is ready and waits for your sign-off: /approve it, /answer with what to change, or /reject it.";

    /// <summary>A loop ran out of rounds (budgets.yml loops): the factory's sentence, then the stage's brief of its last verdict.</summary>
    public static string RoundsOut(string role, string on, int round, int limit, string bound, JsonObject? output) =>
        Clean(
            $"The {Name(role)} still asks for {on.Replace('_', ' ')} after round {Num(round)} of {Num(limit)} (budgets.yml loops.{bound}), so the factory stopped the loop. "
            + (Of(output) ?? "Its last comment lists what remains: decide whether that is worth more rounds, or settle it yourself."),
            Stored);

    /// <summary>
    /// A stage ran and gave no valid output (ADR-046): what was wrong with its answer, in plain words,
    /// and that this is the model's slip rather than a question for Daniel.
    /// </summary>
    public static string NoOutput(string role, string? error = null) =>
        error?.StartsWith(StageRunner.TimedOutError, StringComparison.Ordinal) == true
        ? Clean(
            $"The {Name(role)} {error}, so the work stopped. The ticket may be too big for one run: "
            + "/answer with a narrower plan, or /answer run it again; /reject ends the ticket.",
            Stored)
        : Clean(
            (Cause(error) is { } cause
                ? $"The {Name(role)}'s answer broke its format on every attempt ({cause}), so the work stopped. "
                : $"The {Name(role)} ran but gave no answer the factory could use, so the work stopped. ")
            + "It's the model's slip, not a question for you: /answer run it again usually fixes it; /reject ends the ticket.",
            Stored);

    /// <summary>
    /// The executor's error as a person reads it: each schema violation as "field: what was wrong",
    /// the validator's container lines ("Some properties did not match") left out. Null for no error.
    /// </summary>
    public static string? Cause(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return null;
        }

        var text = Regex.Replace(error, @"^no valid output( after \d+ attempts?)?:\s*", "", RegexOptions.None, TimeSpan.FromSeconds(1));
        var parts = new List<string>();
        foreach (var clause in text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var m = Regex.Match(clause, @"^(?<path>/[^:\s]*|)\s*:\s*(?<kw>\w+)\s*:\s*(?<msg>.*)$", RegexOptions.None, TimeSpan.FromSeconds(1));
            if (!m.Success)
            {
                if (!clause.StartsWith("failing indexes", StringComparison.Ordinal))
                {
                    parts.Add(clause);
                }

                continue;
            }

            var field = Field(m.Groups["path"].Value);
            var msg = m.Groups["msg"].Value;
            var said = m.Groups["kw"].Value switch
            {
                "properties" or "items" or "anyOf" or "oneOf" or "allOf" => null,
                "required" => $"{field} lacked {string.Join(", ", Regex.Matches(msg, "\"([^\"]+)\"", RegexOptions.None, TimeSpan.FromSeconds(1)).Select(x => x.Groups[1].Value))}",
                "maxLength" when Regex.Match(msg, @"at most (\d+)", RegexOptions.None, TimeSpan.FromSeconds(1)) is { Success: true } n => $"{field} was over {n.Groups[1].Value} characters",
                "maxItems" when Regex.Match(msg, @"at most (\d+)", RegexOptions.None, TimeSpan.FromSeconds(1)) is { Success: true } n => $"{field} had more than {n.Groups[1].Value} items",
                "type" when Regex.Match(msg, @"is ""(\w+)"" but should be ""(\w+)""", RegexOptions.None, TimeSpan.FromSeconds(1)) is { Success: true } t => $"{field} was {An(t.Groups[1].Value)}, not {An(t.Groups[2].Value)}",
                "enum" => $"{field} had a value outside its list",
                "additionalProperties" => $"{field} had a field the format doesn't allow",
                var kw => $"{field}: {kw} ({msg})",
            };
            if (said is not null && !parts.Contains(said, StringComparer.Ordinal))
            {
                parts.Add(said);
            }
        }

        return parts.Count == 0 ? null : Clean(string.Join("; ", parts), ReasonMax);
    }

    private static string An(string word) => ("aeiou".Contains(char.ToLowerInvariant(word[0]), StringComparison.Ordinal) ? "an " : "a ") + word;

    /// <summary>A JSON pointer as a field name: /open_questions/0/recommended → open_questions[0].recommended.</summary>
    private static string Field(string pointer) =>
        pointer.Length == 0 ? "the answer"
            : Regex.Replace(pointer.TrimStart('/'), @"/(\d+)(?=/|$)", "[$1]", RegexOptions.None, TimeSpan.FromSeconds(1)).Replace('/', '.');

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

    /// <summary>A production deploy failed and rolling it back failed too (ADR-062): production may run broken code.</summary>
    public static string RollbackFailed(string sha, string reason) =>
        Clean($"The deploy of {sha} failed in production and rolling it back failed too ({Clean(reason, ReasonMax)}), so production may be down or run broken code. "
            + "Fix production in Railway (redeploy the last good deployment), then /approve to let the next deploy take this issue again, or /reject.", Stored);

    /// <summary>
    /// What a critic or reviewer found, on one line (ADR-103): the count of findings per severity, then the
    /// most severe one's text. Every list of objects with a `severity` in the output counts. null: nothing found.
    /// Model text: masked, cut, and shown by the judge as data, never as instructions.
    /// </summary>
    public static string? Findings(JsonObject? output)
    {
        if (output is null)
        {
            return null;
        }

        var findings = output.Select(p => p.Value).OfType<JsonArray>().SelectMany(a => a.OfType<JsonObject>())
            .Where(o => o["severity"] is JsonValue).ToList();
        if (findings.Count == 0)
        {
            return null;
        }

        string[] order = ["blocker", "major", "minor", "nit"];
        static string Severity(JsonObject o) => o["severity"]!.ToString();
        var counts = findings.GroupBy(Severity).OrderBy(g => Array.IndexOf(order, g.Key) is var i and >= 0 ? i : order.Length)
            .Select(g => $"{g.Count().ToString(CultureInfo.InvariantCulture)} {g.Key}");
        var top = findings.OrderBy(o => Array.IndexOf(order, Severity(o)) is var i and >= 0 ? i : order.Length).First();
        var text = (top["issue"] ?? top["finding"])?.ToString();
        return Clean(string.Join(", ", counts) + (string.IsNullOrWhiteSpace(text) ? "" : $"; {Severity(top)}: {text}"), 300);
    }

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
