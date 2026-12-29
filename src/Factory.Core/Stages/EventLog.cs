using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Factory.Core.Stages;

/// <summary>One line of events.jsonl (factory/schemas/event.schema.json).</summary>
public sealed record StageEvent
{
    /// <summary>The event's own id, made with the record (ADR-041): the same record appended twice is one line.</summary>
    public string Id { get; init; } = NewId();

    /// <summary>The job the event belongs to: every event of one stage run shares it (gate, run, move, crash; ADR-041).</summary>
    public string? JobId { get; init; }

    /// <summary>Who started the work: <see cref="EventLog.ByTick"/>, <see cref="EventLog.ByHuman"/> or <see cref="EventLog.ByCommand"/> (ADR-041).</summary>
    public string? StartedBy { get; init; }

    public required DateTimeOffset Ts { get; init; }
    public required string Repo { get; init; }
    public required int Issue { get; init; }
    public int? Pr { get; init; }
    public required string Stage { get; init; }
    public int? Attempt { get; init; }
    public required string Actor { get; init; }
    public string? Family { get; init; }

    /// <summary>The provider whose usage limit sent the run to the fallback in <see cref="Family"/> (ADR-085): a judge of the same family as the author.</summary>
    public string? FallbackFrom { get; init; }

    /// <summary>When the limits the run met reset, by provider family, for those that said (ADR-152).</summary>
    public IReadOnlyDictionary<string, DateTimeOffset>? LimitResets { get; init; }
    public string? Model { get; init; }
    public required string Outcome { get; init; }
    /// <summary>The status the issue left; with <see cref="ToStatus"/>, the move this event recorded.</summary>
    public string? FromStatus { get; init; }
    public string? ToStatus { get; init; }
    public long? TokensIn { get; init; }
    public long? TokensOut { get; init; }
    public double? CostUsd { get; init; }

    /// <summary>The run's use of <see cref="Family"/> in weighted tokens (ADR-139, <see cref="PiUsage.Load"/>): what pools pick by. Events before ADR-139 have none, and their token counts are too low.</summary>
    public double? Load { get; init; }
    public long? DurationMs { get; init; }
    public string? TraceId { get; init; }
    public bool? InjectionSuspected { get; init; }
    public string? Error { get; init; }

    /// <summary>The PR's head commit: the one a review approved, or the merge gate judged (ADR-035).</summary>
    public string? HeadSha { get; init; }

    /// <summary>The deterministic risk tier the merge gate computed.</summary>
    public string? RiskTier { get; init; }

    /// <summary>Why the merge gate decided as it did, or why the tick let an issue wait, in the factory's words (never PR text).</summary>
    public string? Reason { get; init; }

    /// <summary>On a move to needs-human: why the work stopped and what Daniel decides (ADR-052, <see cref="HumanBrief"/>).</summary>
    public string? Summary { get; init; }

    /// <summary>On a move to needs-human by a stage's own question: its options, for the panel's buttons (ADR-174).</summary>
    public HumanQuestion? Question { get; init; }

    /// <summary>On an approval: what the PR means for whoever merges it, in the reviewer's words (ADR-141).</summary>
    public ReviewCard? Card { get; init; }

    /// <summary>On a hold: the PR's changed lines by kind, counted by code (ADR-141).</summary>
    public PrSize? PrSize { get; init; }

    /// <summary>Jev's answer to the merge gate's questions, for the daily summary (ADR-013).</summary>
    public JevMergeRecord? Jev { get; init; }

    /// <summary>What the deploy step did with the commit in <see cref="HeadSha"/> (ADR-062).</summary>
    public Deploy.DeployRecord? Deploy { get; init; }

    /// <summary>The run's Revision: one sha256 over everything that shaped the model's run (ADR-041, <see cref="Stages.Revision"/>).</summary>
    public string? Revision { get; init; }

    /// <summary>The factory's git HEAD when the run started (ADR-041).</summary>
    public string? FactorySha { get; init; }

    /// <summary>What `pi --version` printed in the product's sandbox (ADR-041).</summary>
    public string? PiVersion { get; init; }

    /// <summary>The schema errors of the run's first rejected answer, when it had one (ADR-132): what the judge counts.</summary>
    public string? Rejected { get; init; }

