using System.Globalization;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Factory.Core.Ui;

namespace Factory.Cli;

/// <summary>
/// factory tick [--all | --product NAME [--repo OWNER/NAME]] [--apply] [--started-by tick|command] [--root DIR]
///
/// The pipeline for every open issue of every registered product (ADR-023, ADR-060), as a loop
/// (ADR-034): for each product, first the issues whose factory PR a human merged move to merged
/// (ADR-032), then the scheduler (planned → refining, ready → in-dev), then each role models.yml
/// marks `tick: true` on the issues in a status it moves from (src/Factory.Core/Stages/Tick), each
/// run as `factory stage ROLE --product P --issue N --post`. Stages on different issues run at once,
/// up to budgets.yml rate_limits.tick_parallel across all products; when one ends, and every minute
/// while any runs, the tick looks at GitHub again and starts what is next, so an issue goes on to its
/// next stage at once. It ends when nothing runs and nothing can start. One tick at a time (a lock
/// file), whichever products it runs; it stops at the daily run limit without a notification per
/// issue. Without --apply it only shows what it would do, once. Cron on the VPS calls it every two
/// minutes; a call while a tick runs does nothing.
/// Without --product (or with --all) it runs every product in products/; --product runs one. Each
/// product has its own state in the loop: a product whose GitHub can't be read, or that Daniel paused
/// from `factory ui`, waits, and the others go on (ADR-060). The global brakes hold across all of
/// them: the daily run limit, the monthly budget and the failure-rate breaker (ADR-040).
/// Each round, for a product attention.yml lets merge without Daniel, Jev's merge gate runs on the
/// approved PRs (`factory merge-gate`, ADR-035). An issue stuck in one status pushes once.
/// When issues wait in merged and the product has an enabled deploy.yml, the deploy step (ADR-062,
/// `factory deploy`) runs beside the stages, one at a time per product: staging, smoke tests, production, health.
/// With --apply, each lasting wait the plan gives goes into the event log once per reason (ADR-041);
/// each stage it starts gets its own job id, shared by all that stage's events.
/// Exit 0, or 1 when a stage, a product's round or a registration failed (a stage notifies itself).
/// </summary>
public static class TickCommand
{
    /// <summary>How often a tick with running stages looks at GitHub for what humans did meanwhile.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromMinutes(1);

    /// <summary>How often a tick with running stages looks for a stop asked from `factory ui` (ADR-043).</summary>
    public static readonly TimeSpan StopCheck = TimeSpan.FromSeconds(5);

    /// <summary>The exit code of a stage stopped from `factory ui`: no failure, its event says it.</summary>
    private const int Stopped = 4;

    /// <summary>A stage the tick runs: its role, start, the token that stops it alone, and its exit code.</summary>
    private sealed record Running(string Role, DateTimeOffset Since, CancellationTokenSource Stop, Task<int> Run);

    /// <summary>One product's own part of the loop (ADR-060): what it ran, what waits, whether its board needs a sync.</summary>
    private sealed class Lane(ProductRegistration product, CrashLog crashes)
    {
        public ProductRegistration Product { get; } = product;
        public string Name => Product.Name;
        public string Repo => Product.MainRepo;
        public CrashLog Crashes { get; } = crashes;
        public HashSet<int> Waiting { get; } = [];
        public Dictionary<int, string> RanAt { get; } = [];
        public bool Changed { get; set; } = true;
        public bool First { get; set; } = true;
        public bool AnyRan { get; set; }
        public bool PauseSaid { get; set; }
        public string? SandboxSaid { get; set; }
        public bool Failed { get; set; }

        /// <summary>The product's deploy step running beside the stages (ADR-062), one at a time.</summary>
        public Task<bool>? Deploying { get; set; }
    }

