using System.Globalization;
using System.Text;
using System.Text.Json;
using Factory.Core.Stages;

namespace Factory.Core.Notify;

/// <summary>
/// Pi's JSON events as lines a person can follow (`factory watch`): which run, each tool call with
/// what it acts on, how it ended, what the model says, and the tokens per turn. Everything shown
/// is model or tool output, so it is untrusted for a terminal: control characters (escape
/// sequences included) are removed, lines are cut, and secrets are masked.
/// </summary>
public static class RunView
{
    public const int Width = 160;
    public const int TextLines = 6;

    /// <summary>The lines for one JSON line of a run file; none for events not worth a line.</summary>
    public static IReadOnlyList<string> Render(string jsonLine)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonLine);
        }
        catch (JsonException)
        {
            return [];
        }

        using (doc)
        {
            var e = doc.RootElement;
            if (e.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            return Str(e, "type") switch
            {
                RunFiles.HeaderType => [Header(e)],
                "tool_execution_start" => [$"  → {Str(e, "toolName") ?? "tool"}: {Line(What(e))}"],
                "tool_execution_end" => [End(e)],
                "message_end" => Message(e),
                "agent_end" => ["  ■ the model is done"],
                _ => [],
            };
        }
    }

    private static string Header(JsonElement e)
    {
        var issue = e.TryGetProperty("issue", out var i) && i.ValueKind == JsonValueKind.Number ? $"#{i.GetInt32().ToString(CultureInfo.InvariantCulture)} " : "";
        var attempt = e.TryGetProperty("attempt", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetInt32() : 1;
        var started = DateTimeOffset.TryParse(Str(e, "ts"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts)
            ? ts.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) : "?";
        return Line($"━━ {started} {Str(e, "product")} {issue}{Str(e, "role")}, {Str(e, "model")}, attempt {attempt.ToString(CultureInfo.InvariantCulture)}"
            + (Str(e, "trace_id") is { } t ? $", trace {t}" : "")
            + (Str(e, "started_by") is { } by ? $", started by {by}" : "")
            + (Str(e, "revision") is { Length: >= 12 } rev ? $", revision {rev[..12]}" : ""));
    }

    /// <summary>What a tool call acts on: the command, the path or the pattern; else its arguments.</summary>
    private static string What(JsonElement e)
    {
        if (!e.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Object)
        {
            return "";
        }

        foreach (var key in new[] { "command", "path", "file_path", "pattern", "url" })
        {
            if (Str(args, key) is { } value)
            {
                return value;
            }
        }

        return args.GetRawText();
    }

    private static string End(JsonElement e)
    {
        var ms = e.TryGetProperty("durationMs", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt64() : 0;
        var took = ms >= 1000 ? $"{(ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)}s" : $"{ms.ToString(CultureInfo.InvariantCulture)}ms";
        var output = Text(e.TryGetProperty("result", out var r) ? r : default);
        var lines = output.Length == 0 ? 0 : output.TrimEnd('\n').Split('\n').Length;
        var failed = e.TryGetProperty("isError", out var err) && err.ValueKind == JsonValueKind.True;
        return failed
            ? Line($"    ✗ {took}: {output.Split('\n').FirstOrDefault(l => l.Trim().Length > 0) ?? "error"}")
            : $"    ✓ {took}, {lines.ToString(CultureInfo.InvariantCulture)} line(s)";
    }

    /// <summary>The assistant's words (not its tool calls, shown by the tool lines) and the turn's tokens.</summary>
    private static List<string> Message(JsonElement e)
    {
        if (!e.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object || Str(m, "role") != "assistant")
        {
            return [];
        }

        var lines = new List<string>();
        var text = Text(m).Trim();
        if (text.Length > 0)
        {
            var all = text.Split('\n').Where(l => l.Trim().Length > 0).ToList();
            lines.AddRange(all.Take(TextLines).Select(l => Line($"  “ {l}")));
            if (all.Count > TextLines)
            {
                lines.Add($"    … {(all.Count - TextLines).ToString(CultureInfo.InvariantCulture)} more line(s)");
            }
        }

        if (m.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
        {
            long N(string k) => u.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
            var cost = u.TryGetProperty("cost", out var c) && c.ValueKind == JsonValueKind.Object && c.TryGetProperty("total", out var t) && t.ValueKind == JsonValueKind.Number
                ? $", ${t.GetDouble().ToString("0.0000", CultureInfo.InvariantCulture)}" : "";
            lines.Add($"    · tokens in {(N("input") + N("cacheRead") + N("cacheWrite")).ToString(CultureInfo.InvariantCulture)}, out {N("output").ToString(CultureInfo.InvariantCulture)}{cost}"
                + (Str(m, "stopReason") is "error" or "aborted" ? $", {Str(m, "stopReason")}: {Line(Str(m, "errorMessage") ?? "")}" : ""));
        }

        return lines;
    }

    /// <summary>The text parts of a message or a tool result, joined.</summary>
    private static string Text(JsonElement holder)
    {
        if (holder.ValueKind != JsonValueKind.Object || !holder.TryGetProperty("content", out var content))
        {
            return "";
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? "";
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        var sb = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object && Str(part, "type") == "text")
            {
                sb.Append(Str(part, "text"));
            }
        }

        return sb.ToString();
    }

    /// <summary>One terminal-safe line: control characters (escape sequences too) out, secrets masked, cut.</summary>
    public static string Line(string text)
    {
        // masked before it is cut, so a secret across the cut can't leave half of itself
        var masked = SecretMasker.Mask(text.Length > 8 * Width ? text[..(8 * Width)] : text);
        var sb = new StringBuilder(Math.Min(masked.Length, Width + 1));
        foreach (var c in masked)
        {
            if (sb.Length > Width)
            {
                break;
            }

            sb.Append(char.IsControl(c) ? ' ' : c);
        }

        var line = sb.ToString().TrimEnd();
        return line.Length <= Width ? line : string.Concat(line.AsSpan(0, Width - 1), "…");
    }

    private static string? Str(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
