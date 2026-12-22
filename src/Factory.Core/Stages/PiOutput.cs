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
/// InputTokens is the whole prompt: Pi splits it into `input`, `cacheRead` and `cacheWrite`, and
/// the claude-code provider puts nearly all of it in the cache fields (the first planner run:
/// input 2). The cache parts are kept too, for the trace.
/// Each message carries the usage of its own model call only, so the counts here are the sum over
/// every assistant message of the run (ADR-139).
/// </summary>
public sealed record PiOutput(string Text, string? Model, string? Provider, string? StopReason, long? InputTokens, long? OutputTokens, double? CostUsd, string? ErrorMessage = null, long? CacheReadTokens = null, long? CacheWriteTokens = null)
{
    /// <summary>The provider failed: no answer to check, and asking again won't fix it.</summary>
    public bool ProviderFailed => StopReason is "error" or "aborted";

    /// <summary>What the run took from the provider, on one scale (ADR-139, <see cref="PiUsage.Load"/>).</summary>
    public double? Load => Usage.Load;

    public PiUsage Usage => new(InputTokens, OutputTokens, CacheReadTokens, CacheWriteTokens, CostUsd);

    /// <summary>The usage of a run that gave no answer to read, such as one killed at its timeout: what its finished messages report.</summary>
    public static PiUsage UsageOf(string stdout)
    {
        try
        {
            return Parse(stdout).Usage;
        }
        catch (FormatException)
        {
            return PiUsage.None;
        }
    }

    public static PiOutput Parse(string stdout)
    {
        PiOutput? last = null;
        var used = PiUsage.None;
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

            long? input = null, output = null, cacheRead = null, cacheWrite = null;
            double? cost = null;
            if (message.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                cacheRead = Long(usage, "cacheRead");
                cacheWrite = Long(usage, "cacheWrite");
                input = Sum(Long(usage, "input"), cacheRead, cacheWrite);
                output = Long(usage, "output");
                if (usage.TryGetProperty("cost", out var c) && c.ValueKind == JsonValueKind.Object
                    && c.TryGetProperty("total", out var total) && total.ValueKind == JsonValueKind.Number)
                {
                    cost = total.GetDouble();
                }
            }

            used = used.Plus(new PiUsage(input, output, cacheRead, cacheWrite, cost));
            last = new PiOutput(text.ToString(), Str(message, "model"), Str(message, "provider"), Str(message, "stopReason"), used.InputTokens, used.OutputTokens, used.CostUsd, Str(message, "errorMessage"), used.CacheReadTokens, used.CacheWriteTokens);
        }

        return last ?? throw new FormatException("Pi's output has no assistant message");
    }

    /// <summary>The sum of the parts Pi reported; null only if it reported none.</summary>
    private static long? Sum(params long?[] parts) =>
        parts.Any(p => p.HasValue) ? parts.Sum(p => p ?? 0) : null;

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