    /// <summary>What every product's round shares: the config, the clients, the brakes and the stages running on any product.</summary>
    private sealed record Shared(
        FactoryPaths Paths, string Root, TransitionRules Rules, ModelsConfig Models, BudgetsConfig Budgets, GhCli Gh, string Login,
        BoardSync Board, EventLog Events, string StartedBy, IssueLines Output, FactoryControl Control, TickBrakes Brakes,
        bool Apply, bool NameProducts, int Parallel, TimeSpan RetryAfter, Dictionary<(string Product, int Issue), Running> Running)
    {
        public bool LimitReached { get; set; }

        /// <summary>Each product's repository, to name the issue locks of the stages this tick runs.</summary>
        public Dictionary<string, string> Repos { get; } = new(StringComparer.Ordinal);
    }

    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var paths = FactoryPaths.Discover(root);
        var (products, broken) = Products(paths, o);
        if (products.Count == 0)
        {
            Console.WriteLine("no product is registered (products/README.md); this tick does nothing");
            return broken == 0 ? 0 : 1;
        }

        var apply = o.ContainsKey("apply");
        // released early when a pull makes this tick stale (ADR-089), else when the tick ends
        var held = TickLock.TryAcquire(FactoryState.TickLockPath());
        using var release = new Release(() => held?.Dispose());
        if (held is null)
        {
            Console.WriteLine("another tick is running; this one does nothing");
            return 0;
        }

        var rules = TransitionRules.Load(paths);
        var models = ModelsConfig.Load(Path.Combine(paths.Config, "models.yml"));
        var budgets = BudgetsConfig.Load(Path.Combine(paths.Config, "budgets.yml"));
        var tokens = FactoryState.GitHub()
            ?? throw new InvalidOperationException($"the tick needs the factory's GitHub token in {FactoryState.GitHubEnvPath()} (bash scripts/setup-github.sh)");
        var gh = new GhCli(tokens);
        // ADR-041: the tick's own events say who started it; a tick a command woke says so
        var startedBy = EventLog.Starter(o.GetValueOrDefault("started-by"), EventLog.ByTick);
        var events = new EventLog(FactoryState.EventsPath()).For(null, startedBy);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var notifier = FactoryState.Notifier(http, Console.Error, paths);
        var retryAfter = budgets.RateLimits.RetryAfter;

        // Daniel's pause from `factory ui` (ADR-043): nothing new starts, not even the scheduler's moves
        var control = new FactoryControl(FactoryState.ControlPath());
        if (apply && control.Paused)
        {
            Console.WriteLine("the factory is paused (factory ui); this tick does nothing");
            return 0;
        }

        // stages that run at once write to one log: each line names its issue, and its product when the tick runs them all
        var s = new Shared(paths, root, rules, models, budgets, gh, tokens.Login, new BoardSync(gh, tokens.Login), events, startedBy,
            IssueLines.Install(), control, new TickBrakes(budgets, new BrakeLedger(FactoryState.BrakesPath()), notifier, Console.Error),
            apply, NameProducts: !o.ContainsKey("product"), Math.Max(1, budgets.RateLimits.TickParallel), retryAfter, []);
        var lanes = products.Select(p => new Lane(p, new CrashLog(events, notifier, p.MainRepo))).ToList();
        foreach (var lane in lanes)
        {
            s.Repos[lane.Name] = lane.Repo;
        }

