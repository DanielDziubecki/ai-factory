using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Core.Notify;
using Factory.Core.Transitions;

namespace Factory.Core.Stages;

/// <summary>
/// An open issue as `gh issue list --json number,labels,createdAt,title,body` shows it; createdAt may be
/// missing. <see cref="WaitsFor"/>: the issues it builds on (ADR-079), from its title and body.
/// </summary>
public sealed partial record OpenIssue(int Number, IReadOnlyList<string> Labels, DateTimeOffset? CreatedAt = null)
{
    /// <summary>The label that puts an issue ahead of the rest in the scheduler and the tick (ADR-123); it only reorders, it skips no brake.</summary>
    public const string PriorityLabel = "priority:high";

    public bool Priority => Labels.Contains(PriorityLabel);

    /// <summary>
    /// The issues this one waits for (ADR-079): a follow-up waits for the issue it follows (its title
    /// starts "Follow-up to #N"), and an idea or ticket for each line "Waits for: #N", or the related
    /// issue line "- #N: Waits for …" an idea draft renders. Only a wait comes of it, never a run.
    /// </summary>
    public IReadOnlyList<int> WaitsFor { get; init; } = [];

    /// <summary>
    /// The issues of the plan tickets this one depends on (<c>depends_on</c>, from the factory's plan record):
    /// only the developer waits for them (ADR-155); the spec stages write one level ahead (ADR-091).
    /// </summary>
    public IReadOnlyList<int> PlanDependsOn { get; init; } = [];

    public static IReadOnlyList<int> Dependencies(string? title, string? body)
    {
        var found = new List<int>();
        if (title is not null && FollowUpOf().Match(title) is { Success: true } follow)
        {
            found.Add(int.Parse(follow.Groups[1].Value, CultureInfo.InvariantCulture));
        }

        foreach (Match m in WaitLine().Matches(body ?? ""))
        {
            found.Add(int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, CultureInfo.InvariantCulture));
        }

        return [.. found.Distinct()];
    }

    [GeneratedRegex(@"^Follow-up to #([0-9]{1,9})\b", RegexOptions.CultureInvariant)]
    private static partial Regex FollowUpOf();

    [GeneratedRegex(@"^(?:- #([0-9]{1,9}): Waits for\b|Waits for: #([0-9]{1,9})\b)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex WaitLine();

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
                    i.GetProperty("labels").EnumerateArray().Select(l => l.GetProperty("name").GetString() ?? "").ToList(),
                    i.TryGetProperty("createdAt", out var created) && created.ValueKind == JsonValueKind.String
                        && DateTimeOffset.TryParse(created.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null)
                {
                    WaitsFor = Dependencies(Text(i, "title"), Text(i, "body")),
                })
                .OrderBy(i => i.Number)
                .ToList();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidOperationException("gh issue list returned no issue list", ex);
        }
    }

    private static string? Text(JsonElement issue, string name) =>
        issue.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>
/// One issue a tick looked at: the role to run on it, or null with the reason it waits. <c>Passing</c>: a wait
/// inside one tick (a run still going, a free slot), gone within minutes, so the journal leaves it out (ADR-041).
/// </summary>
public sealed record TickStep(int Issue, string? Role, string Reason, bool Passing = false);

/// <summary>
/// What a looping tick (ADR-034) is in the middle of: the stage running on each issue, the status
/// each issue had when its last run in this tick started, and how many stages may run at once.
/// </summary>
public sealed record TickState(IReadOnlyDictionary<int, string> Running, IReadOnlyDictionary<int, string> RanAt, int Parallel)
{
    /// <summary>The time the plan judges retries by (ADR-038); null means now.</summary>
    public DateTimeOffset? Now { get; init; }

    /// <summary>How long a throttled or crashed stage waits before it runs again (ADR-038).</summary>
    public TimeSpan RetryAfter { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Issues a stage started outside this tick runs on: their lock is held (ADR-047).</summary>
    public IReadOnlySet<int> Elsewhere { get; init; } = new HashSet<int>();

    /// <summary>
    /// The roles running now on other products' issues (ADR-060): one tick runs every product, and
    /// <c>tick_parallel</c> and each role's <c>tick_max</c> count across all of them.
    /// </summary>
    public IReadOnlyList<string> Others { get; init; } = [];

    /// <summary>
    /// Stages that run outside this tick, on any product: another process holds their issue lock, such
    /// as the tick before a pull, which finishes its stages after letting this one start (ADR-089).
    /// They take slots of <c>tick_parallel</c> like this tick's own.
    /// </summary>
    public int ElsewhereRunning { get; init; }

    /// <summary>A tick that runs nothing yet, with no cap but the roles' own <c>tick_max</c>.</summary>
    public static TickState Idle { get; } = new(new Dictionary<int, string>(), new Dictionary<int, string>(), int.MaxValue);
}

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

