using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Core.Notify;
using Factory.Core.Stages;

namespace Factory.Core.Ui;

/// <summary>An open PR as `gh pr list --json number,headRefName` shows it.</summary>
public sealed record OpenPr(int Number, string HeadRefName)
{
    /// <summary>The issue a factory branch (`factory/N-…`) is for, or null.</summary>
    public int? Issue
    {
        get
        {
            const string Prefix = "factory/";
            if (!HeadRefName.StartsWith(Prefix, StringComparison.Ordinal))
            {
                return null;
            }

            var rest = HeadRefName[Prefix.Length..];
            var dash = rest.IndexOf('-', StringComparison.Ordinal);
            var digits = dash < 0 ? rest : rest[..dash];
            return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
        }
    }
}

/// <summary>The limits the page measures against: budgets.yml's, 0 where it sets none.</summary>
public sealed record DashboardLimits(int StageRunsPerDay, int TickParallel, double PerTicketUsd, double MonthlyUsd)
{
    /// <summary>From budgets.yml; a key it lacks (or renames) is 0, shown as no limit, never an error.</summary>
    public static DashboardLimits Parse(string budgetsYaml)
    {
        var budgets = BudgetsConfig.Parse(budgetsYaml);
        var spend = new YamlDotNet.Serialization.DeserializerBuilder()
            .WithNamingConvention(YamlDotNet.Serialization.NamingConventions.UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build()
            .Deserialize<Spend>(budgetsYaml) ?? new Spend();
        return new DashboardLimits(budgets.RateLimits.StageRunsPerDay, Math.Max(1, budgets.RateLimits.TickParallel), spend.PerTicketUsd, spend.MonthlyUsd);
    }

    private sealed class Spend
    {
        public double PerTicketUsd { get; init; }
        public double MonthlyUsd { get; init; }
    }
}

/// <summary>Everything one page view is built from; the server gathers it, <see cref="Dashboard.Build"/> is pure.</summary>
public sealed record DashboardInput
{
    public required string Repo { get; init; }
    public required DateTimeOffset Now { get; init; }
    public required IReadOnlyList<StatusIssue> Issues { get; init; }
    public IReadOnlyList<OpenPr> Prs { get; init; } = [];
    /// <summary>Recently closed issues: one closed in a status the factory never leaves on its own waits for Daniel (ADR-045).</summary>
    public IReadOnlyList<StatusIssue> Closed { get; init; } = [];
    public required IReadOnlyList<JsonObject> Events { get; init; }

    /// <summary>What `Tick.Plan` makes of the open issues now: who runs next, and why the rest wait.</summary>
    public IReadOnlyList<TickStep> Plan { get; init; } = [];

    public IReadOnlyList<RunningStage> Running { get; init; } = [];
    public IReadOnlyList<LiveRun> Runs { get; init; } = [];
    public IReadOnlyList<string> StatusOrder { get; init; } = [];
    public bool TickRunning { get; init; }
    public bool Paused { get; init; }
    public DateTimeOffset? TickLogWritten { get; init; }
    public IReadOnlyList<string> TickLog { get; init; } = [];
    public required DashboardLimits Limits { get; init; }

    /// <summary>When GitHub was last read, and what went wrong if the last read failed.</summary>
    public DateTimeOffset? GitHubRead { get; init; }
    public string? GitHubError { get; init; }
}

public sealed record WaitItem(int Issue, string Title, string Kind, string Why, string Hint, string IssueUrl, int? Pr, string? PrUrl);

/// <summary>
/// One open issue as a work row: <c>running</c> (a stage runs on it), <c>due</c> (the tick starts it
/// at the next round), <c>you</c> (it waits for Daniel) or <c>waiting</c> (for something else, said in Why).
/// </summary>
public sealed record PipelineRow(
    int Issue, string Title, string Status, string State, string Why, DateTimeOffset? Since, string? Role,
    string IssueUrl, int? Pr, string? PrUrl, string? LangfuseUrl, double CostUsd, bool CanRun, bool CanStop);

public sealed record LiveRunView(
    int? Issue, string Role, string Model, int Attempt, DateTimeOffset? Started, double Minutes, string? LastTool,
    long TokensIn, long TokensOut, double CostUsd, bool Running, bool Ended, IReadOnlyList<string> Tail);

public sealed record EventRow(DateTimeOffset? Ts, int? Issue, string Stage, string Outcome, string Actor, string? Move, string? Detail, string? LangfuseUrl);

public sealed record Health(
    int RunsToday, int RunsPerDay, int Running, int Parallel, DateTimeOffset? LastEvent, DateTimeOffset? TickLogWritten,
    int Crashes24h, int Throttled24h, int Failed24h, double CostToday, double CostMonth, double MonthlyUsd, double PerTicketUsd);

public sealed record DashboardView(
    string Repo, DateTimeOffset Now, bool TickRunning, bool Paused, DateTimeOffset? GitHubRead, string? GitHubError,
    IReadOnlyList<WaitItem> WaitsForYou, IReadOnlyList<PipelineRow> Pipeline, IReadOnlyList<LiveRunView> Agents,
    IReadOnlyList<EventRow> Events, IReadOnlyList<string> TickLog, Health Health);

/// <summary>
/// What `factory ui` shows (ADR-043), from GitHub's open issues and PRs, the event log, the tick's
/// plan, the control files and the run files. Pure, so every row, reason and number is tested.
/// Everything that comes from a model, a tool or GitHub is untrusted: it is masked
/// (<see cref="SecretMasker"/>), on one line without control characters, and cut; the page puts it
/// in the document as text, never as HTML. Links are built from numbers and the product's own repo,
/// or are https URLs the factory itself recorded.
/// </summary>
public static class Dashboard
{
    public const int TitleMax = 90;
    public const int TextMax = 240;
    public const int EventsShown = 300;
    public const int LogLines = 400;