        var stageStatuses = Tick.StageStatuses(rules, models);
        // ADR-081: the code and config this tick loaded; a pull under it ends the tick, the next one runs the new code
        var startSha = apply ? FactoryVersion.Sha(root) : null;
        var stale = false;
        string? holding = null;
        var failed = broken;
        var pauseSaid = false;
        var round = 0;
        while (true)
        {
            if (!stale && Tick.CodeChanged(startSha, startSha is null ? null : FactoryVersion.Sha(root)))
            {
                stale = true;
                // ADR-089: the next tick may start now, on the new code; this one only finishes its stages, which hold their issue locks
                held?.Dispose();
                held = null;
                Console.WriteLine("the factory's code changed under this tick (a pull): nothing new starts here, and the next tick starts on the new code while this one finishes its stages");
            }

            if (stale)
            {
                if (s.Running.Count == 0)
                {
                    break;
                }

                await WaitAsync(s, lanes, cancellationToken);
                failed += Collect(s.Running, lanes);
                continue;
            }

            if (apply && control.Paused)
            {
                if (!pauseSaid)
                {
                    Console.WriteLine("the factory is paused (factory ui): nothing new starts; the stages that run finish");
                    pauseSaid = true;
                }

                if (s.Running.Count == 0)
                {
                    break;
                }

                await WaitAsync(s, lanes, cancellationToken);
                failed += Collect(s.Running, lanes);
                continue;
            }

            pauseSaid = false;
            // the spending and failure-rate brakes (ADR-040) count every product's events: one answer per round
            var hold = await HoldAsync(s.Brakes, new EventReader(events.Path).All(), apply, cancellationToken);
            var due = false;
            // a different product goes first each round, so a busy one doesn't always take the free slots
            for (var i = 0; i < lanes.Count; i++)
            {
                var lane = lanes[(i + round) % lanes.Count];
                using var mark = s.NameProducts ? s.Output.ForProduct(lane.Name) : null;
                try
                {
                    due |= await RoundAsync(s, lane, stageStatuses, hold, cancellationToken);
                }
                catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException or FormatException
                    or ArgumentException or KeyNotFoundException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
                {
                    // one product's failure is its own: the others go on, and this one tries again next round (ADR-060)
                    Console.Error.WriteLine($"this round failed, the other products go on: {SecretMasker.Mask(ex.Message)}");
                    lane.Failed = true;
                }
            }

            if (hold is not null && hold != holding && due)
            {
                Console.WriteLine($"nothing new starts: {hold}");
                holding = hold;
            }

            if (!apply || s.Running.Count == 0)
            {
                break;
            }

            control.WriteRunning(s.Running.Select(r => new RunningStage(r.Key.Issue, r.Value.Role, r.Value.Since, r.Key.Product)));
            if (await WaitAsync(s, lanes, cancellationToken))
            {
                // a stage that asked to wait (a review waiting for CI, ADR-036) may run again a minute later
                foreach (var lane in lanes)
                {
                    foreach (var issue in lane.Waiting)
                    {
                        lane.RanAt.Remove(issue);
                    }

                    lane.Waiting.Clear();
                }
            }

            failed += Collect(s.Running, lanes);
            round++;
        }

        // a deploy still running holds this tick, and so the next one, until it ends: one deploy at a time
        foreach (var lane in lanes.Where(l => l.Deploying is not null))
        {
            lane.AnyRan |= await lane.Deploying!;
        }

        if (apply && !stale)
        {
            control.WriteRunning([]);   // a stale tick leaves the list to the tick that runs now (ADR-089)
        }

        foreach (var lane in lanes.Where(l => l.AnyRan))
        {
            using var mark = s.NameProducts ? s.Output.ForProduct(lane.Name) : null;
            await SyncBoardAsync(s.Board, lane.Product, rules, apply, cancellationToken);
        }

        failed += lanes.Count(l => l.Failed);
        return failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// The products this tick runs: the one --product names, or every registered one (ADR-060), and how
    /// many registrations it had to leave out (each said on stderr).
    /// </summary>
    private static (IReadOnlyList<ProductRegistration> Products, int Broken) Products(FactoryPaths paths, Dictionary<string, string> o)
    {
        if (o.TryGetValue("product", out var name))
        {
            if (o.ContainsKey("all"))
            {
                throw new ArgumentException("--all and --product exclude each other");
            }

            var product = ProductRegistration.Load(paths, name);
            if (o.TryGetValue("repo", out var given) && !product.IsMainRepo(given))
            {
                throw new ArgumentException($"--repo isn't the main repo in products/{product.Name}/sandbox.env");
            }

            return ([product], 0);
        }

        if (o.ContainsKey("repo"))
        {
            throw new ArgumentException("--repo goes with --product");
        }

        var broken = 0;
        var all = ProductRegistration.All(paths, error =>
        {
            Console.Error.WriteLine("tick: " + error);
            broken++;
        });
        return (all, broken);
    }

