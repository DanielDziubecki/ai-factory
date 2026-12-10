using System.Text.Json;
using System.Text.Json.Serialization;

namespace Factory.Core.Stages;

/// <summary>One line of events.jsonl (factory/schemas/event.schema.json).</summary>
public sealed record StageEvent
{
    public required DateTimeOffset Ts { get; init; }
    public required string Repo { get; init; }
    public required int Issue { get; init; }
    public int? Pr { get; init; }
    public required string Stage { get; init; }
    public int? Attempt { get; init; }
    public required string Actor { get; init; }
    public string? Family { get; init; }
    public string? Model { get; init; }
    public required string Outcome { get; init; }
    /// <summary>The status the issue left; with <see cref="ToStatus"/>, the move this event recorded.</summary>
    public string? FromStatus { get; init; }
    public string? ToStatus { get; init; }
    public long? TokensIn { get; init; }
    public long? TokensOut { get; init; }
    public double? CostUsd { get; init; }
    public long? DurationMs { get; init; }
    public string? TraceId { get; init; }
    public bool? InjectionSuspected { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// The factory's own record of what each stage did, appended on the VPS outside every sandbox,
/// so no agent can change the log that records it (ADR-006, ADR-017).
/// </summary>
public sealed class EventLog(string path)
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly Lock Writing = new();

    public string Path { get; } = path;

    public void Append(StageEvent e)
    {
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var line = JsonSerializer.Serialize(e, Json) + "\n";
        lock (Writing)
        {
            // stages that run at once (ADR-034) append from several threads; one line at a time
            File.AppendAllText(Path, line);
        }
    }
}