    /// <summary>A run file written to within this long, without an end, is live even when the tick's list misses it.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromMinutes(2);

    public static DashboardView Build(DashboardInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var repo = input.Repo;
        var mine = input.Events.Where(e => e["repo"]?.ToString() == repo).ToList();
        var byIssue = mine.Where(e => IssueOf(e) is > 0).GroupBy(e => IssueOf(e)!.Value).ToDictionary(g => g.Key, g => g.ToList());
        var plan = input.Plan.ToDictionary(s => s.Issue);
        var running = input.TickRunning ? input.Running.ToDictionary(r => r.Issue) : [];
        var prs = input.Prs.Where(p => p.Issue is not null).GroupBy(p => p.Issue!.Value).ToDictionary(g => g.Key, g => g.Max(p => p.Number));

        int? PrOf(int issue) => prs.TryGetValue(issue, out var n) ? n
            : byIssue.GetValueOrDefault(issue)?.LastOrDefault(e => e["pr"] is JsonValue)?["pr"] is JsonValue v && v.TryGetValue<int>(out var p) ? p : null;

        var waits = new List<WaitItem>();
        var rows = new List<PipelineRow>();
        foreach (var issue in input.Issues.OrderBy(i => Rank(input.StatusOrder, StatusOf(i))).ThenBy(i => i.Number))
        {
            var events = byIssue.GetValueOrDefault(issue.Number) ?? [];
            var status = StatusOf(issue);
            var title = Clean(issue.Title, TitleMax);
            var pr = PrOf(issue.Number);
            var you = ForYou(issue, events, pr, repo);
            if (you is not null)
            {
                waits.Add(you with { Title = title });
            }

            if (issue.Statuses.Count == 0)
            {
                continue;   // not in the pipeline: a plan's milestone note, a question, an idea
            }

            var step = plan.GetValueOrDefault(issue.Number);
            var run = running.GetValueOrDefault(issue.Number);
            var (state, why) = run is not null ? ("running", $"{run.Role} runs, for {StatusReport.Span(input.Now - run.Since)}")
                : you is not null ? ("you", you.Why)
                : step?.Role is { } role ? ("due", input.Paused ? $"{role} starts once the factory is resumed" : $"{role} starts at the next round ({step.Reason})")
                : ("waiting", step is not null ? Clean(step.Reason, TextMax) : Idle(status));
            rows.Add(new PipelineRow(
                issue.Number, title, status, state, why,
                events.LastOrDefault(e => e["to_status"]?.ToString() == status) is { } moved ? Ts(moved) : null,
                run?.Role,
                IssueUrl(repo, issue.Number), pr, pr is { } n ? PrUrl(repo, n) : null,
                events.Select(e => SafeLink(e["langfuse_url"]?.ToString())).LastOrDefault(u => u is not null),
                events.Sum(Cost),
                // a run asked from the UI goes through the tick: only where a tick role leaves the status
                CanRun: run is null && step is not null && issue.Statuses.Count == 1,
                CanStop: run is not null));
        }

        // a closed issue still in a status the work goes on from: the tick reads open issues only, so
        // nothing moves it, and every ticket that depends on it waits (ADR-045)
        foreach (var issue in input.Closed.Where(i => i.Statuses is [var s] && !Settled.Contains(s)).OrderBy(i => i.Number))
        {
            var status = issue.Statuses[0];
            waits.Add(new WaitItem(issue.Number, Clean(issue.Title, TitleMax), "closed",
                Clean($"closed with status:{status}: the tick doesn't move closed issues, so tickets that depend on it wait", TextMax),
                "its work is on main: set status:merged · otherwise reopen it, or set status:rejected",
                IssueUrl(repo, issue.Number), null, null));
        }

        var agents = input.Runs
            .Where(r => r.Started is not null)
            .OrderByDescending(r => r.Started)
            .Select(r =>
            {
                var live = !r.Ended && (r.Issue is { } n && running.ContainsKey(n) || input.Now - r.LastWrite < Quiet);
                return new LiveRunView(r.Issue, r.Role, r.Model, r.Attempt, r.Started,
                    Math.Round(((live ? input.Now : r.LastWrite) - r.Started!.Value).TotalMinutes, 1),
                    r.LastTool, r.TokensIn, r.TokensOut, Math.Round(r.CostUsd, 4), live, r.Ended, r.Tail);
            })
            .ToList();

        var today = new DateTimeOffset(input.Now.UtcDateTime.Date, TimeSpan.Zero);
        var month = new DateTimeOffset(input.Now.Year, input.Now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var day = mine.Where(e => Ts(e) is { } t && t >= input.Now.AddDays(-1)).ToList();
        var health = new Health(
            RunsToday: mine.Count(e => IsRun(e) && Ts(e) is { } t && t >= today),
            RunsPerDay: input.Limits.StageRunsPerDay,
            Running: running.Count,
            Parallel: input.Limits.TickParallel,
            LastEvent: mine.Select(Ts).Max(),
            TickLogWritten: input.TickLogWritten,
            Crashes24h: day.Count(e => e["outcome"]?.ToString() == Tick.Crashed),
            Throttled24h: day.Count(e => e["model"] is JsonValue && Tick.IsThrottled(e)),
            Failed24h: day.Count(e => e["model"] is JsonValue && e["outcome"]?.ToString() == Tick.FailedRun && !Tick.IsThrottled(e)),
            CostToday: Math.Round(mine.Where(e => Ts(e) >= today).Sum(Cost), 4),
            CostMonth: Math.Round(mine.Where(e => Ts(e) >= month).Sum(Cost), 4),
            MonthlyUsd: input.Limits.MonthlyUsd,
            PerTicketUsd: input.Limits.PerTicketUsd);

        var shown = mine.TakeLast(EventsShown).Select(e => new EventRow(
            Ts(e), IssueOf(e), Clean(e["stage"]?.ToString() ?? "?", 40), Clean(e["outcome"]?.ToString() ?? "?", 40),
            Clean(e["actor"]?.ToString() ?? "?", 40),
            e["from_status"] is JsonValue && e["to_status"] is JsonValue ? Clean($"{e["from_status"]} → {e["to_status"]}", 80) : null,
            Detail(e), SafeLink(e["langfuse_url"]?.ToString()))).Reverse().ToList();

        return new DashboardView(repo, input.Now, input.TickRunning, input.Paused, input.GitHubRead,
            input.GitHubError is null ? null : Clean(input.GitHubError, TextMax),
            [.. waits.OrderBy(w => w.Issue)], rows, agents, shown,
            [.. input.TickLog.TakeLast(LogLines).Select(l => Clean(l, 400))], health);
    }

    /// <summary>What an issue waits on Daniel for, and what to type; null when it doesn't.</summary>
    private static WaitItem? ForYou(StatusIssue issue, List<JsonObject> events, int? pr, string repo)
    {
        var url = IssueUrl(repo, issue.Number);
        var prUrl = pr is { } n ? PrUrl(repo, n) : null;
        var last = events.LastOrDefault(Tick.IsLastWord);
        if (issue.Statuses is ["needs-human"])
        {
            var origin = events.LastOrDefault(e => e["to_status"] is JsonValue)?["to_status"]?.ToString() == "needs-human"
                ? events.Last(e => e["to_status"] is JsonValue)["from_status"]?.ToString()
                : null;
            var plan = issue.Title.StartsWith("Plan for ", StringComparison.Ordinal);
            var hint = plan ? "/approve · /reject <reason>"
                : origin is null ? "/reject <reason> (no recorded origin)"
                : origin == "critique" ? "/approve (accept the spec) · /answer <text> · /reject <reason>"
                : "/answer <text> · /pick <n> · /reject <reason>";
            var why = (last?["error"] ?? last?["reason"])?.ToString() is { Length: > 0 } error
                ? Clean(error, TextMax)
                : plan ? "a plan waits for your approval"
                : origin is not null ? Clean($"{events.Last(e => e["to_status"] is JsonValue)["stage"]} escalated from {origin}: see the issue's last comment", TextMax)
                : "an escalation: see the issue's last comment";
            return new WaitItem(issue.Number, "", plan ? "plan" : "escalation", why, hint, url, pr, prUrl);
        }

        if (issue.Statuses is ["in-review"] && last is not null && last["stage"]?.ToString() == "reviewer" && last["outcome"]?.ToString() == Tick.Approved)
        {
            return new WaitItem(issue.Number, "", "merge", "the review approved its PR", pr is null ? "merge its PR on GitHub" : $"merge PR #{Num(pr.Value)} on GitHub", url, pr, prUrl);
        }

        if (issue.Statuses is ["ready-to-merge"] && issue.Labels.Contains("attention:needs-human", StringComparer.Ordinal))
        {
            var reason = events.LastOrDefault(e => e["reason"] is JsonValue)?["reason"]?.ToString();
            return new WaitItem(issue.Number, "", "merge", "the merge gate held its PR for you: " + Clean(reason ?? "see the PR", TextMax),
                pr is null ? "merge its PR yourself" : $"merge PR #{Num(pr.Value)} yourself", url, pr, prUrl);
        }

        return null;
    }

    /// <summary>Why an issue in a status no tick role leaves waits.</summary>
    private static string Idle(string status) => status switch
    {
        "proposed" => "waits for triage",
        "planned" => "waits for the scheduler: plan order, dependencies, budgets.yml wip_refining",
        "ready" => "waits for the scheduler: budgets.yml wip_in_dev",
        "ready-to-merge" => "the merge gate looks at it each round",
        "merged" => "merged; waits for deploy",
        "(several statuses)" => "it has several status labels; the tick repairs or a human fixes it",
        _ => $"no stage leaves status:{status}",
    };

    private static string? Detail(JsonObject e)
    {
        var parts = new List<string>();
        if (e["model"]?.ToString() is { Length: > 0 } model)
        {
            parts.Add(model);
        }

        if (e["tokens_in"] is JsonValue ti && ti.TryGetValue<long>(out var tin) && e["tokens_out"] is JsonValue to && to.TryGetValue<long>(out var tout))
        {
            parts.Add($"{Num(tin)}/{Num(tout)} tok");
        }

        if (Cost(e) > 0)
        {
            parts.Add("$" + Cost(e).ToString("0.000", CultureInfo.InvariantCulture));
        }

        if (e["duration_ms"] is JsonValue d && d.TryGetValue<long>(out var ms))
        {
            parts.Add(StatusReport.Span(TimeSpan.FromMilliseconds(ms)));
        }

        if ((e["error"] ?? e["reason"])?.ToString() is { Length: > 0 } text)
        {
            parts.Add(text);
        }

        return parts.Count == 0 ? null : Clean(string.Join(" · ", parts), TextMax);
    }

    /// <summary>Untrusted text for the page: secrets masked, one line without control characters, cut.</summary>
    public static string Clean(string text, int max)
    {
        ArgumentNullException.ThrowIfNull(text);
        return StatusReport.Line(SecretMasker.Mask(text.Length > 8 * max ? text[..(8 * max)] : text), max);
    }

    /// <summary>An absolute https URL, or null: a recorded link never becomes `javascript:` or a relative path.</summary>
    public static string? SafeLink(string? url) =>
        url is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && !url.Any(char.IsControl)
            ? uri.AbsoluteUri
            : null;

    /// <summary>Statuses a closed issue may rest in: done, refused, or a proposal never taken up.</summary>
    public static readonly IReadOnlySet<string> Settled = new HashSet<string>(StringComparer.Ordinal) { "merged", "deployed", "rejected", "proposed" };

    public static string IssueUrl(string repo, int issue) => $"https://github.com/{repo}/issues/{Num(issue)}";

    public static string PrUrl(string repo, int pr) => $"https://github.com/{repo}/pull/{Num(pr)}";

    private static string StatusOf(StatusIssue issue) => issue.Statuses.Count switch
    {
        0 => "",
        1 => issue.Statuses[0],
        _ => "(several statuses)",
    };

    // a stage run names its model; label moves, commands and the UI's own events don't (EventReader.WithinDailyRuns)
    private static bool IsRun(JsonObject e) => e["model"] is JsonValue && e["outcome"]?.ToString() != "budget_exceeded";

    private static double Cost(JsonObject e) => e["cost_usd"] is JsonValue v && v.TryGetValue<double>(out var c) && c > 0 ? c : 0;

    private static int? IssueOf(JsonObject e) => e["issue"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;

    private static DateTimeOffset? Ts(JsonObject e) =>
        DateTimeOffset.TryParse(e["ts"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts) ? ts : null;

    private static int Rank(IReadOnlyList<string> order, string status)
    {
        for (var i = 0; i < order.Count; i++)
        {
            if (order[i] == status)
            {
                return i;
            }
        }

        return int.MaxValue;
    }

    private static string Num(long n) => n.ToString(CultureInfo.InvariantCulture);
}