    /// <summary>
    /// One product's round: its merges and scheduler, its merge gate and board, its status repairs, then
    /// its plan, and with --apply the stages it may start now. True when any of its issues has a stage due.
    /// </summary>
    private static async Task<bool> RoundAsync(Shared s, Lane lane, IReadOnlySet<string> stageStatuses, string? hold, CancellationToken cancellationToken)
    {
        // Daniel's pause of this product alone (ADR-060): as the factory's pause, for its issues only
        if (s.Apply && s.Control.ProductPaused(lane.Name))
        {
            if (!lane.PauseSaid)
            {
                Console.WriteLine("this product is paused (factory ui): nothing new starts on it; its running stages finish");
                lane.PauseSaid = true;
            }

            return false;
        }

        lane.PauseSaid = false;
        var repo = lane.Repo;
        var mine = s.Running.Where(r => r.Key.Product == lane.Name).ToDictionary(r => r.Key.Issue, r => r.Value);
        // ADR-047: an issue a stage started outside this tick runs on is as busy as one of the tick's own
        var elsewhere = IssueLock.Held(FactoryState.IssueLocksPath(), repo, mine.Keys.ToHashSet());
        lane.Changed |= await MoveAsync(s.Gh, s.Rules, s.Events, s.Budgets, repo, s.Apply, mine.Keys.Concat(elsewhere).ToHashSet(), s.Login, cancellationToken);
        lane.Changed |= await MergeGateAsync(s.Paths, lane.Product, s.Apply, cancellationToken);
        // ADR-062: the deploy step runs beside the stages, one at a time per product; its moves reach the board next round
        if (lane.Deploying is { IsCompleted: true })
        {
            lane.Changed |= await lane.Deploying;
            lane.Deploying = null;
        }

        if (s.Apply)
        {
            lane.Deploying ??= Task.Run(() => DeployCommand.TickAsync(s.Paths, lane.Product, s.Apply, cancellationToken), cancellationToken);
        }
        else if (lane.First)
        {
            await DeployCommand.TickAsync(s.Paths, lane.Product, s.Apply, cancellationToken);
        }

        if (lane.Changed)
        {
            // the board shows the moves before a long stage runs, and every move after it (ADR-033)
            await SyncBoardAsync(s.Board, lane.Product, s.Rules, s.Apply, cancellationToken);
            lane.Changed = false;
        }

        var issues = await OpenIssuesAsync(s.Gh, repo, cancellationToken);
        if (await RepairAsync(s.Gh, s.Rules, s.Events, repo, [.. issues.Where(i => !mine.ContainsKey(i.Number) && !elsewhere.Contains(i.Number))], s.Apply, cancellationToken) && s.Apply)
        {
            issues = await OpenIssuesAsync(s.Gh, repo, cancellationToken);
            lane.Changed = true;
        }

        // ADR-104: the next milestone is planned while this one is built, so free slots get work
        if (lane.Product.PlanAhead && await PlanAheadAsync(s.Gh, s.Events, lane.Product, issues.Select(i => i.Number).ToHashSet(), s.Apply, cancellationToken) && s.Apply)
        {
            issues = await OpenIssuesAsync(s.Gh, repo, cancellationToken);
            lane.Changed = true;
        }

        // ADR-102: a rejected issue is closed as not planned, from whichever path it was rejected
        if (await CloseRejectedAsync(s.Gh, s.Events, repo, issues, s.Apply, cancellationToken) && s.Apply)
        {
            issues = await OpenIssuesAsync(s.Gh, repo, cancellationToken);
            lane.Changed = true;
        }

        var state = new TickState(mine.ToDictionary(r => r.Key, r => r.Value.Role), lane.RanAt, s.Apply ? s.Parallel : int.MaxValue)
        {
            RetryAfter = s.RetryAfter,
            Elsewhere = elsewhere,
            // tick_parallel and tick_max hold across every product (ADR-060)
            Others = [.. s.Running.Where(r => r.Key.Product != lane.Name).Select(r => r.Value.Role)],
            // ADR-089: stages another process runs, on any product (the tick before a pull), take slots too
            ElsewhereRunning = IssueLock.HeldCount(FactoryState.IssueLocksPath(),
                s.Running.Keys.Select(k => Path.GetFullPath(IssueLock.PathFor(FactoryState.IssueLocksPath(), s.Repos[k.Product], k.Issue))).ToHashSet(StringComparer.Ordinal)),
        };
        var steps = Tick.Plan(repo, issues, s.Rules, s.Models, new EventReader(s.Events.Path), state);
        if (lane.First)
        {
            await StallsAsync(s.Brakes, repo, issues, stageStatuses, new EventReader(s.Events.Path).All(), s.Apply, cancellationToken);
        }

        if (s.Apply)
        {
            // ADR-041: a lasting wait goes into the event log once per reason, not every round
            Tick.Journal(s.Events, repo, steps);
        }

        if (lane.First)
        {
            if (steps.Count == 0)
            {
                Console.WriteLine("no open issue waits for a stage");
            }

            foreach (var wait in steps.Where(w => w.Role is null))
            {
                Console.WriteLine($"#{Num(wait.Issue)}: waits, {wait.Reason}");
            }
        }

        lane.First = false;
        var due = steps.Any(w => w.Role is not null);
        if (!s.Apply)
        {
            foreach (var step in steps.Where(w => w.Role is not null))
            {
                Console.WriteLine($"#{Num(step.Issue)}: would run {step.Role} ({step.Reason})");
            }

            if (due)
            {
                Console.Error.WriteLine("nothing ran; --apply runs them");
            }

            return due;
        }

        // ADR-179: with its sandbox down or without network every stage would fail, so none starts and no retry is used up
        if (due && hold is null)
        {
            var problem = await s.Brakes.SandboxAsync(lane.Name, await new SandboxProbe(new IncusSandbox()).ProblemAsync(lane.Product.Sandbox, cancellationToken), s.Apply, cancellationToken);
            if (problem is not null && problem != lane.SandboxSaid)
            {
                Console.WriteLine($"nothing new starts on this product: {problem}");
            }

            lane.SandboxSaid = problem;
            if (problem is not null)
            {
                return due;
            }
        }

        // a held brake (ADR-040) starts nothing new; the stages already running finish
        foreach (var step in steps.Where(w => w.Role is not null && hold is null))
        {
            // checked here as well as in the stage: at the limit the stage would notify once per issue, every tick;
            // the running stages (of every product) count as runs already, so starting them all at once can't pass the limit
            var limit = s.Budgets.RateLimits.StageRunsPerDay;
            if (limit > 0 && !new EventReader(s.Events.Path).WithinDailyRuns(limit - s.Running.Count, DateTimeOffset.UtcNow))
            {
                if (!s.LimitReached)
                {
                    Console.WriteLine($"the daily limit of {Num(limit)} stage runs (budgets.yml rate_limits.stage_runs_per_day) is reached; the rest waits for tomorrow");
                    s.LimitReached = true;
                }

                break;
            }

            var role = step.Role!;
            Console.WriteLine($"#{Num(step.Issue)}: running {role} ({step.Reason})");
            lane.RanAt[step.Issue] = issues.First(i => i.Number == step.Issue).Statuses.Single();
            var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            s.Running[(lane.Name, step.Issue)] = new Running(role, DateTimeOffset.UtcNow, stop,
                RunStageAsync(s, lane, step.Issue, role, stop.Token));
            lane.AnyRan = true;
        }

        return due;
    }

