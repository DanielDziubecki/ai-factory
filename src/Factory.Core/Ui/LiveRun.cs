using System.Globalization;
using System.Text.Json;
using Factory.Core.Notify;
using Factory.Core.Stages;

namespace Factory.Core.Ui;

/// <summary>
/// One model run as `factory ui` shows it (ADR-043): from the run file `factory watch` follows
/// (src/Factory.Core/Stages/RunFiles), which issue and role, since when, the last tool it called,
/// the tokens and cost so far, and the last lines as <see cref="RunView"/> renders them. Never the
/// prompt: only what RunView shows, which is masked and free of control characters.
/// </summary>
public sealed record LiveRun
{
    public const int Lines = 30;

    private static readonly string[] WhatKeys = ["command", "path", "file_path", "pattern", "url"];

    /// <summary>The product the run is for, from its header; "" for a run file that names none.</summary>
    public string Product { get; init; } = "";
    public int? Issue { get; init; }
    public string Role { get; init; } = "";
    public string Model { get; init; } = "";
    public int Attempt { get; init; } = 1;
    public DateTimeOffset? Started { get; init; }
    public string? TraceId { get; init; }
    public string? LastTool { get; init; }
    public long TokensIn { get; init; }
    public long TokensOut { get; init; }
    public double CostUsd { get; init; }

    /// <summary>The model said it is done (Pi's <c>agent_end</c>); the stage may still check its work.</summary>
    public bool Ended { get; init; }

    public DateTimeOffset LastWrite { get; init; }
    public IReadOnlyList<string> Tail { get; init; } = [];

    /// <summary>The run in <paramref name="jsonLines"/>, a run file's text; lines that aren't JSON are skipped.</summary>
    public static LiveRun Parse(IEnumerable<string> jsonLines, DateTimeOffset lastWrite)
    {
        ArgumentNullException.ThrowIfNull(jsonLines);
        var run = new LiveRun { LastWrite = lastWrite };
        var tail = new Queue<string>();
        foreach (var line in jsonLines)
        {
            foreach (var shown in RunView.Render(line))
            {
                tail.Enqueue(shown);
                if (tail.Count > Lines)
                {
                    tail.Dequeue();
                }
            }

            run = Apply(run, line);
        }

        return run with { Tail = [.. tail] };
    }

    /// <summary>Reads a run file that Pi may still be writing; null when it can't be read.</summary>
    public static LiveRun? Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = reader.ReadToEnd().Split('\n');
            // the last line may be half written: it fails to parse and is skipped
            return Parse(lines, new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static LiveRun Apply(LiveRun run, string line)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return run;
        }

        using (doc)
        {
            var e = doc.RootElement;
            if (e.ValueKind != JsonValueKind.Object)
            {
                return run;
            }

            switch (Str(e, "type"))
            {
                case RunFiles.HeaderType:
                    return run with
                    {
                        Product = Str(e, "product") is { } p && ProductRegistration.IsValidName(p) ? p : "",
                        Issue = e.TryGetProperty("issue", out var i) && i.ValueKind == JsonValueKind.Number ? i.GetInt32() : null,
                        Role = RunView.Line(Str(e, "role") ?? ""),
                        Model = RunView.Line(Str(e, "model") ?? ""),
                        Attempt = e.TryGetProperty("attempt", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetInt32() : 1,
                        Started = DateTimeOffset.TryParse(Str(e, "ts"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts) ? ts : null,
                        TraceId = Str(e, "trace_id") is { } t ? RunView.Line(t) : null,
                    };
                case "tool_execution_start":
                    var tool = Str(e, "toolName") ?? "tool";
                    var what = e.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object
                        ? WhatKeys.Select(k => Str(args, k)).FirstOrDefault(v => v is not null)
                        : null;
                    return run with { LastTool = RunView.Line(what is null ? tool : $"{tool}: {what}") };
                case "message_end" when e.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.Object
                                        && Str(m, "role") == "assistant" && m.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object:
                    long N(string k) => u.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
                    var cost = u.TryGetProperty("cost", out var c) && c.ValueKind == JsonValueKind.Object
                        && c.TryGetProperty("total", out var total) && total.ValueKind == JsonValueKind.Number ? total.GetDouble() : 0;
                    return run with
                    {
                        TokensIn = run.TokensIn + N("input") + N("cacheRead") + N("cacheWrite"),
                        TokensOut = run.TokensOut + N("output"),
                        CostUsd = run.CostUsd + cost,
                    };
                case "agent_end" or "agent_settled":
                    return run with { Ended = true };
                default:
                    return run;
            }
        }
    }

    private static string? Str(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