    /// <summary>The outcome the tick records when a stage threw before it recorded anything (ADR-038).</summary>
    public const string Crashed = "crashed";

    /// <summary>The stage and actor of what Daniel does from `factory ui` (ADR-043).</summary>
    public const string Ui = "ui";

    /// <summary>A `ui` event: run the issue's stage at the next round, whatever the last run left (ADR-043).</summary>
    public const string RunRequested = "run_requested";

    /// <summary>The outcome the tick records for a run Daniel stopped from `factory ui` (ADR-043).</summary>
    public const string Stopped = "stopped";

    /// <summary>
    /// Whether an event can be an issue's last word for the plan: a status repair (ADR-037) only puts
    /// back a label, a tick's note that an issue waits is no run, and of the `ui` events only a run
    /// request counts (ADR-043). A turn of `factory ui`'s issue chat or idea chat moves nothing and runs no stage, so it never is (ADR-054, ADR-064).
    /// </summary>
    public static bool IsLastWord(JsonObject e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var stage = e["stage"]?.ToString();
        var outcome = e["outcome"]?.ToString();
        return stage != StatusRepair.Stage
            && !EventReader.IsWait(e)
            && !(stage == Ui && outcome != RunRequested)
            && !Chat.IssueChat.IsChat(stage);
    }

    /// <summary>The stage of a wait the tick journals (ADR-041).</summary>
    public const string WaitStage = "tick";

    /// <summary>The outcome of a wait the tick journals: nothing ran, and <c>reason</c> says why (ADR-041).</summary>
    public const string Waits = "waits";

    /// <summary>
    /// Writes the plan's lasting waits to the event log (ADR-041), each only when its reason is new for
    /// the issue: when the issue's last word is not already a wait with the same reason. So the log says
    /// "#12 waits for a human since Thursday" once, not every two minutes; a wait inside one tick
    /// (<see cref="TickStep.Passing"/>) is never written. Returns the waits it wrote.
    /// </summary>
    public static IReadOnlyList<TickStep> Journal(EventLog log, string repo, IReadOnlyList<TickStep> steps, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(steps);
        var waits = steps.Where(s => s.Role is null && !s.Passing).ToList();
        if (waits.Count == 0)
        {
            return [];
        }

        var events = new EventReader(log.Path).All().Where(e => e["repo"]?.ToString() == repo).ToList();
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var written = new List<TickStep>();
        foreach (var wait in waits)
        {
            var last = events.LastOrDefault(e => IssueOf(e) == wait.Issue && e["stage"]?.ToString() != StatusRepair.Stage);
            if (last is not null && EventReader.IsWait(last) && last["reason"]?.ToString() == wait.Reason)
            {
                continue;
            }

            log.Append(new StageEvent
            {
                Ts = now,
                Repo = repo,
                Issue = wait.Issue,
                Stage = WaitStage,
                Actor = Transitions.TransitionRules.SystemActor,
                Outcome = Waits,
                Reason = wait.Reason,
            });
            written.Add(wait);
        }

        return written;
    }

    /// <summary>The issue's last event that did something (<see cref="IsLastWord"/>): not a status repair, a journaled wait or a UI note.</summary>
    private static JsonObject? LastWord(IReadOnlyList<JsonObject> events, int issue) =>
        events.LastOrDefault(e => IssueOf(e) == issue && IsLastWord(e));

    /// <summary>The stage of the event a human command records (CommandHandler).</summary>
    public const string CommandStage = "command";

    /// <summary>An event of Daniel's: a command he gave on the issue or in the panel, or a run he asked for from `factory ui`.</summary>
    private static bool IsDaniels(JsonObject? e) => e?["stage"]?.ToString() is CommandStage or Ui;

    /// <summary>The most a throttle's pause grows to, as a multiple of <see cref="TickState.RetryAfter"/> (ADR-078).</summary>
    public const int MaxBackoff = 8;

    /// <summary>
    /// How many of the role's runs in a row the provider throttled on the issue (ADR-078): its last-word events
    /// newest first, skipping the injection gate's clean records (one comes before every run); any other event ends it.
    /// </summary>
    private static int ThrottleStreak(List<JsonObject> events, int issue, string role)
    {
        var streak = 0;
        for (var i = events.Count - 1; i >= 0; i--)
        {
            var e = events[i];
            if (IssueOf(e) != issue || !IsLastWord(e))
            {
                continue;
            }

            if (e["stage"]?.ToString() == Attention.InjectionGate.EventStage && e["outcome"]?.ToString() == "clean")
            {
                continue;
            }

            if (e["stage"]?.ToString() != role || e["model"] is null || !IsThrottled(e))
            {
                break;
            }

            streak++;
        }

        return streak;
    }

