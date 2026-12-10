using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.Notify;
using Factory.Core.Transitions;

namespace Factory.Core.Stages;

/// <summary>An open issue as `gh issue list --json number,labels` shows it.</summary>
public sealed record OpenIssue(int Number, IReadOnlyList<string> Labels)
{
    private const string StatusPrefix = "status:";

    public IReadOnlyList<string> Statuses =>
        Labels.Where(l => l.StartsWith(StatusPrefix, StringComparison.Ordinal)).Select(l => l[StatusPrefix.Length..]).ToList();

    public static IReadOnlyList<OpenIssue> ParseList(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.EnumerateArray()
                .Select(i => new OpenIssue(
                    i.GetProperty("number").GetInt32(),
                    i.GetProperty("labels").EnumerateArray().Select(l => l.GetProperty("name").GetString() ?? "").ToList()))
                .OrderBy(i => i.Number)
                .ToList();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidOperationException("gh issue list returned no issue list", ex);
        }
    }
}

/// <summary>One issue a tick looked at: the role to run on it, or null with the reason it waits.</summary>
public sealed record TickStep(int Issue, string? Role, string Reason);

/// <summary>
/// What one tick runs (ADR-023): for each open issue whose one status a role moves from in
/// transitions.yml, that role, if models.yml lets the tick run it (`tick: true`, `input: issue` or `pr`), roles with `tick_max` last and only up to it (ADR-032).
/// Statuses only humans or the system leave are not the tick's. The plan reads the issues GitHub
/// shows now and the factory's own event log, never issue text, and runs a role at most once per
/// issue. An issue whose last event is a failed run of that role waits for a human, so a broken
/// stage doesn't run (and notify) again every tick.
/// </summary>
public static class Tick
{
    /// <summary>The outcome StageRunner records for a run with no valid output.</summary>
    public const string FailedRun = "needs_human";

    /// <summary>The outcome a review that approves records, with no move (ADR-030).</summary>
    public const string Approved = "approve";

    public static IReadOnlyList<TickStep> Plan(string repo, IReadOnlyList<OpenIssue> issues, TransitionRules rules, ModelsConfig models, EventReader history)
    {
        var tickRoles = models.Roles.Where(r => r.Value.Tick && r.Value.ReadsIssue).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        var events = history.All().Where(e => e["repo"]?.ToString() == repo).ToList();
        var steps = new List<TickStep>();
        foreach (var issue in issues)
        {
            var statuses = issue.Statuses;
            var roles = statuses
                .SelectMany(s => rules.All.Where(t => t.From == s && tickRoles.Contains(t.By)).Select(t => t.By))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            if (roles.Count == 0)
            {
                continue;
            }

            if (statuses.Count != 1)
            {
                steps.Add(new(issue.Number, null, $"it has {Num(statuses.Count)} status labels; a stage needs exactly one"));
                continue;
            }

            if (roles.Count > 1)
            {
                steps.Add(new(issue.Number, null, $"status:{statuses[0]} is left by {string.Join(" and ", roles)}; transitions.yml must make it one role"));
                continue;
            }

            var role = roles[0];
            var last = events.LastOrDefault(e => e["issue"] is JsonValue n && n.TryGetValue<int>(out var number) && number == issue.Number);
            if (last is not null && last["model"] is not null && last["stage"]?.ToString() == role && last["outcome"]?.ToString() == FailedRun)
            {
                steps.Add(new(issue.Number, null, $"its last {role} run had no valid output; run `factory stage {role}` by hand once that is fixed"));
                continue;
            }

            // an approving review moves nothing (ADR-030): the issue waits for a human's merge, not another review
            if (last is not null && last["stage"]?.ToString() == role && last["outcome"]?.ToString() == Approved)
            {
                steps.Add(new(issue.Number, null, $"the {role} approved its PR; it waits for a human's merge"));
                continue;
            }

            steps.Add(new(issue.Number, role, $"status:{statuses[0]}"));
        }

        return Limit(steps, models);
    }

    /// <summary>
    /// Roles with <c>tick_max</c> (ADR-032) run after every role without one, and only up to their
    /// limit, in issue order; the rest of their issues wait for the next tick.
    /// </summary>
    private static List<TickStep> Limit(List<TickStep> steps, ModelsConfig models)
    {
        int? MaxOf(string? role) => role is null ? null : models.Roles[role].TickMax;
        var started = new Dictionary<string, int>(StringComparer.Ordinal);
        var limited = new List<TickStep>();
        foreach (var step in steps.Where(s => MaxOf(s.Role) is not null))
        {
            var role = step.Role!;
            var max = MaxOf(role)!.Value;
            var n = started.GetValueOrDefault(role);
            limited.Add(n < max ? step : step with { Role = null, Reason = $"this tick already runs {Num(max)} {role} run(s) (models.yml tick_max); the next tick takes it" });
            started[role] = n + 1;
        }

        return [.. steps.Where(s => MaxOf(s.Role) is null), .. limited];
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}

/// <summary>One tick at a time on this machine: an exclusive lock file, released when disposed or when the process dies.</summary>
public static class TickLock
{
    /// <summary>The held lock, or null when another tick holds it.</summary>
    public static IDisposable? TryAcquire(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }
}
