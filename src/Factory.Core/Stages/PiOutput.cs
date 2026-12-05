using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Factory.Core.Stages;

/// <summary>
/// What a `pi -p --mode json` run produced: the last assistant message's text, its model and
/// provider, token counts and Pi's own cost estimate. Pi writes one JSON event per line; the
/// answer is the last message_end whose message has role "assistant". When the provider fails,
/// Pi still exits 0: the message ends with stopReason "error" or "aborted" and an errorMessage,
/// usually with no text and zero tokens.
/// </summary>
public sealed record PiOutput(string Text, string? Model, string? Provider, string? StopReason, long? InputTokens, long? OutputTokens, double? CostUsd, string? ErrorMessage = null)
{
    /// <summary>The provider failed: no answer to check, and asking again won't fix it.</summary>
    public bool ProviderFailed => StopReason is "error" or "aborted";

    public static PiOutput Parse(string stdout)
    {
        PiOutput? last = null;
        foreach (var line in stdout.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using var doc = TryParse(line);
            if (doc is null)
            {
                continue;
            }

            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var type) || type.GetString() != "message_end"
                || !root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
                || Str(message, "role") != "assistant")
            {
                continue;
            }

            var text = new StringBuilder();
            if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.Object && Str(part, "type") == "text")
                    {
                        text.Append(Str(part, "text"));
                    }
                }
            }

            long? input = null, output = null;
            double? cost = null;
            if (message.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                input = Long(usage, "input");
                output = Long(usage, "output");
                if (usage.TryGetProperty("cost", out var c) && c.ValueKind == JsonValueKind.Object
                    && c.TryGetProperty("total", out var total) && total.ValueKind == JsonValueKind.Number)
                {
                    cost = total.GetDouble();
                }
            }

            last = new PiOutput(text.ToString(), Str(message, "model"), Str(message, "provider"), Str(message, "stopReason"), input, output, cost, Str(message, "errorMessage"));
        }

        return last ?? throw new FormatException("Pi's output has no assistant message");
    }

    private static JsonDocument? TryParse(string line)
    {
        try
        {
            return JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Long(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Provider}/{Model} in={InputTokens} out={OutputTokens}");
}
