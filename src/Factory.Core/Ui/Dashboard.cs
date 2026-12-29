using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Core.Attention;
using Factory.Core.Notify;
using Factory.Core.Plans;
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
    /// <summary>budgets.yml circuit_breakers.stage_failure_rate_1h; 0 is no breaker.</summary>
    public double FailureRate1h { get; init; }

    /// <summary>budgets.yml circuit_breakers.min_runs_1h.</summary>
    public int MinRuns1h { get; init; } = 5;

    /// <summary>budgets.yml monthly_alert_at: the share of monthly_usd the page warns at.</summary>
    public double MonthlyAlertAt { get; init; } = 0.8;

    /// <summary>budgets.yml rate_limits.retry_after_minutes, resolved as the tick resolves it (ADR-078): the base pause after a throttle or crash.</summary>
    public TimeSpan RetryAfter { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>budgets.yml rate_limits.wip_refining: most tickets in refining or critique per product (the ETA's spec lane, ADR-159).</summary>
    public int WipRefining { get; init; }

    /// <summary>budgets.yml rate_limits.wip_in_dev: most tickets in design, in-dev or in-review per product (the ETA's dev lane, ADR-159).</summary>
    public int WipInDev { get; init; }

    /// <summary>From budgets.yml; a key it lacks (or renames) is 0, shown as no limit, never an error.</summary>
    public static DashboardLimits Parse(string budgetsYaml)
    {
        var budgets = BudgetsConfig.Parse(budgetsYaml);
        var spend = new YamlDotNet.Serialization.DeserializerBuilder()
            .WithNamingConvention(YamlDotNet.Serialization.NamingConventions.UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build()
            .Deserialize<Spend>(budgetsYaml) ?? new Spend();
        return new DashboardLimits(budgets.RateLimits.StageRunsPerDay, Math.Max(1, budgets.RateLimits.TickParallel), spend.PerTicketUsd, spend.MonthlyUsd)
        {
            FailureRate1h = budgets.CircuitBreakers.StageFailureRate1h,
            MinRuns1h = budgets.CircuitBreakers.MinRuns1h,
            MonthlyAlertAt = budgets.MonthlyAlertAt,
            RetryAfter = budgets.RateLimits.RetryAfter,
            WipRefining = budgets.RateLimits.WipRefining,
            WipInDev = budgets.RateLimits.WipInDev,
        };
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

    /// <summary>The product's name (ADR-060): every row, wait, run and event of the view carries it; "" when unnamed.</summary>
    public string Product { get; init; } = "";

    /// <summary>Daniel paused this product alone from the page (ADR-060).</summary>
    public bool ProductPaused { get; init; }

    /// <summary>The merge gate covers the product (attention.yml auto_merge): an approved PR waits for the gate, not for Daniel (ADR-151).</summary>
    public bool MergeGate { get; init; }
    public required DateTimeOffset Now { get; init; }
    public required IReadOnlyList<StatusIssue> Issues { get; init; }
    public IReadOnlyList<OpenPr> Prs { get; init; } = [];
    /// <summary>Recently closed issues: one closed in flight waits for Daniel only while an open ticket's plan needs it (ADR-045, ADR-181).</summary>
    public IReadOnlyList<StatusIssue> Closed { get; init; } = [];
    public required IReadOnlyList<JsonObject> Events { get; init; }

    /// <summary>Open issues in planned or ready that no scheduler lane will ever move (ADR-154, <c>Scheduler.Unclaimed</c>).</summary>
    public IReadOnlySet<int> Unclaimed { get; init; } = new HashSet<int>();

    /// <summary>Each open issue's dependencies, its plan's and its text's (ADR-079, ADR-155) together, for the delivery ETA (ADR-159).</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<int>> Dependencies { get; init; } = new Dictionary<int, IReadOnlyList<int>>();

    /// <summary>
    /// Each open issue's dependencies from its plan alone: only those need the other issue merged. A wait in the text ends
    /// when the other issue is closed, whatever its status (ADR-079).
    /// </summary>
    public IReadOnlyDictionary<int, IReadOnlyList<int>> PlanDependencies { get; init; } = new Dictionary<int, IReadOnlyList<int>>();

    /// <summary>What `Tick.Plan` makes of the open issues now: who runs next, and why the rest wait.</summary>
    public IReadOnlyList<TickStep> Plan { get; init; } = [];

    public IReadOnlyList<RunningStage> Running { get; init; } = [];

    /// <summary>
    /// Open issues whose lock another process holds now (ADR-119): a stage runs on them even when no tick lists it and its
    /// run file is quiet, as in a developer's checks after the model answered. The tick counts the same locks as busy slots.
    /// </summary>
    public IReadOnlySet<int> Locked { get; init; } = new HashSet<int>();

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

/// <summary>
/// Something that waits for Daniel. <see cref="Summary"/> is the crux in two or three sentences, why it
/// stopped and what Daniel decides (ADR-052); <see cref="Why"/> is the short reason the work rows show.
/// </summary>
public sealed record WaitItem(int Issue, string Title, string Kind, string Why, string Hint, string IssueUrl, int? Pr, string? PrUrl, string Summary = "", string Product = "")
{
    /// <summary>For a PR that waits for a merge: what to decide from (ADR-141); null when its approval recorded no card.</summary>
    public DecisionCard? Card { get; init; }

    /// <summary>The buttons that decide it here (ADR-174); null when it takes words, a merge or nothing. Set by `factory ui`.</summary>
    public WaitDecision? Decision { get; init; }

    /// <summary>The GitHub login that opened the issue, where the page's list gave it (ADR-161).</summary>
    public string? Author { get; init; }
}

/// <summary>
/// The decision card of a PR that waits for Daniel's merge (ADR-141). The reviewer's words
/// (<see cref="Review"/>) and the factory's own facts stay apart: <see cref="Held"/>, <see cref="Size"/> and
/// <see cref="Proof"/> come from code. <see cref="Full"/> is false for a PR with nothing special about it,
/// which the page shows in a sentence.
/// </summary>
public sealed record DecisionCard(ReviewCard Review, bool Full, string? Held, PrSize? Size, string Proof);

/// <summary>
/// One open issue as a work row: <c>running</c> (a stage runs on it), <c>due</c> (the tick starts it
/// at the next round), <c>you</c> (it waits for Daniel) or <c>waiting</c> (for something else, said in Why).
/// </summary>
public sealed record PipelineRow(
    int Issue, string Title, string Status, string State, string Why, DateTimeOffset? Since, string? Role,
    string IssueUrl, int? Pr, string? PrUrl, string? LangfuseUrl, double CostUsd, bool CanRun, bool CanStop,
    string? Last = null, DateTimeOffset? LastAt = null, string Product = "");

public sealed record LiveRunView(
    int? Issue, string Role, string Model, int Attempt, DateTimeOffset? Started, double Minutes, string? LastTool,
    long TokensIn, long TokensOut, double CostUsd, bool Running, bool Ended, IReadOnlyList<string> Tail, string Product = "");

public sealed record EventRow(DateTimeOffset? Ts, int? Issue, string Stage, string Outcome, string Actor, string? Move, string? Detail, string? LangfuseUrl, string Text = "", string Product = "");

/// <summary>
/// The factory at a glance, the page's first line: <c>paused</c> (Daniel paused it), <c>blocked</c>
/// (a brake or a silent tick keeps it from starting stages; Holds says which), <c>working</c> (a
/// stage runs) or <c>idle</c>. Warnings are what may block it soon, or went wrong lately.
/// </summary>
public sealed record Overall(string State, string Headline, IReadOnlyList<string> Holds, IReadOnlyList<string> Warnings, bool BreakerHolds = false)
{
    /// <summary>
    /// Why no more stages run (ADR-085): when slots of budgets.yml tick_parallel are free and nothing is
    /// due, what each issue in the pipeline waits for, in the factory's words, and whether any work is left.
    /// </summary>
    public IReadOnlyList<string> Why { get; init; } = [];
}

public sealed record Health(
    int RunsToday, int RunsPerDay, int Running, int Parallel, DateTimeOffset? LastEvent, DateTimeOffset? TickLogWritten,
    int Crashes24h, int Throttled24h, int Failed24h, double CostToday, double CostMonth, double MonthlyUsd, double PerTicketUsd);

public sealed record DashboardView(
    string Repo, DateTimeOffset Now, bool TickRunning, bool Paused, DateTimeOffset? GitHubRead, string? GitHubError,
    IReadOnlyList<WaitItem> WaitsForYou, IReadOnlyList<PipelineRow> Pipeline, IReadOnlyList<LiveRunView> Agents,
    IReadOnlyList<EventRow> Events, IReadOnlyList<string> TickLog, Health Health, Overall Overall)
{
    /// <summary>The factory's own friction issues and factory-ops PRs of the last week (ADR-057), from the event log; set by `factory ui`.</summary>
    public IReadOnlyList<global::Factory.Core.Friction.FrictionRow> Friction { get; init; } = [];

    /// <summary>The product's last deploy (ADR-062), or null when it has none.</summary>
    public DeployView? Deploy { get; init; }

    /// <summary>The products the view shows (ADR-060), for the page's switcher.</summary>
    public IReadOnlyList<ProductView> Products { get; init; } = [];

    /// <summary>The inbox's brief on what needs Daniel across the products (ADR-080), or null with nothing waiting; set by `factory ui`.</summary>
    public Chat.InboxBriefView? Brief { get; init; }

    /// <summary>How long the open automated queue takes, p50 to p75 (ADR-159): this product's, or the whole factory's for several.</summary>
    public DeliveryEtaView? Eta { get; init; }
}

/// <summary>
/// The last deploy of the product: <c>deployed</c> (live and healthy), <c>failed</c> (a bug was opened, production as
/// before), <c>error</c> (Railway or the sandbox failed) or <c>rollback_failed</c> (production may be broken; Daniel's).
/// </summary>
public sealed record DeployView(string Sha, string State, string Phase, DateTimeOffset? At, IReadOnlyList<int> Issues, int? BugIssue, string? BugUrl, string Text);

/// <summary>One product on the page (ADR-060): its repo, whether Daniel paused it, what of it waits for him, its tickets, and what went wrong reading its GitHub.</summary>
public sealed record ProductView(string Name, string Repo, bool Paused, int WaitsForYou, int Tickets, string? GitHubError)
{
    /// <summary>This product's delivery ETA (ADR-159), its tickets alone with the whole tick_parallel.</summary>
    public DeliveryEtaView? Eta { get; init; }
}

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
        // a stage the tick's list leaves out still runs while its run file grows: the tick before a pull
        // finishes its stages but no longer lists them (ADR-089), and a stage started by hand never did
        foreach (var r in input.Runs.Where(r => !r.Ended && r.Issue is not null && r.Started is not null && input.Now - r.LastWrite < Quiet))
        {
            running.TryAdd(r.Issue!.Value, new RunningStage(r.Issue.Value, r.Role, r.Started!.Value, input.Product));
        }

        // ADR-119: a held issue lock is a stage at work, its checks included; its role and start are its last run's
        foreach (var n in input.Locked.Where(n => !running.ContainsKey(n)))
        {
            var last = input.Runs.Where(r => r.Issue == n && r.Started is not null).MaxBy(r => r.Started);
            var ev = byIssue.GetValueOrDefault(n)?.LastOrDefault(e => e["model"] is JsonValue && e["stage"] is JsonValue);
            running[n] = new RunningStage(n, last?.Role ?? ev?["stage"]?.ToString() ?? "stage",
                last?.Started ?? (ev is null ? null : Ts(ev)) ?? input.Now, input.Product);
        }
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
            var you = ForYou(issue, events, pr, repo, input.MergeGate);
            if (you is not null)
            {
                waits.Add(you with { Title = title, Author = issue.Author });
            }

            if (issue.Statuses.Count == 0)
            {
                continue;   // not in the pipeline: a plan's milestone note, a question, an idea
            }

            var step = plan.GetValueOrDefault(issue.Number);
            var run = running.GetValueOrDefault(issue.Number);
            var last = events.LastOrDefault(e => !IsNoise(e));
            var (state, why) = run is not null ? ("running", $"{run.Role} runs, for {StatusReport.Span(input.Now - run.Since)}")
                : you is not null ? ("you", you.Why)
                : step?.Role is { } role ? ("due", input.Paused ? $"{role} starts once the factory is resumed" : input.ProductPaused ? $"{role} starts once {input.Product} is resumed" : $"{role} starts at the next round ({step.Reason})")
                : ("waiting", step is not null ? Clean(step.Reason, TextMax) : input.Unclaimed.Contains(issue.Number) ? UnclaimedWhy : Idle(status));
            rows.Add(new PipelineRow(
                issue.Number, title, status, state, why,
                events.LastOrDefault(e => e["to_status"]?.ToString() == status) is { } moved ? Ts(moved) : null,
                run?.Role,
                IssueUrl(repo, issue.Number), pr, pr is { } n ? PrUrl(repo, n) : null,
                events.Select(e => SafeLink(e["langfuse_url"]?.ToString())).LastOrDefault(u => u is not null),
                events.Sum(Cost),
                // a run asked from the UI goes through the tick: only where a tick role leaves the status
                CanRun: run is null && step is not null && issue.Statuses.Count == 1,
                CanStop: run is not null,
                Last: last is null ? null : Say(last),
                LastAt: last is null ? null : Ts(last),
                Product: input.Product));
        }

        // a closed issue still in a status the work goes on from: the tick reads open issues only, so
        // nothing moves it, and every ticket whose plan depends on it waits (ADR-045). With no such ticket
        // it is simply closed, and nothing waits for Daniel (ADR-181)
        var held = input.Issues.Where(i => i.Statuses is [var s] && BeforeBuild.Contains(s))
            .SelectMany(i => (input.PlanDependencies.GetValueOrDefault(i.Number) ?? []).Select(d => (On: d, i.Number)))
            .ToLookup(x => x.On, x => x.Number);
        foreach (var issue in input.Closed.Where(i => i.Statuses is [var s] && !Settled.Contains(s)).OrderBy(i => i.Number))
        {
            var status = issue.Statuses[0];
            // a deploy whose rollback failed moved it here (ADR-062): production may be broken
            if (status == "needs-human" && byIssue.GetValueOrDefault(issue.Number)?.LastOrDefault(e => e["to_status"] is JsonValue) is { } moved
                && moved["stage"]?.ToString() == Deploy.DeployRun.Stage && moved["outcome"]?.ToString() == Deploy.DeployRun.OnRollbackFailed)
            {
                waits.Add(new WaitItem(issue.Number, Clean(issue.Title, TitleMax), "deploy",
                    Clean("its deploy failed in production and the rollback failed: " + (moved["reason"]?.ToString() ?? "see the issue"), TextMax),
                    "fix production in Railway, then /approve · /reject <reason>", IssueUrl(repo, issue.Number), PrOf(issue.Number), PrOf(issue.Number) is { } p ? PrUrl(repo, p) : null,
                    Clean(moved["summary"]?.ToString() ?? HumanBrief.RollbackFailed(moved["head_sha"]?.ToString() ?? "?", "see the issue"), SummaryMax))
                { Author = issue.Author });
                continue;
            }

            if (!held.Contains(issue.Number))
            {
                continue;
            }

            var who = string.Join(", ", held[issue.Number].Order().Select(n => "#" + Num(n)));
            waits.Add(new WaitItem(issue.Number, Clean(issue.Title, TitleMax), "closed",
                Clean($"closed with status:{status}: the tick doesn't move closed issues, so {who} can't start", TextMax),
                "its work is on main: set status:merged · otherwise reopen it, or set status:rejected",
                IssueUrl(repo, issue.Number), null, null,
                Clean($"It was closed while still in status:{status}, and the tick moves only open issues, so what depends on it can't start: {who}. "
                    + "If its work is on main, set status:merged; otherwise reopen it or set status:rejected.", SummaryMax))
            { Author = issue.Author });
        }

        var agents = input.Runs
            .Where(r => r.Started is not null)
            .OrderByDescending(r => r.Started)
            .Select(r =>
            {
                var live = !r.Ended && (r.Issue is { } n && running.ContainsKey(n) || input.Now - r.LastWrite < Quiet);
                return new LiveRunView(r.Issue, r.Role, r.Model, r.Attempt, r.Started,
                    Math.Round(((live ? input.Now : r.LastWrite) - r.Started!.Value).TotalMinutes, 1),
                    r.LastTool, r.TokensIn, r.TokensOut, Math.Round(r.CostUsd, 4), live, r.Ended, r.Tail, input.Product);
            })
            .ToList();

        var today = new DateTimeOffset(input.Now.UtcDateTime.Date, TimeSpan.Zero);
        var month = new DateTimeOffset(input.Now.Year, input.Now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var day = mine.Where(e => Ts(e) is { } t && t >= input.Now.AddDays(-1)).ToList();
        var health = new Health(
            RunsToday: RunsToday(input.Events, input.Now),   // ADR-093: the daily limit counts every product's runs, the inbox brief's too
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

        var shown = mine.TakeLast(EventsShown).Select(e => EventRowOf(e, input.Product)).Reverse().ToList();

        var githubError = input.GitHubError is null ? null : Clean(input.GitHubError, TextMax);
        var deploy = LastDeploy(mine, repo);
        var overall = Summarize(input, rows, waits.Count, githubError);
        if (deploy is { State: "failed" or "rollback_failed" })
        {
            overall = overall with { Warnings = [.. overall.Warnings, "last deploy: " + deploy.Text] };
        }

        var eta = DeliveryEta.Product(input.Events, EtaScopeOf(input, waits), input.Limits, input.Now);
        return new DashboardView(repo, input.Now, input.TickRunning, input.Paused, input.GitHubRead, githubError,
            [.. waits.OrderBy(w => w.Issue).Select(w => w with { Product = input.Product })], rows, agents, shown,
            [.. input.TickLog.TakeLast(LogLines).Select(l => Clean(l, 400))], health, overall)
        {
            Deploy = deploy,
            Products = [new ProductView(input.Product, repo, input.ProductPaused, waits.Count, rows.Count, githubError) { Eta = eta }],
            Eta = eta,
        };
    }

    /// <summary>What the delivery ETA reads of one product (ADR-159): its open issues, their dependencies, and what waits for Daniel.</summary>
    private static EtaScope EtaScopeOf(DashboardInput input, IEnumerable<WaitItem> waits) => new(input.Repo, input.Issues)
    {
        Dependencies = input.Dependencies,
        Unclaimed = input.Unclaimed,
        WaitingForYou = waits.Select(w => w.Issue).ToHashSet(),
    };

    /// <summary>The newest deploy's events, one commit and one outcome, as one view (ADR-062).</summary>
    public static DeployView? LastDeploy(IReadOnlyList<JsonObject> events, string repo)
    {
        ArgumentNullException.ThrowIfNull(events);
        var last = events.LastOrDefault(e => e["stage"]?.ToString() == Deploy.DeployRun.Stage && e["head_sha"] is JsonValue);
        if (last is null)
        {
            return null;
        }

        var sha = last["head_sha"]!.ToString();
        var outcome = last["outcome"]?.ToString() ?? "";
        var same = events.Where(e => e["stage"]?.ToString() == Deploy.DeployRun.Stage && e["head_sha"]?.ToString() == sha && e["outcome"]?.ToString() == outcome).ToList();
        var state = outcome switch
        {
            Deploy.DeployRun.OnHealthy => "deployed",
            Deploy.DeployRun.OnFailed => "failed",
            Deploy.DeployRun.OnRollbackFailed => "rollback_failed",
            _ => "error",
        };
        var bug = last["deploy"]?["bug_issue"] is JsonValue b && b.TryGetValue<int>(out var n) ? n : (int?)null;
        var short7 = Deploy.DeployRun.ShortSha(sha);
        var text = Clean(last["reason"]?.ToString() ?? short7 + ": " + outcome, TextMax);
        return new DeployView(Clean(short7, 12), state, Clean(last["deploy"]?["phase"]?.ToString() ?? "?", 20), Ts(last),
            [.. same.Select(IssueOf).OfType<int>().Distinct().Order()], bug, bug is { } i ? IssueUrl(repo, i) : null, text);
    }

    /// <summary>The repo of an event that is about the whole factory, not one product: a pause or resume of all of it (ADR-060).</summary>
    public const string FactoryWide = "";

    /// <summary>
    /// Every product on one page (ADR-060): each product's view as <see cref="Build"/> makes it, every
    /// row, wait, run and event marked with its product, put together. What waits for Daniel lists every
    /// product's; the tickets keep the board's status order; the events and runs are newest first, with
    /// the factory-wide events (<see cref="FactoryWide"/>) among them. The health counts every product's
    /// runs and spend, and the overall state judges the brakes as the tick does, across all of them; a
    /// paused product is a warning. The inputs share the events, the tick's state and log, and the limits.
    /// </summary>
    public static DashboardView BuildAll(IReadOnlyList<DashboardInput> products)
    {
        ArgumentNullException.ThrowIfNull(products);
        if (products.Count == 0)
        {
            throw new ArgumentException("the page needs at least one product", nameof(products));
        }

        var views = products.Select(p => (Input: p, View: Build(p))).ToList();
        var first = products[0];
        var waits = views.SelectMany(x => x.View.WaitsForYou).ToList();
        // a stable sort: within a status, the products keep their order and each its issue order
        var rows = views.SelectMany(x => x.View.Pipeline).OrderBy(r => Rank(first.StatusOrder, r.Status)).ToList();
        var agents = views.SelectMany(x => x.View.Agents).OrderByDescending(a => a.Started).ToList();
        var events = views.SelectMany(x => x.View.Events)
            .Concat(first.Events.Where(e => e["repo"]?.ToString() == FactoryWide).TakeLast(EventsShown).Select(e => EventRowOf(e, "")))
            .OrderByDescending(e => e.Ts ?? DateTimeOffset.MinValue)
            .Take(EventsShown)
            .ToList();
        var hs = views.Select(x => x.View.Health).ToList();
        var health = hs[0] with
        {
            RunsToday = hs[0].RunsToday,   // already every product's (ADR-093)
            Running = hs.Sum(h => h.Running),
            LastEvent = hs.Max(h => h.LastEvent),
            Crashes24h = hs.Sum(h => h.Crashes24h),
            Throttled24h = hs.Sum(h => h.Throttled24h),
            Failed24h = hs.Sum(h => h.Failed24h),
            CostToday = Math.Round(hs.Sum(h => h.CostToday), 4),
            CostMonth = Math.Round(hs.Sum(h => h.CostMonth), 4),
        };
        var errors = views.Where(x => x.View.GitHubError is not null).Select(x => $"{x.Input.Product}: {x.View.GitHubError}").ToList();
        var githubError = errors.Count == 0 ? null : Clean(string.Join("; ", errors), TextMax);
        var overall = Summarize(first, rows, waits.Count, githubError);
        var paused = products.Where(p => p.ProductPaused && !first.Paused).Select(p => $"{p.Product} is paused: nothing new starts on it until you resume it").ToList();
        if (paused.Count > 0)
        {
            overall = overall with { Warnings = [.. paused, .. overall.Warnings] };
        }

        // ADR-062: each product's failed deploy stays a warning, named; the page shows the newest deploy
        var deploys = views.Where(x => x.View.Deploy is { State: "failed" or "rollback_failed" })
            .Select(x => products.Count == 1 ? "last deploy: " + x.View.Deploy!.Text : $"{x.Input.Product}: last deploy: {x.View.Deploy!.Text}").ToList();
        if (deploys.Count > 0)
        {
            overall = overall with { Warnings = [.. overall.Warnings, .. deploys] };
        }

        return new DashboardView(products.Count == 1 ? first.Repo : "", first.Now, first.TickRunning, first.Paused,
            products.Any(p => p.GitHubRead is null) ? null : products.Min(p => p.GitHubRead), githubError,
            waits, rows, agents, events, views[0].View.TickLog, health, overall)
        {
            Deploy = views.Select(x => x.View.Deploy).OfType<DeployView>().OrderByDescending(d => d.At ?? DateTimeOffset.MinValue).FirstOrDefault(),
            Products = [.. views.SelectMany(x => x.View.Products)],
            Eta = products.Count == 1 ? views[0].View.Eta
                : DeliveryEta.Whole(first.Events, [.. views.Select(x => EtaScopeOf(x.Input, x.View.WaitsForYou))], first.Limits, first.Now),
        };
    }

    private static EventRow EventRowOf(JsonObject e, string product) => new(
        Ts(e), IssueOf(e), Clean(e["stage"]?.ToString() ?? "?", 40), Clean(e["outcome"]?.ToString() ?? "?", 40),
        Clean(e["actor"]?.ToString() ?? "?", 40),
        e["from_status"] is JsonValue && e["to_status"] is JsonValue ? Clean($"{e["from_status"]} → {e["to_status"]}", 80) : null,
        Detail(e), SafeLink(e["langfuse_url"]?.ToString()), Say(e), product);

    /// <summary>A tick log older than this means the tick isn't running: its cron line runs it every two minutes.</summary>
    public static readonly TimeSpan TickSilent = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Paused, blocked, working or idle, and why. The holds are the ones the tick itself applies
    /// (ADR-040: stage_runs_per_day, monthly_usd, the failure-rate breaker), counted over all
    /// products' events as the tick counts them, plus a tick that has stopped writing its log.
    /// </summary>
    private static Overall Summarize(DashboardInput input, List<PipelineRow> rows, int forYou, string? githubError)
    {
        var all = input.Events;
        var limits = input.Limits;
        var now = input.Now;
        var holds = new List<string>();
        var warnings = new List<string>();

        if (input.TickLogWritten is { } written && now - written > TickSilent)
        {
            holds.Add($"the tick hasn't written its log for {StatusReport.Span(now - written)}: is its cron line on? (crontab -l on the VPS)");
        }
        else if (input.TickLogWritten is null)
        {
            warnings.Add("no tick.log yet: the tick hasn't run on this machine");
        }

        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var runsToday = RunsToday(all, now);
        if (limits.StageRunsPerDay > 0)
        {
            if (runsToday >= limits.StageRunsPerDay)
            {
                holds.Add($"{Num(runsToday)} of {Num(limits.StageRunsPerDay)} stage runs today (budgets.yml stage_runs_per_day): nothing starts until 00:00 UTC");
            }
            else if (runsToday >= 0.8 * limits.StageRunsPerDay)
            {
                warnings.Add($"{Num(runsToday)} of {Num(limits.StageRunsPerDay)} stage runs today: the daily limit is near");
            }
        }

        if (limits.MonthlyUsd > 0)
        {
            var spent = Spend.Month(all, now);
            if (spent >= limits.MonthlyUsd)
            {
                holds.Add($"this month's estimated spend {Usd(spent)} reached budgets.yml monthly_usd {Usd(limits.MonthlyUsd)}: nothing starts until next month");
            }
            else if (limits.MonthlyAlertAt > 0 && spent >= limits.MonthlyAlertAt * limits.MonthlyUsd)
            {
                warnings.Add($"this month's estimated spend is {Usd(spent)} of {Usd(limits.MonthlyUsd)}");
            }
        }

        var breaker = false;
        if (limits.FailureRate1h > 0)
        {
            var rate = Spend.LastHour(all, now);
            if (rate.Runs >= Math.Max(1, limits.MinRuns1h) && rate.Rate > limits.FailureRate1h)
            {
                breaker = true;
                holds.Add($"runs on {Num(rate.Failures)} issue(s) failed or crashed in the last hour's {Num(rate.Runs)} stage runs: the breaker starts nothing until the rate drops");
            }
        }

        if (githubError is not null)
        {
            warnings.Add("GitHub wasn't read: " + githubError);
        }

        // ADR-154: planned or ready, but outside every lane; without this line they wait in silence
        var unclaimed = rows.Where(r => r.Why == UnclaimedWhy).Select(r => $"{(r.Product.Length > 0 ? r.Product + " " : "")}#{Num(r.Issue)}").ToList();
        if (unclaimed.Count > 0)
        {
            warnings.Add($"nothing picks up {string.Join(", ", unclaimed.Take(WhyMax))}{(unclaimed.Count > WhyMax ? $" and {Num(unclaimed.Count - WhyMax)} more" : "")}: in no plan and never accepted by triage");
        }

        var running = rows.Count(r => r.State == "running");
        var due = rows.Count(r => r.State == "due");
        var waiting = forYou > 0 ? $"; {Num(forYou)} wait{(forYou == 1 ? "s" : "")} for you" : "";
        var (state, headline) =
            input.Paused ? ("paused", running > 0 ? $"Paused: nothing new starts; {Num(running)} running stage{Plural(running)} finish{(running == 1 ? "es" : "")}" : "Paused: nothing new starts until you resume")
            : holds.Count > 0 ? ("blocked", "Blocked: nothing new starts" + (running > 0 ? $"; {Num(running)} running stage{Plural(running)} finish{(running == 1 ? "es" : "")}" : ""))
            : running > 0 ? ("working", $"Working: {Num(running)} stage{Plural(running)} running" + (due > 0 ? $", {Num(due)} due next" : "") + waiting)
            : due > 0 ? ("idle", $"Idle: {Num(due)} stage{Plural(due)} start{(due == 1 ? "s" : "")} at the next round" + waiting)
            : ("idle", "Idle: nothing to run" + waiting);
        return new Overall(state, headline, holds, warnings, breaker) { Why = state is "idle" or "working" && due == 0 && running < Math.Max(1, limits.TickParallel) ? IdleWhy(rows, running, limits.TickParallel) : [] };
    }

    /// <summary>The most issues <see cref="IdleWhy"/> names; the rest are counted.</summary>
    public const int WhyMax = 8;

    /// <summary>
    /// Why the free slots stay free (ADR-085): the free slot count, then each issue that isn't running
    /// and what it waits for (Daniel first), or that no issue is in the pipeline at all.
    /// </summary>
    public static IReadOnlyList<string> IdleWhy(IReadOnlyList<PipelineRow> rows, int running, int parallel)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var free = Math.Max(1, parallel) - running;
        var waiting = rows.Where(r => r.State is "waiting" or "you" && r.Status != "rejected")   // a rejected issue goes nowhere: it waits for nothing
            .OrderBy(r => r.State == "you" ? 0 : 1).ThenBy(r => r.Product, StringComparer.Ordinal).ThenBy(r => r.Issue)
            .ToList();
        var why = new List<string>
        {
            waiting.Count == 0
                ? $"{Num(free)} of {Num(Math.Max(1, parallel))} slots free and no issue in the pipeline: new work starts from an idea or an approved plan"
                : $"{Num(free)} of {Num(Math.Max(1, parallel))} slots free: every issue in the pipeline waits for something",
        };
        why.AddRange(waiting.Take(WhyMax).Select(r =>
            $"{(r.Product.Length > 0 ? r.Product + " " : "")}#{Num(r.Issue)} ({r.Status}): {(r.State == "you" ? "waits for you: " : "")}{r.Why}"));
        if (waiting.Count > WhyMax)
        {
            why.Add($"and {Num(waiting.Count - WhyMax)} more");
        }

        return why;
    }

    /// <summary>One event in plain words, for a person: who did what, and where the issue went.</summary>
    public static string Say(JsonObject e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var stage = e["stage"]?.ToString() ?? "?";
        var outcome = e["outcome"]?.ToString() ?? "?";
        var actor = e["actor"]?.ToString() ?? stage;
        var to = e["to_status"]?.ToString();
        var from = e["from_status"]?.ToString();
        var pr = e["pr"] is JsonValue p && p.TryGetValue<int>(out var n) ? $"PR #{Num(n)}" : "its PR";
        var text = (e["error"] ?? e["reason"])?.ToString() is { Length: > 0 } t ? t : null;
        var who = Role(stage);
        var said = (stage, outcome) switch
        {
            (Tick.Ui, Tick.RunRequested) => "you asked to run it now (UI)",
            (Tick.Ui, "stop_requested") => "you asked to stop its run (UI)",
            (Tick.Ui, "paused") => "you paused the factory (UI)",
            (Tick.Ui, "resumed") => "you resumed the factory (UI)",
            (Tick.Ui, Spend.BreakerReset) => "you reset the failure-rate breaker (UI): it counts runs from here",
            (Tick.Ui, "product_paused") => "you paused this product (UI)",
            (Tick.Ui, "product_resumed") => "you resumed this product (UI)",
            (_, Tick.Stopped) => $"{who} was stopped from the UI",
            ("injection_gate", "clean") => "the injection gate found nothing",
            ("injection_gate", _) => $"the injection gate: {outcome}",
            ("schedule", _) => "the scheduler picked it up",
            ("merge", "pr_merged") => $"{pr} was merged",
            (Deploy.DeployRun.Stage, Deploy.DeployRun.OnHealthy) => "deployed to production",
            (Deploy.DeployRun.Stage, Deploy.DeployRun.OnFailed) => "its deploy failed; production runs what it ran before",
            (Deploy.DeployRun.Stage, Deploy.DeployRun.OnError) => "its deploy didn't run (Railway or the sandbox)" + (text is null ? "" : ": " + text),
            (Deploy.DeployRun.Stage, Deploy.DeployRun.OnRollbackFailed) => "its deploy failed and the rollback failed",
            ("command", _) when e["reason"]?.ToString() == Commands.CommandHandler.MvpDefaultReason => "the factory took the recommended option for you (MVP default)",
            ("command", _) when e["started_by"]?.ToString() == EventLog.ByUi => $"you decided /{outcome} in the panel's chat",
            ("command", _) => $"{actor} typed /{outcome}",
            (Chat.IssueChat.Role, Chat.IssueChat.Replied) => "the issue chat answered you",
            (Chat.IssueChat.Role, Chat.IssueChat.Failed) => "the issue chat gave no answer" + (text is null ? "" : ": " + text),
            (Chat.IssueChat.Role, Chat.IssueChat.Refused) => "a chat turn didn't run" + (text is null ? "" : ": " + text),
            (Chat.IssueChat.Role, _) when outcome.StartsWith(Chat.IssueChat.GatePrefix, StringComparison.Ordinal) =>
                $"the issue chat's injection gate: {outcome[Chat.IssueChat.GatePrefix.Length..]}",
            (Chat.IdeaChat.Role, Chat.IssueChat.Replied) => "the idea chat answered you",
            (Chat.IdeaChat.Role, Chat.IssueChat.Failed) => "the idea chat gave no answer" + (text is null ? "" : ": " + text),
            (Chat.IdeaChat.Role, Chat.IssueChat.Refused) => "an idea chat turn didn't run" + (text is null ? "" : ": " + text),
            (Chat.IdeaChat.Role, _) when outcome.StartsWith(Chat.IssueChat.GatePrefix, StringComparison.Ordinal) =>
                $"the idea chat's injection gate: {outcome[Chat.IssueChat.GatePrefix.Length..]}",
            (Chat.Inbox.BriefRole, Chat.IssueChat.Replied) => "the inbox wrote its brief",
            (Chat.Inbox.BriefRole, Chat.IssueChat.Failed) => "the inbox's brief wasn't written" + (text is null ? "" : ": " + text),
            (Chat.Inbox.BriefRole, Chat.IssueChat.Refused) => "the inbox's brief didn't run" + (text is null ? "" : ": " + text),
            (Chat.Inbox.ChatRole, Chat.IssueChat.Replied) => "the inbox chat answered you",
            (Chat.Inbox.ChatRole, Chat.IssueChat.Failed) => "the inbox chat gave no answer" + (text is null ? "" : ": " + text),
            (Chat.Inbox.ChatRole, Chat.IssueChat.Refused) => "an inbox chat turn didn't run" + (text is null ? "" : ": " + text),
            (Chat.Inbox.BriefRole or Chat.Inbox.ChatRole, _) when outcome.StartsWith(Chat.IssueChat.GatePrefix, StringComparison.Ordinal) =>
                $"the inbox's injection gate: {outcome[Chat.IssueChat.GatePrefix.Length..]}",
            (Plans.IdeaPlan.IntakeStage, _) when e["to_status"]?.ToString() == "planned" => "you accepted a drafted idea in the panel, for refinement",
            (Plans.IdeaPlan.IntakeStage, _) => "you opened a new idea in the panel",
            (Spend.TickStage, _) => "the tick: " + (text ?? outcome),
            (_, "done") => $"{who} finished",
            (_, "pr_opened") => $"{who} opened {pr}",
            (_, Tick.Approved) => $"{who} approved",
            (_, "changes") => $"{who} asked for changes",
            (_, "escalate") => $"{who} asked you a question",
            (_, Tick.FailedRun) => $"{who} failed" + (text is null ? "" : ": " + text),
            (_, Tick.Crashed) => $"{who} crashed" + (text is null ? "" : ": " + text),
            (_, "no_output") => $"{who} gave no valid answer",
            (_, Spend.TicketOutcome) => "the ticket reached its budget (budgets.yml per_ticket_usd)",
            (_, "budget_exceeded") => $"{who} didn't start: the daily run limit is reached",
            _ => $"{who}: {outcome.Replace('_', ' ')}",
        };
        if (to is not null && from is not null)
        {
            said += $" ({from} → {to})";
        }
        else if (to is not null)
        {
            said += $" (→ {to})";
        }

        return Clean(said, TextMax);
    }

    /// <summary>A role as a person reads it: spec_critic → the spec critic.</summary>
    private static string Role(string stage) => "the " + stage.Replace('_', ' ');

    /// <summary>An event that says nothing about where the ticket stands: a clean injection gate, the tick's note that it waits.</summary>
    private static bool IsNoise(JsonObject e) =>
        (e["stage"]?.ToString() == "injection_gate" && e["outcome"]?.ToString() == "clean")
        || e["stage"]?.ToString() == Spend.TickStage;

    private static string Plural(int n) => n == 1 ? "" : "s";

    private static string Usd(double usd) => "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>What an issue waits on Daniel for, and what to type; null when it doesn't.</summary>
    private static WaitItem? ForYou(StatusIssue issue, List<JsonObject> events, int? pr, string repo, bool mergeGate)
    {
        var url = IssueUrl(repo, issue.Number);
        var prUrl = pr is { } n ? PrUrl(repo, n) : null;
        var last = events.LastOrDefault(Tick.IsLastWord);
        if (issue.Statuses is ["needs-human"])
        {
            var lastMove = events.LastOrDefault(e => e["to_status"] is JsonValue);
            var moved = lastMove?["to_status"]?.ToString() == "needs-human" ? lastMove : null;
            var origin = moved?["from_status"]?.ToString();
            var plan = issue.Title.StartsWith("Plan for ", StringComparison.Ordinal);
            // ADR-061: the plan critic approved an idea's plan; it waits for Daniel's decision
            if (origin == IdeaPlan.ReviewStatus && moved?["stage"]?.ToString() == IdeaPlan.CriticRole && moved["outcome"]?.ToString() == Tick.Approved)
            {
                return new WaitItem(issue.Number, "", "plan", "the plan critic approved this idea's plan", "/approve · /answer <what to change> · /reject <reason>",
                    url, pr, prUrl, IdeaPlanSummary);
            }

            var hint = plan ? "/approve · /reject <reason>"
                : origin is null ? "/reject <reason> (no recorded origin)"
                : moved is not null && Metrics.IsRequiredApproval(moved) ? "/approve · /answer <what to change> · /reject <reason>"   // a finished design
                : origin == "critique" ? "/approve (accept the spec) · /answer <text> · /reject <reason>"
                : "/answer <text> · /pick <n> · /reject <reason>";
            var why = (last?["error"] ?? last?["reason"])?.ToString() is { Length: > 0 } error
                ? Clean(error, TextMax)
                : plan ? "a plan waits for your approval"
                : origin is not null ? Clean($"{events.Last(e => e["to_status"] is JsonValue)["stage"]} escalated from {origin}: see the issue's last comment", TextMax)
                : "an escalation: see the issue's last comment";
            return new WaitItem(issue.Number, "", plan ? "plan" : "escalation", why, hint, url, pr, prUrl,
                plan ? PlanSummary : Summary(moved, events, issue, pr));
        }

        if (!mergeGate && issue.Statuses is ["in-review"] && last is not null && last["stage"]?.ToString() == "reviewer" && last["outcome"]?.ToString() == Tick.Approved)
        {
            return new WaitItem(issue.Number, "", "merge", "the review approved its PR", pr is null ? "merge its PR on GitHub" : $"merge PR #{Num(pr.Value)} on GitHub", url, pr, prUrl,
                $"The reviewer approved {PrName(pr)} and it waits for a merge. Read the review and merge it on GitHub if you agree.")
            {
                Card = Card(last, null),
            };
        }

        if (issue.Statuses is ["ready-to-merge"] && issue.Labels.Contains("attention:needs-human", StringComparer.Ordinal))
        {
            // a review loop that ran out without a blocker held it (ADR-053): its own sentence
            if (events.LastOrDefault(e => e["to_status"]?.ToString() == "ready-to-merge") is { } held
                && held["outcome"]?.ToString() == IssueStage.RoundsOutOutcome
                && held["summary"] is JsonValue s && s.TryGetValue<string>(out var said) && !string.IsNullOrWhiteSpace(said))
            {
                return new WaitItem(issue.Number, "", "merge", "the review rounds ran out without a blocker",
                    pr is null ? "merge its PR yourself" : $"merge PR #{Num(pr.Value)} yourself", url, pr, prUrl, Clean(said, SummaryMax));
            }

            var reason = events.LastOrDefault(e => e["reason"] is JsonValue)?["reason"]?.ToString();
            return new WaitItem(issue.Number, "", "merge", "the merge gate held its PR for you: " + Clean(reason ?? "see the PR", TextMax),
                pr is null ? "merge its PR yourself" : $"merge PR #{Num(pr.Value)} yourself", url, pr, prUrl,
                Clean($"The merge gate held {PrName(pr)} for you instead of merging it: {Clean(reason ?? "see the PR", HumanBrief.ReasonMax)}. "
                    + "Read the PR and merge it yourself if you agree, or remove attention:needs-human to have the gate ask again.", SummaryMax))
            {
                Card = Card(events.LastOrDefault(e => e["stage"]?.ToString() == "reviewer"),
                    events.LastOrDefault(e => e["stage"]?.ToString() == MergeGate.EventStage && e["outcome"]?.ToString() == MergeGate.OnHold)),
            };
        }

        return null;
    }

    /// <summary>
    /// The card of the review's last word (ADR-141), only when it is an approval that recorded one and, for a
    /// held PR, of the very commit the gate held: a card about other code would mislead.
    /// </summary>
    private static DecisionCard? Card(JsonObject? approval, JsonObject? hold)
    {
        if (approval?["outcome"]?.ToString() != Tick.Approved || ReviewCard.Read(approval) is not { } review
            || approval["head_sha"]?.ToString() is not { Length: > 0 } sha || (hold is not null && hold["head_sha"]?.ToString() != sha))
        {
            return null;
        }

        var full = hold?["risk_tier"]?.ToString() == "high" || review.Recommendation != ReviewCard.Merge
            || review.Departures.Count + review.Dangers.Count + review.NotWorkingYet.Count > 0;
        return new DecisionCard(review, full, hold?["reason"]?.ToString() is { } reason ? Clean(reason, TextMax) : null, PrSize.Read(hold),
            $"{Num(review.CriteriaMet)} acceptance criteri{(review.CriteriaMet == 1 ? "on" : "a")} met, reviewed at {MergeGate.ShortSha(sha)}");
    }

    /// <summary>How long a wait's summary may be on the page: event.schema.json's limit for <c>summary</c>.</summary>
    public const int SummaryMax = HumanBrief.Stored;

    private const string PlanSummary =
        "A plan waits for your approval. Read its milestones and tickets on the issue, then /approve to create the tickets or /reject with what to change.";

    private const string IdeaPlanSummary =
        "The plan critic approved the plan for your idea. Read the milestone and its tickets in the planner's last comment, then /approve to create the tickets, /answer with what to change to have it planned again, or /reject.";

    /// <summary>
    /// Why an issue in needs-human stopped and what Daniel decides (ADR-052): the summary its move to
    /// needs-human recorded (the stage's own brief, or the factory's sentence), or, for a move recorded
    /// before ADR-052 or by a writer that records none, a sentence made from the move's outcome.
    /// </summary>
    private static string Summary(JsonObject? moved, List<JsonObject> events, StatusIssue issue, int? pr)
    {
        if (moved is null)
        {
            return "It is in status:needs-human, but the factory recorded no move there, so it doesn't know why. "
                + "Read the issue's last comments; without a recorded origin only /reject can move it.";
        }

        var stage = Clean(moved["stage"]?.ToString() ?? "stage", 40);
        if (moved["outcome"]?.ToString() == IssueStage.NoOutputOutcome && RunError(moved, events) is { } error)
        {
            // Rebuilt from the run's own error, so a move recorded before the cause was named shows it too.
            return HumanBrief.NoOutput(stage, error);
        }

        if (moved["summary"] is JsonValue v && v.TryGetValue<string>(out var recorded) && !string.IsNullOrWhiteSpace(recorded))
        {
            return Clean(recorded, SummaryMax);
        }

        var reason = moved["reason"]?.ToString();
        return (moved["outcome"]?.ToString() ?? "") switch
        {
            "escalate" when RoundsRanOut(moved, events, issue) =>
                $"The {HumanBrief.Name(stage)} still asked for changes when its rounds ran out (budgets.yml loops), so the factory stopped the loop. "
                + "Its last comment lists what remains: decide whether that is worth more rounds (/answer) or end it (/reject).",
            "escalate" => HumanBrief.Escalated(stage, null),
            IssueStage.NoOutputOutcome => HumanBrief.NoOutput(stage),
            Spend.TicketOutcome => HumanBrief.OverBudget(stage),
            IssueStage.InjectionOutcome => HumanBrief.Injection(),
            DevelopmentRun.ChecksFailed when stage == "developer" => HumanBrief.ChecksFailed(reason ?? "see the issue's last comment"),
            DevelopmentRun.ChecksFailed or "not_mergeable" => HumanBrief.CantMerge(pr, reason),
            var outcome => Clean($"The {HumanBrief.Name(stage)} sent it to you ({outcome.Replace('_', ' ')}). Read its last comment on the issue, then answer or reject.", SummaryMax),
        };
    }

    /// <summary>
    /// An escalate move that a loop running out of rounds made, not the stage: the stage's run just
    /// before it ended <c>done</c> (a verdict such as changes), where a stage's own question ends
    /// <c>escalate</c>. With no run recorded, the budget flag on the issue says it.
    /// </summary>
    private static bool RoundsRanOut(JsonObject moved, List<JsonObject> events, StatusIssue issue)
    {
        var at = events.IndexOf(moved);
        var stage = moved["stage"]?.ToString();
        var run = events.Take(at < 0 ? events.Count : at)
            .LastOrDefault(e => e["model"] is JsonValue && e["stage"]?.ToString() == stage);
        return run is not null
            ? run["outcome"]?.ToString() == "done"
            : issue.Labels.Contains(IssueStage.BudgetLabel, StringComparer.Ordinal);
    }

    /// <summary>The executor's error of the stage's last run before a move, where it recorded one.</summary>
    private static string? RunError(JsonObject moved, List<JsonObject> events)
    {
        var at = events.IndexOf(moved);
        var stage = moved["stage"]?.ToString();
        return events.Take(at < 0 ? events.Count : at)
            .LastOrDefault(e => e["stage"]?.ToString() == stage && e["error"] is JsonValue)?["error"]?.ToString();
    }

    private static string PrName(int? pr) => pr is { } n ? $"PR #{Num(n)}" : "its PR";

    /// <summary>Why an issue only a person can get going waits (ADR-154).</summary>
    public const string UnclaimedWhy = "nothing picks it up: it is in no plan and triage never accepted it. Set status:proposed for triage, or status:idea for a plan";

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

        if (e["fallback_from"]?.ToString() is { Length: > 0 } from)
        {
            parts.Add($"fallback: {from} hit its limit");   // ADR-085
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

    /// <summary>The statuses in which a ticket still needs what its plan depends on merged, before its build starts.</summary>
    private static readonly HashSet<string> BeforeBuild = new(StringComparer.Ordinal) { "planned", "refining", "critique", "ready", "needs-human" };

    public static string IssueUrl(string repo, int issue) => $"https://github.com/{repo}/issues/{Num(issue)}";

    public static string PrUrl(string repo, int pr) => $"https://github.com/{repo}/pull/{Num(pr)}";

    private static string StatusOf(StatusIssue issue) => issue.Statuses.Count switch
    {
        0 => "",
        1 => issue.Statuses[0],
        _ => "(several statuses)",
    };

    // a stage run names its model; label moves, commands and the UI's own events don't (EventReader.WithinDailyRuns)
    /// <summary>The model runs since 00:00 UTC across the factory, as the stage_runs_per_day limit counts them (ADR-093).</summary>
    public static int RunsToday(IEnumerable<JsonObject> events, DateTimeOffset now)
    {
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        return events.Count(e => IsRun(e) && e["stage"]?.ToString() != Spend.TickStage && Ts(e) is { } t && t >= today);
    }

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