    /// <summary>
    /// Waits until a stage ends or <see cref="Poll"/> passes, stopping meanwhile each stage a stop was
    /// asked for (ADR-043); true when the time passed. A stop for an issue nothing runs on is dropped,
    /// so an old request can't stop a later run; one that names no product stops the run on that issue
    /// number only when a single product has one.
    /// </summary>
    private static async Task<bool> WaitAsync(Shared s, IReadOnlyList<Lane> lanes, CancellationToken cancellationToken)
    {
        var until = DateTimeOffset.UtcNow + Poll;
        while (true)
        {
            var nap = Task.Delay(StopCheck, cancellationToken);
            var done = await Task.WhenAny(s.Running.Values.Select(r => (Task)r.Run).Append(nap));
            foreach (var asked in s.Control.TakeStops())
            {
                var matches = s.Running.Where(r => r.Key.Issue == asked.Issue && (asked.Product.Length == 0 || r.Key.Product == asked.Product)).ToList();
                var where = (asked.Product.Length > 0 ? asked.Product : lanes.Count == 1 ? "" : "?") + "#" + Num(asked.Issue);
                if (matches.Count == 1)
                {
                    var (key, run) = (matches[0].Key, matches[0].Value);
                    Console.WriteLine($"{(s.NameProducts ? key.Product : "")}#{Num(key.Issue)}: stopping {run.Role}, asked from the UI");
                    await run.Stop.CancelAsync();
                }
                else if (matches.Count == 0)
                {
                    Console.WriteLine($"{where}: a stop from the UI, but nothing runs on it");
                }
                else
                {
                    Console.WriteLine($"{where}: a stop from the UI that names no product, and {Num(matches.Count)} products run a stage on that issue number; nothing stopped");
                }
            }

            if (done != nap)
            {
                return false;
            }

            if (DateTimeOffset.UtcNow >= until)
            {
                return true;
            }
        }
    }

