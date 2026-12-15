using System.Globalization;
using System.Text.Json;

namespace Factory.Core.Ui;

/// <summary>A stage the running tick has under way: its issue, role and when it started.</summary>
public sealed record RunningStage(int Issue, string Role, DateTimeOffset Since);

/// <summary>
/// How `factory ui` and the tick talk (ADR-043): files in one directory of the factory's state, so
/// the page never runs a stage itself and the tick keeps its lock, limits and order.
/// <list type="bullet">
/// <item><c>paused</c>: while it exists the tick starts nothing new; the stages that run finish.</item>
/// <item><c>stop-N</c>: the tick stops the stage it runs on issue N, and records that it did.</item>
/// <item><c>running.json</c>: the stages the tick runs now, written by the tick each round.</item>
/// </list>
/// </summary>
public sealed class FactoryControl(string directory)
{
    private const string PausedFile = "paused";
    private const string StopPrefix = "stop-";
    private const string RunningFile = "running.json";

    public string Directory { get; } = directory;

    public bool Paused => File.Exists(Path.Combine(Directory, PausedFile));

    public void Pause()
    {
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllText(Path.Combine(Directory, PausedFile), "");
    }

    public void Resume()
    {
        if (Paused)
        {
            File.Delete(Path.Combine(Directory, PausedFile));
        }
    }

    public void RequestStop(int issue)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(issue);
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllText(Path.Combine(Directory, StopPrefix + issue.ToString(CultureInfo.InvariantCulture)), "");
    }

    /// <summary>The issues a stop was asked for; each request is gone once read.</summary>
    public IReadOnlyList<int> TakeStops()
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            return [];
        }

        var stops = new List<int>();
        foreach (var path in System.IO.Directory.GetFiles(Directory, StopPrefix + "*"))
        {
            var name = Path.GetFileName(path)[StopPrefix.Length..];
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                continue;
            }

            if (int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var issue) && issue > 0)
            {
                stops.Add(issue);
            }
        }

        return [.. stops.Distinct().Order()];
    }

    /// <summary>Written by the tick each round; an empty list once nothing runs.</summary>
    public void WriteRunning(IEnumerable<RunningStage> running)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var path = Path.Combine(Directory, RunningFile);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(running.Select(r => new Dictionary<string, object>
        {
            ["issue"] = r.Issue,
            ["role"] = r.Role,
            ["since"] = r.Since.ToString("O", CultureInfo.InvariantCulture),
        })));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>What the tick last wrote; nothing when the file is missing or broken.</summary>
    public IReadOnlyList<RunningStage> ReadRunning()
    {
        var path = Path.Combine(Directory, RunningFile);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return [.. doc.RootElement.EnumerateArray().Select(e => new RunningStage(
                e.GetProperty("issue").GetInt32(),
                e.GetProperty("role").GetString() ?? "",
                DateTimeOffset.Parse(e.GetProperty("since").GetString() ?? "", CultureInfo.InvariantCulture)))];
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return [];
        }
    }
}