    /// <summary>The pause after the streak-th throttle in a row: the base, doubled each time, at most <see cref="MaxBackoff"/> times it.</summary>
    /// <summary>How many of the role's last approvals in a row ran on the fallback model (ADR-094).</summary>
    private static int FallbackStreak(List<JsonObject> events, int issue, string role)
    {
        var streak = 0;
        for (var i = events.Count - 1; i >= 0; i--)
        {
            var e = events[i];
            if (IssueOf(e) != issue || e["stage"]?.ToString() != role || e["outcome"]?.ToString() != Approved)
            {
                continue;
            }

            if (e["fallback_from"]?.ToString() is not { Length: > 0 })
            {
                break;
            }

            streak++;
        }

        return streak;
    }

    private static TimeSpan Backoff(TimeSpan baseDelay, int streak)
    {
        var factor = 1;
        for (var i = 1; i < streak && factor < MaxBackoff; i++)
        {
            factor *= 2;
        }

        return baseDelay * Math.Min(factor, MaxBackoff);
    }

    private static int? IssueOf(JsonObject e) => e["issue"] is JsonValue n && n.TryGetValue<int>(out var number) ? number : null;

    /// <summary>A failed run the provider throttled (429, rate or usage limit): the next try may well work (ADR-038).</summary>
    public static bool IsThrottled(JsonObject e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return e["outcome"]?.ToString() == FailedRun && IsThrottledError(e["error"]?.ToString());
    }