    /// <summary>Takes the stages that ended out of <paramref name="running"/>; the number that failed.</summary>
    private static int Collect(Dictionary<(string Product, int Issue), Running> running, IReadOnlyList<Lane> lanes)
    {
        var failed = 0;
        foreach (var (key, run) in running.Where(r => r.Value.Run.IsCompleted).ToList())
        {
            running.Remove(key);
            run.Stop.Dispose();
            var lane = lanes.First(l => l.Name == key.Product);
            // cancelled before it started: stopped; a stage that threw what the tick doesn't catch still ends the tick, as before
            var code = run.Run.IsCanceled ? Stopped : run.Run.GetAwaiter().GetResult();
            switch (code)
            {
                case 0:
                case Stopped:
                    lane.Changed = true;
                    break;
                case StageCommand.Waits:
                    lane.Waiting.Add(key.Issue);
                    break;
                default:
                    lane.Changed = true;
                    failed++;
                    break;
            }
        }

        return failed;
    }

    /// <summary>
    /// Jev's merge gate (ADR-035) on the reviews that approved, only for a product attention.yml lets
    /// merge without Daniel; for any other, nothing. A failure is a line in the log: the stages go on.
    /// </summary>
    private static async Task<bool> MergeGateAsync(FactoryPaths paths, ProductRegistration product, bool apply, CancellationToken cancellationToken)
    {
        try
        {
            return await MergeGateCommand.TickAsync(paths, product, apply, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or HttpRequestException or IOException)
        {
            Console.Error.WriteLine($"merge gate: {ex.Message}");
            return false;
        }
    }
    /// <summary>
    /// Why no new stage may start on any product (the spending and failure-rate brakes, ADR-040), or
    /// null. A failure is a line in the log: a broken brake file never stops the tick.
    /// </summary>
    private static async Task<string?> HoldAsync(TickBrakes brakes, IReadOnlyList<System.Text.Json.Nodes.JsonObject> history, bool apply, CancellationToken cancellationToken)
    {
        try
        {
            return await brakes.HoldAsync(history, apply, cancellationToken);
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"brakes: {ex.Message}");
            return null;
        }
    }

