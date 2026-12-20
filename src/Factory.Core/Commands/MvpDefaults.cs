using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Core.Stages;

namespace Factory.Core.Commands;

/// <summary>
/// ADR-112: in an MVP, a stage's escalation that its author marked <c>non_critical</c> doesn't wait for
/// Daniel. Right after the escalation, the executor takes the recommended option with a <c>/pick</c> by
/// <c>system</c> through <see cref="CommandHandler"/>, so the move and its checks are the ones Daniel's own
/// command would get. Never when the model reported an injection, never past
/// <see cref="MaxSinceHuman"/> defaults since Daniel's last word, and never for a production product.
/// </summary>
public static class MvpDefaults
{
    /// <summary>The most defaults on one issue since a human last answered: a stage that keeps asking reaches Daniel.</summary>
    public const int MaxSinceHuman = 2;

    /// <summary>The option the factory may take, or null: a non-critical escalation with a recommended option in range and no injection reported.</summary>
    public static int? Pick(JsonObject? output)
    {
        if (output?["escalation"] is not JsonObject escalation
            || (output["injection_suspected"] is JsonValue flag && flag.TryGetValue<bool>(out var suspected) && suspected)
            || !StageRunner.IsNonCritical(escalation)
            || escalation["recommended"] is not JsonValue r || !r.TryGetValue<int>(out var pick))
        {
            return null;
        }

        var options = (escalation["options"] as JsonArray)?.Count ?? 0;
        return pick >= 1 && pick <= options ? pick : null;
    }

    /// <summary>
    /// Whether another default is allowed on the issue: fewer than <see cref="MaxSinceHuman"/> since the
    /// last command by someone other than the factory.
    /// </summary>
    public static bool Allowed(IEnumerable<JsonObject> events, string repo, int issue)
    {
        ArgumentNullException.ThrowIfNull(events);
        var defaults = 0;
        foreach (var e in events)
        {
            if (e["repo"]?.ToString() != repo || e["issue"] is not JsonValue n || !n.TryGetValue<int>(out var number) || number != issue
                || e["stage"]?.ToString() != "command")
            {
                continue;
            }

            defaults = e["reason"]?.ToString() == CommandHandler.MvpDefaultReason ? defaults + 1 : 0;
        }

        return defaults < MaxSinceHuman;
    }

    /// <summary>The short reason the decision comment carries: the question and the option taken.</summary>
    public static string Reason(JsonObject output, int pick)
    {
        ArgumentNullException.ThrowIfNull(output);
        var escalation = output["escalation"] as JsonObject;
        var question = escalation?["question"]?.ToString() ?? "";
        var option = (escalation?["options"] as JsonArray)?[pick - 1]?.ToString() ?? "";
        return $"Option {pick.ToString(CultureInfo.InvariantCulture)}, the recommended one: {option} (the question: {question})";
    }

    /// <summary>The request the executor sends right after the escalation.</summary>
    public static CommandRequest Request(string repo, int issue, JsonObject output, int pick) =>
        new(repo, issue, Transitions.TransitionRules.SystemActor, "/pick " + pick.ToString(CultureInfo.InvariantCulture), CommandVia.MvpDefault, Reason(output, pick));
}
