using System.Text.Json;
using System.Text.Json.Nodes;

namespace Factory.Core.Stages;

/// <summary>
/// A stage's question to Daniel as its move to needs-human records it (ADR-174): the options of its
/// <c>escalation</c>, so the panel can offer each as a button. The model's words: masked, one line, cut.
/// </summary>
public sealed record HumanQuestion
{
    /// <summary>escalation.schema.json's limit for a question, and event.schema.json's.</summary>
    public const int TextMax = 300;

    /// <summary>escalation.schema.json's limit for an option, and event.schema.json's.</summary>
    public const int OptionMax = 200;

    /// <summary>The most options a question has.</summary>
    public const int OptionsMax = 4;

    public required string Text { get; init; }

    /// <summary>The options in the order the stage's comment numbers them: <c>/pick 1</c> is the first.</summary>
    public required IReadOnlyList<string> Options { get; init; }

    /// <summary>The recommended option, counted from 1; null when the stage named none of them.</summary>
    public int? Recommended { get; init; }

    /// <summary>
    /// The question of a stage's output, or null: it has no escalation, its options can't all be shown (a dropped
    /// one would shift the numbers), or the model reported an injection, which Daniel should read on the issue.
    /// </summary>
    public static HumanQuestion? From(JsonObject? output)
    {
        if (output?["escalation"] is not JsonObject escalation
            || (output["injection_suspected"] is JsonValue flag && flag.TryGetValue<bool>(out var suspected) && suspected)
            || Clean(escalation["question"], TextMax) is not { } text
            || escalation["options"] is not JsonArray { Count: >= 1 and <= OptionsMax } items)
        {
            return null;
        }

        var options = items.Select(o => Clean(o, OptionMax)).OfType<string>().ToList();
        if (options.Count != items.Count)
        {
            return null;
        }

        return new HumanQuestion
        {
            Text = text,
            Options = options,
            Recommended = escalation["recommended"] is JsonValue r && r.TryGetValue<int>(out var n) && n >= 1 && n <= options.Count ? n : null,
        };
    }

    /// <summary>The question an event recorded; null when it has none or it can't be read.</summary>
    public static HumanQuestion? Read(JsonObject? e)
    {
        try
        {
            return e?["question"] is JsonObject question ? question.Deserialize<HumanQuestion>(EventLog.Json) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Clean(JsonNode? node, int max) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? HumanBrief.Clean(s.Trim(), max) : null;
}
