using System.Globalization;
using System.Text.Json.Nodes;

namespace Factory.Core.Stages;

/// <summary>
/// Which run this is, for its record (ADR-041): its job, who started it, its Revision, the
/// factory's commit and Pi's version. The event, the trace and the run file all carry it.
/// </summary>
public sealed record RunRecord(string? JobId, string? StartedBy, string? Revision, string? FactorySha, string? PiVersion)
{
    /// <summary>The provider whose usage limit sent this run to its fallback (ADR-085); null when it ran as configured.</summary>
    public string? FallbackFrom { get; init; }

    /// <summary>The models.yml provider the run went on with after <see cref="FallbackFrom"/>'s limit (ADR-100).</summary>
    public string? FallbackTo { get; init; }

    /// <summary>When the limits this run met reset, by provider family, for those that said (ADR-152); null when none did.</summary>
    public IReadOnlyDictionary<string, DateTimeOffset>? LimitResets { get; init; }

    /// <summary>The schema errors of the first answer this run rejected (ADR-132); null when none was.</summary>
    public string? Rejected { get; init; }

    /// <summary>What every model call of the run used so far, rejected answers and failed attempts included (ADR-139).</summary>
    public PiUsage Used { get; init; } = PiUsage.None;

    /// <summary>The part of the load spent on the providers the run left at their limit: it isn't the last provider's (ADR-139).</summary>
    public double LoadElsewhere { get; init; }

    public RunRecord WithReset(string family, DateTimeOffset until) =>
        this with { LimitResets = new Dictionary<string, DateTimeOffset>(LimitResets ?? new Dictionary<string, DateTimeOffset>(), StringComparer.Ordinal) { [family] = until } };

    public RunRecord Using(PiUsage usage) => this with { Used = Used.Plus(usage) };
}

/// <summary>
/// Where Pi's events of each run go as they happen, for `factory watch` (a window onto the agents,
/// never a dependency of the pipeline). One file per model run: a first line of our own that says
/// which run it is, then Pi's JSON lines as Pi writes them. The files hold prompts and tool output,
/// so they are the executor's own (mode 600, in its state directory, never in a sandbox), and only
/// the newest <see cref="Keep"/> stay.
/// </summary>
public sealed class RunFiles(string directory, TimeProvider? clock = null)
{
    public const int Keep = 100;
    public const string HeaderType = "factory_run";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public string Directory { get; } = directory;

    /// <summary>Creates the run's file with its header line and returns its path; the header carries the run's record when given (ADR-041).</summary>
    public string Start(string product, int issue, string role, string model, int attempt, string? traceId, RunRecord? record = null)
    {
        System.IO.Directory.CreateDirectory(Directory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var now = _clock.GetUtcNow();
        var name = string.Create(CultureInfo.InvariantCulture,
            $"{now:yyyyMMdd'T'HHmmssfff}-{Safe(product)}-{issue}-{Safe(role)}-a{attempt}.jsonl");
        var path = Path.Combine(Directory, name);
        var header = new JsonObject
        {
            ["type"] = HeaderType,
            ["ts"] = now.ToString("O", CultureInfo.InvariantCulture),
            ["product"] = product,
            ["issue"] = issue,
            ["role"] = role,
            ["model"] = model,
            ["attempt"] = attempt,
            ["trace_id"] = traceId,
        };
        if (record is not null)
        {
            header["job_id"] = record.JobId;
            header["started_by"] = record.StartedBy;
            header["revision"] = record.Revision;
            header["factory_sha"] = record.FactorySha;
            header["pi_version"] = record.PiVersion;
        }

        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        using (var writer = new StreamWriter(file))
        {
            writer.WriteLine(header.ToJsonString());
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Prune();
        return path;
    }

    /// <summary>The run files, oldest first (their names start with the time).</summary>
    public IReadOnlyList<string> Runs() =>
        System.IO.Directory.Exists(Directory)
            ? [.. System.IO.Directory.GetFiles(Directory, "*.jsonl").Order(StringComparer.Ordinal)]
            : [];

    /// <summary>
    /// The newest <paramref name="count"/> run files and the last one of each issue at work, oldest first: a stage
    /// that runs for long is still shown after that many others started (ADR-119).
    /// </summary>
    public IReadOnlyList<string> Newest(int count, IEnumerable<(string Product, int Issue)> atWork)
    {
        ArgumentNullException.ThrowIfNull(atWork);
        var runs = Runs();
        var last = atWork.Select(w => runs.LastOrDefault(r => IsFor(r, w.Product, w.Issue))).OfType<string>();
        return [.. runs.TakeLast(count).Union(last, StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    /// <summary>Whether the file is a run of the issue, by the name <see cref="Start"/> gave it: time-product-issue-role-attempt.</summary>
    private static bool IsFor(string path, string product, int issue)
    {
        var name = Path.GetFileName(path);
        var of = string.Create(CultureInfo.InvariantCulture, $"-{Safe(product)}-{issue}-");
        var at = name.IndexOf('-', StringComparison.Ordinal);
        // a role starts with a letter: product "a" #1 isn't product "a-1" #2
        return at >= 0 && name.AsSpan(at).StartsWith(of, StringComparison.Ordinal)
            && name.Length > at + of.Length && char.IsAsciiLetter(name[at + of.Length]);
    }

    /// <summary>The newest run file, or null.</summary>
    public string? Newest()
    {
        var runs = Runs();
        return runs.Count == 0 ? null : runs[^1];
    }

    private void Prune()
    {
        var runs = Runs();
        foreach (var old in runs.Take(Math.Max(0, runs.Count - Keep)))
        {
            try
            {
                File.Delete(old);
            }
            catch (IOException)
            {
                // a watcher may have it open on Windows; the next run tries again
            }
        }
    }

    private static string Safe(string text) => new([.. text.Select(c => char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '-')]);
}