    /// <summary>Whether a failed run's error is the provider's rate or usage limit: a pause, not a human's problem (ADR-038).</summary>
    public static bool IsThrottledError(string? error) =>
        error is not null
        && (error.Contains("status 429", StringComparison.Ordinal)
            || error.Contains("error: 429", StringComparison.Ordinal)   // Qwen: "pi's provider stopped with error: 429: {…}" (ADR-120)
            || error.Contains("quota exceeded", StringComparison.OrdinalIgnoreCase)
            || error.Contains("insufficient_quota", StringComparison.Ordinal)
            || error.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || error.Contains("usage limit", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The first issue this one waits for (ADR-079) that is still open and not merged: an issue missing
    /// from the open list is closed, so done; one in status:merged or deployed has its code on main.
    /// </summary>
    public static int? Blocker(OpenIssue issue, IReadOnlyList<OpenIssue> open) => Blocker(issue, open, issue?.WaitsFor ?? []);

    /// <summary>The first of the given waits that is open and not merged or deployed; the issue's own number never counts.</summary>
    public static int? Blocker(OpenIssue issue, IReadOnlyList<OpenIssue> open, IEnumerable<int> waits)
    {
        ArgumentNullException.ThrowIfNull(issue);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(waits);
        return waits
            .Where(n => n != issue.Number)
            .Select(n => open.FirstOrDefault(o => o.Number == n))
            .FirstOrDefault(o => o is not null && !o.Statuses.Any(s => s is "merged" or "deployed"))?.Number;
    }

    /// <summary>What an issue that waits for another one says (ADR-079).</summary>
    public static string WaitReason(int blocker) => $"it waits for #{blocker.ToString(CultureInfo.InvariantCulture)} to merge or close";

    /// <summary>
    /// Whether the factory's checkout moved since the tick started (ADR-081): a pull while it runs would
    /// start stages with the old code on the new config. Unknown on either side is no change.
    /// </summary>
    public static bool CodeChanged(string? atStart, string? now) =>
        atStart is not null && now is not null && !string.Equals(atStart, now, StringComparison.Ordinal);

    /// <summary>The statuses a role the tick runs moves an issue from: where an issue waits for a stage, not a human.</summary>
    public static IReadOnlySet<string> StageStatuses(TransitionRules rules, ModelsConfig models)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(models);
        var tickRoles = models.Roles.Where(r => r.Value.Tick && r.Value.ReadsIssue).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        return rules.All.Where(t => tickRoles.Contains(t.By)).Select(t => t.From).ToHashSet(StringComparer.Ordinal);
    }

    public static IReadOnlyList<TickStep> Plan(string repo, IReadOnlyList<OpenIssue> issues, TransitionRules rules, ModelsConfig models, EventReader history, TickState? state = null)
    {
        state ??= TickState.Idle;
        var tickRoles = models.Roles.Where(r => r.Value.Tick && r.Value.ReadsIssue).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        var events = history.All().Where(e => e["repo"]?.ToString() == repo).ToList();
        var steps = new List<TickStep>();
        foreach (var issue in issues.OrderByDescending(i => i.Priority))   // ADR-123: priority:high first, then the given order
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

            // ADR-079: an issue that builds on an open, unmerged one waits for it instead of asking Daniel
            if (Blocker(issue, issues) is { } blocker)
            {
                steps.Add(new(issue.Number, null, WaitReason(blocker)));
                continue;
            }

            var role = roles[0];
            // ADR-155: a developer doesn't start on a ticket whose plan dependencies aren't on main yet
            if (models.WorkspaceOf(models.Roles[role]) == StageWorkspace.Development
                && Blocker(issue, issues, issue.PlanDependsOn) is { } dependency)
            {
                steps.Add(new(issue.Number, null, WaitReason(dependency)));
                continue;
            }

            if (state.Running.TryGetValue(issue.Number, out var busy))
            {
                steps.Add(new(issue.Number, null, $"its {busy} run is still going", Passing: true));
                continue;
            }

            if (state.Elsewhere.Contains(issue.Number))
            {
                steps.Add(new(issue.Number, null, "a stage started outside this tick runs on it (its issue lock is held)", Passing: true));
                continue;
            }

            // a status repair (ADR-037) only puts back a label, and a wait the tick journaled (ADR-041) did nothing: the last word stays the stage's
            var last = LastWord(events, issue.Number);

            // a run that didn't move the issue doesn't run again in the same tick: no loop on a stuck stage.
            // Daniel's answer since then (a command or the UI) is new input, so it runs now (ADR-088): a tick
            // lasts as long as its longest stage, and the next tick can't start while this one runs
            if (state.RanAt.TryGetValue(issue.Number, out var ranAt) && ranAt == statuses[0] && !IsDaniels(last))
            {
                steps.Add(new(issue.Number, null, $"its run in this tick left it in status:{ranAt}; the next tick looks again", Passing: true));
                continue;
            }
            // Daniel asked for this run from `factory ui` (ADR-043): no pause or failure holds it back
            if (last is not null && last["stage"]?.ToString() == Ui)
            {
                steps.Add(new(issue.Number, role, $"status:{statuses[0]}, run requested from the UI"));
                continue;
            }

            if (last is not null && last["stage"]?.ToString() == role && last["outcome"]?.ToString() == Stopped)
            {
                steps.Add(new(issue.Number, null, $"its {role} run was stopped from the UI; it runs again when asked to"));
                continue;
            }

            // a throttled or crashed run comes back by itself after a pause (ADR-038), never every round
            if (last is not null && last["stage"]?.ToString() == role
                && (last["outcome"]?.ToString() == Crashed || (last["model"] is not null && IsThrottled(last))))
            {
                var at = DateTimeOffset.TryParse(last["ts"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts) ? ts : DateTimeOffset.MinValue;
                var crashed = last["outcome"]?.ToString() == Crashed;
                var again = at + (crashed ? state.RetryAfter : Backoff(state.RetryAfter, ThrottleStreak(events, issue.Number, role)));
                if ((state.Now ?? DateTimeOffset.UtcNow) < again)
                {
                    var why = crashed ? "crashed" : "was throttled by the provider";
                    steps.Add(new(issue.Number, null, $"its last {role} run {why}; it runs again after {again.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture)} UTC"));
                    continue;
                }

                steps.Add(new(issue.Number, role, $"status:{statuses[0]}, retry after the pause"));
                continue;
            }

            if (last is not null && last["model"] is not null && last["stage"]?.ToString() == role && last["outcome"]?.ToString() == FailedRun)
            {
                steps.Add(new(issue.Number, null, $"its last {role} run had no valid output; run `factory stage {role}` by hand once that is fixed"));
                continue;
            }

            // an approval from the fallback model (ADR-085) isn't the gate's: the review runs again on the
            // configured judge once its usage limit has had time to reset, the pause doubling each time (ADR-094)
            if (last is not null && last["stage"]?.ToString() == role && last["outcome"]?.ToString() == Approved
                && last["fallback_from"]?.ToString() is { Length: > 0 } from)
            {
                var at = DateTimeOffset.TryParse(last["ts"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts) ? ts : DateTimeOffset.MinValue;
                var again = at + Backoff(state.RetryAfter, FallbackStreak(events, issue.Number, role));
                if ((state.Now ?? DateTimeOffset.UtcNow) < again)
                {
                    steps.Add(new(issue.Number, null, $"its {role} approved on the fallback model after {from} hit its limit; it reviews again on {from} after {again.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture)} UTC"));
                    continue;
                }

                steps.Add(new(issue.Number, role, $"status:{statuses[0]}, review again on {from}: the last approval ran on the fallback model (ADR-094)"));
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

        return Limit(steps, models, state);
    }

    /// <summary>
    /// Roles with <c>tick_max</c> (ADR-032) come after every role without one and run at most that
    /// many at once, counting the ones already running (ADR-034); all roles together run at most
    /// <see cref="TickState.Parallel"/> at once. Runs on other products (<see cref="TickState.Others"/>)
    /// count toward both (ADR-060). The rest wait, in issue order, for a run to end.
    /// </summary>
    private static List<TickStep> Limit(List<TickStep> steps, ModelsConfig models, TickState state)
    {
        int? MaxOf(string? role) => role is null ? null : models.Roles[role].TickMax;
        var perRole = state.Running.Values.Concat(state.Others).GroupBy(r => r, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var free = Math.Max(0, state.Parallel - state.Running.Count - state.Others.Count - state.ElsewhereRunning);
        var ordered = steps.Where(s => s.Role is not null && MaxOf(s.Role) is null)
            .Concat(steps.Where(s => MaxOf(s.Role) is not null))
            .ToList();
        var result = new List<TickStep>(steps.Where(s => s.Role is null));
        foreach (var step in ordered)
        {
            var role = step.Role!;
            var n = perRole.GetValueOrDefault(role);
            if (MaxOf(role) is { } max && n >= max)
            {
                result.Add(step with { Role = null, Reason = $"{Num(max)} {role} run(s) already go (models.yml tick_max); it starts when one ends", Passing = true });
            }
            else if (free == 0)
            {
                result.Add(step with { Role = null, Reason = $"{Num(state.Parallel)} stage(s) already run (budgets.yml rate_limits.tick_parallel); it starts when one ends", Passing = true });
            }
            else
            {
                result.Add(step);
                perRole[role] = n + 1;
                free--;
            }
        }

        return result;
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

/// <summary>
/// One stage at a time on an issue (ADR-047): `factory stage` holds the issue's lock while it runs,
/// whether the tick started it or a human did, and the tick starts nothing on an issue whose lock
/// another process holds.
/// </summary>
public static class IssueLock
{
    private const string Suffix = ".lock";

    /// <summary>The lock file of one issue of a repository.</summary>
    public static string PathFor(string dir, string repo, int issue)
    {
        ArgumentNullException.ThrowIfNull(repo);
        return Path.Combine(dir, Prefix(repo) + issue.ToString(CultureInfo.InvariantCulture) + Suffix);
    }

    /// <summary>The held lock, or null when another run holds it.</summary>
    public static IDisposable? TryTake(string dir, string repo, int issue) => TickLock.TryAcquire(PathFor(dir, repo, issue));

    /// <summary>How many issue locks, on every repository, someone holds now, leaving out the given lock files (this tick's own runs).</summary>
    public static int HeldCount(string dir, IReadOnlySet<string> except)
    {
        ArgumentNullException.ThrowIfNull(except);
        if (!Directory.Exists(dir))
        {
            return 0;
        }

        var held = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "*" + Suffix))
        {
            if (except.Contains(Path.GetFullPath(file)))
            {
                continue;
            }

            using var probe = TickLock.TryAcquire(file);
            if (probe is null)
            {
                held++;
            }
        }

        return held;
    }

    /// <summary>The issues of a repository whose lock someone holds now, leaving out the given ones.</summary>
    public static IReadOnlySet<int> Held(string dir, string repo, IReadOnlySet<int> except)
    {
        ArgumentNullException.ThrowIfNull(except);
        var held = new HashSet<int>();
        if (!Directory.Exists(dir))
        {
            return held;
        }

        var prefix = Prefix(repo);
        foreach (var file in Directory.EnumerateFiles(dir, prefix + "*" + Suffix))
        {
            var name = Path.GetFileName(file);
            if (!int.TryParse(name.AsSpan(prefix.Length, name.Length - prefix.Length - Suffix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var issue)
                || except.Contains(issue))
            {
                continue;
            }

            using var probe = TickLock.TryAcquire(file);
            if (probe is null)
            {
                held.Add(issue);
            }
        }

        return held;
    }

    private static string Prefix(string repo) => repo.Replace('/', '_') + "-";
}