    /// <summary>The stall brake (ADR-040) on one product's issues, once per tick; a failure is a line in the log.</summary>
    private static async Task StallsAsync(TickBrakes brakes, string repo, IReadOnlyList<OpenIssue> issues, IReadOnlySet<string> stageStatuses,
        IReadOnlyList<System.Text.Json.Nodes.JsonObject> history, bool apply, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var stall in await brakes.StallsAsync(repo, issues, history, stageStatuses, apply, cancellationToken))
            {
                Console.WriteLine($"#{Num(stall.Issue)}: stuck in status:{stall.Status} since {stall.Since.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC");
            }
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"brakes: {ex.Message}");
        }
    }

    /// <summary>Merges humans made, then the scheduler's lanes; true when anything moved.</summary>
    private static async Task<bool> MoveAsync(GhCli gh, TransitionRules rules, EventLog events, BudgetsConfig budgets, string repo, bool apply, IReadOnlySet<int> busy, string factoryLogin, CancellationToken cancellationToken)
    {
        var moved = false;

        // first what humans merged, so the scheduler sees those dependencies met (ADR-032)
        foreach (var m in await new MergeWatch(gh, rules, events).RunAsync(repo, apply, busy, cancellationToken))
        {
            Console.WriteLine($"#{Num(m.Issue)}: {(apply ? "moved" : "would move")}, {m.Reason}");
            moved = true;
        }

        foreach (var (lane, limit) in ScheduleCommand.Lanes(budgets))
        {
            foreach (var d in await new Scheduler(rules, new PlanStore(FactoryState.PlansPath()), gh, events, limit, lane: lane, factoryLogin: factoryLogin)
                         .RunAsync(repo, apply, cancellationToken))
            {
                if (d.Picked)
                {
                    Console.WriteLine($"#{Num(d.Issue)} {d.Key}: {(apply ? "moved" : "would move")}, {d.Reason}");
                    moved = true;
                }
            }
        }

        return moved;
    }

    /// <summary>
    /// Status labels a half-done move left (ADR-037) put back the way the event log recorded them,
    /// for issues no stage runs on now; true when it repaired any. A failure is a line in the log.
    /// </summary>
    private static async Task<bool> RepairAsync(GhCli gh, TransitionRules rules, EventLog events, string repo, IReadOnlyList<OpenIssue> issues, bool apply, CancellationToken cancellationToken)
    {
        try
        {
            var steps = await new StatusRepair(gh, rules, events).RunAsync(repo, issues, apply, cancellationToken);
            foreach (var step in steps)
            {
                Console.WriteLine($"#{Num(step.Issue)}: {(apply ? "repaired" : "would repair")} to status:{step.To}, {step.Reason}");
            }

            return steps.Count > 0;
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine($"status repair: {ex.Message}");
            return false;
        }
    }

    private static async Task<bool> PlanAheadAsync(GhCli gh, EventLog events, ProductRegistration product, IReadOnlySet<int> open, bool apply, CancellationToken cancellationToken)
    {
        try
        {
            var (next, url) = await MilestoneAhead.RunAsync(gh, events, product, open, apply, cancellationToken: cancellationToken);
            if (next is not null)
            {
                Console.WriteLine(apply && url is not null
                    ? $"plan ahead: opened M{Num(next.Number)} as an idea, {url} (ADR-104)"
                    : $"plan ahead: would open M{Num(next.Number)} '{next.Title}' as an idea (ADR-104)");
            }

            return url is not null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException)
        {
            Console.Error.WriteLine($"plan ahead: {ex.Message}");
            return false;
        }
    }

    private static async Task<bool> CloseRejectedAsync(GhCli gh, EventLog events, string repo, IReadOnlyList<OpenIssue> issues, bool apply, CancellationToken cancellationToken)
    {
        try
        {
            var closed = await new RejectedClose(gh, events).RunAsync(repo, issues, apply, cancellationToken);
            foreach (var number in closed)
            {
                Console.WriteLine($"#{Num(number)}: {(apply ? "closed" : "would close")} as not planned, status:rejected (ADR-102)");
            }

            return closed.Count > 0;
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine($"rejected close: {ex.Message}");
            return false;
        }
    }

    private static async Task<IReadOnlyList<OpenIssue>> OpenIssuesAsync(GhCli gh, string repo, CancellationToken cancellationToken)
    {
        var list = await gh.RunAsync(repo, ["issue", "list", "--repo", repo, "--state", "open", "--limit", "1000", "--json", "number,labels,createdAt,title,body"], null, cancellationToken);
        if (list.ExitCode != 0)
        {
            throw new InvalidOperationException($"gh issue list failed: {SecretMasker.Mask(list.Stderr.Trim())}");
        }

        // ADR-155: each ticket's plan dependencies, from the factory's plan records, for the developer's wait
        var plans = PlanDependencies.All(new PlanStore(FactoryState.PlansPath()), repo);
        return [.. OpenIssue.ParseList(list.Stdout).Select(i => i with { PlanDependsOn = plans.GetValueOrDefault(i.Number) ?? [] })];
    }

    /// <summary>One stage on its own thread, its lines marked with the issue; its exit code, 1 when it threw.</summary>
    private static Task<int> RunStageAsync(Shared s, Lane lane, int issue, string role, CancellationToken cancellationToken)
    {
        var (crashes, events, repo, root, product, startedBy) = (lane.Crashes, s.Events, lane.Repo, s.Root, lane.Name, s.StartedBy);
        return Task.Run(async () =>
        {
            using var mark = s.Output.For(issue, s.NameProducts ? product : null);
            // one job id for the stage's events and, if it throws, its crash record (ADR-041)
            var job = EventLog.NewJobId();
            var stage = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["root"] = root,
                ["product"] = product,
                ["issue"] = Num(issue),
                ["post"] = "true",
                ["job"] = job,
                ["started-by"] = startedBy,
            };
            try
            {
                return await StageCommand.RunAsync(role, stage, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // stopped from `factory ui` (ADR-043): an event, so the plan waits for Daniel instead of running it again
                Console.WriteLine($"{role} stopped from the UI");
                events.For(job, startedBy).Append(new StageEvent
                {
                    Ts = DateTimeOffset.UtcNow,
                    Repo = repo,
                    Issue = issue,
                    Stage = role,
                    Actor = Tick.Ui,
                    Outcome = Tick.Stopped,
                });
                return Stopped;
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException or HttpRequestException or IOException
                or System.ComponentModel.Win32Exception)
            {
                // one issue's failure doesn't stop the others; it is an event and, the first time, a push (ADR-038)
                Console.Error.WriteLine($"{role} failed: {ex.Message}");
                await crashes.RecordAsync(issue, role, ex.Message, cancellationToken, job);
                return 1;
            }
        }, cancellationToken);
    }

    /// <summary>The board only mirrors the labels: a failure is a line in the log, never a stopped tick.</summary>
    private static async Task SyncBoardAsync(BoardSync board, ProductRegistration product, TransitionRules rules, bool apply, CancellationToken cancellationToken)
    {
        try
        {
            await BoardCommand.SyncAsync(board, product, rules, apply, Console.Out, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine($"board: not synced, {ex.Message}");
        }
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Runs an action once when disposed: releases the tick lock whether or not a pull released it first.</summary>
internal sealed class Release(Action action) : IDisposable
{
    public void Dispose() => action();
}