    /// <summary>A new id: a version 7 GUID, so ids sort by the time they were made.</summary>
    public static string NewId() => Guid.CreateVersion7().ToString("D");
}

/// <summary>
/// The factory's own record of what each stage did, appended on the VPS outside every sandbox,
/// so no agent can change the log that records it (ADR-006, ADR-017). A log made with
/// <see cref="For"/> writes for one job: each event it appends carries the job's id and who started
/// it (ADR-041).
/// </summary>
public sealed class EventLog(string path)
{
    /// <summary>Started by the tick (cron, or a tick a command woke; ADR-041).</summary>
    public const string ByTick = "tick";

    /// <summary>Started by a human by hand (`factory stage …`).</summary>
    public const string ByHuman = "human";

    /// <summary>Started by a human's comment command (factory-commands.yml, `factory command`).</summary>
    public const string ByCommand = "command";

    /// <summary>Started from `factory ui`: a decision applied from its issue chat, or a chat turn (ADR-054).</summary>
    public const string ByUi = "ui";

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly Lock Writing = new();

    public string Path { get; } = path;

    /// <summary>The job this log writes for: stamped on every event that names none.</summary>
    public string? JobId { get; private init; }

    /// <summary>Who started the work this log writes for: stamped on every event that names no one.</summary>
    public string? StartedBy { get; private init; }

    /// <summary>The same file, written for one job; a null keeps this log's value.</summary>
    public EventLog For(string? jobId, string? startedBy) => new(Path) { JobId = jobId ?? JobId, StartedBy = startedBy ?? StartedBy };

    /// <summary>A new job id: a version 7 GUID, so ids sort by the time they were made.</summary>
    public static string NewJobId() => Guid.CreateVersion7().ToString("D");

    /// <summary>The job id given (a GUID, as the tick passes it), or a new one when none is.</summary>
    public static string Job(string? given) =>
        given is null ? NewJobId()
        : Guid.TryParseExact(given, "D", out var id) ? id.ToString("D")
        : throw new ArgumentException($"--job must be a job id (a GUID), not '{given}'");

    /// <summary>Who started the work, checked: one of tick, human or command; <paramref name="fallback"/> when none is given.</summary>
    public static string Starter(string? given, string fallback) =>
        given is null ? fallback
        : given is ByTick or ByHuman or ByCommand ? given
        : throw new ArgumentException($"--started-by must be {ByTick}, {ByHuman} or {ByCommand}, not '{given}'");

    /// <summary>
    /// Appends the event, stamped with this log's job and starter. False when an event with its id is
    /// already in the log: an event written twice (a retried append) stays one line (ADR-041).
    /// </summary>
    public bool Append(StageEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var stamped = e with { JobId = e.JobId ?? JobId, StartedBy = e.StartedBy ?? StartedBy };
        var line = JsonSerializer.Serialize(stamped, Json) + "\n";
        lock (Writing)
        {
            // stages that run at once (ADR-034) append from several threads; one line at a time
            if (Contains(stamped.Id))
            {
                return false;
            }

            File.AppendAllText(Path, line);
            return true;
        }
    }

    /// <summary>True when a line of the log is the event with this id.</summary>
    public bool Contains(string id)
    {
        if (!File.Exists(Path))
        {
            return false;
        }

        // a cheap text test first, confirmed by reading the line: the text inside another field never counts
        var needle = "\"id\":" + JsonSerializer.Serialize(id);
        foreach (var line in File.ReadLines(Path))
        {
            if (!line.Contains(needle, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                if (JsonNode.Parse(line) is JsonObject o && o["id"]?.ToString() == id)
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                // a broken line holds no event
            }
        }

        return false;
    }
}

/// <summary>What Jev answered the merge gate: its label after the thresholds, and the numbers behind it.</summary>
public sealed record JevMergeRecord
{
    public required string Model { get; init; }
    public required string Label { get; init; }
    public string? Choice { get; init; }
    public double? PNoAttention { get; init; }

    /// <summary>Jev's probability that Daniel must look (ADR-055): a merge needs it at most <c>needs_human_max</c>.</summary>
    public double? PNeedsHuman { get; init; }
    public double? Confidence { get; init; }
    public double? WeakensBrake { get; init; }
}
