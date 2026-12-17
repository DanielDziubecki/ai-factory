using System.Globalization;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Factory.Core.Ui;

namespace Factory.Cli;

/// <summary>
/// factory tick --product NAME [--repo OWNER/NAME] [--apply] [--started-by tick|command] [--root DIR]
///
/// The pipeline for every open issue of the product (ADR-023), as a loop (ADR-034): first the
/// issues whose factory PR a human merged move to merged (ADR-032), then the scheduler
/// (planned → refining, ready → in-dev), then each role models.yml marks `tick: true` on the issues
/// in a status it moves from (src/Factory.Core/Stages/Tick), each run as
/// `factory stage ROLE --issue N --post`. Stages on different issues run at once, up to
/// budgets.yml rate_limits.tick_parallel; when one ends, and every minute while any runs, the tick
/// looks at GitHub again and starts what is next, so an issue goes on to its next stage at once.
/// It ends when nothing runs and nothing can start. One tick at a time (a lock file); it stops at
/// the daily run limit without a notification per issue. Without --apply it only shows what it
/// would do, once. Cron on the VPS calls it every two minutes; a call while a tick runs does nothing.
/// Each round, for a product attention.yml lets merge without Daniel, Jev's merge gate runs on the
/// approved PRs (`factory merge-gate`, ADR-035). The monthly budget and the failure-rate breaker
/// hold new stages, and an issue stuck in one status pushes once (ADR-040, src/Factory.Core/Stages/Brakes).
/// When issues wait in merged and the product has an enabled deploy.yml, the deploy step (ADR-062,
/// `factory deploy`) runs beside the stages, one at a time: staging, smoke tests, production, health.
/// With --apply, each lasting wait the plan gives goes into the event log once per reason (ADR-041);
/// each stage it starts gets its own job id, shared by all that stage's events.
/// Exit 0, or 1 when a stage failed (the stage itself notified).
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

    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var paths = FactoryPaths.Discover(root);
        var product = ProductRegistration.Load(paths, Program.Require(o, "product"));
        if (o.TryGetValue("repo", out var given) && !product.IsMainRepo(given))
        {
            throw new ArgumentException($"--repo isn't the main repo in products/{product.Name}/sandbox.env");
        }

        var apply = o.ContainsKey("apply");
        using var held = TickLock.TryAcquire(FactoryState.TickLockPath());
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
        var repo = product.MainRepo;
        var board = new BoardSync(gh, tokens.Login);
        var parallel = Math.Max(1, budgets.RateLimits.TickParallel);
        var retryAfter = TimeSpan.FromMinutes(budgets.RateLimits.RetryAfterMinutes > 0 ? budgets.RateLimits.RetryAfterMinutes : 30);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var notifier = FactoryState.Notifier(http, Console.Error);
        var crashes = new CrashLog(events, notifier, repo);
        var brakes = new TickBrakes(budgets, new BrakeLedger(FactoryState.BrakesPath()), notifier, Console.Error);
        string? holding = null;

        // stages that run at once write to one log: each line names its issue
        var output = IssueLines.Install();

        // Daniel's pause from `factory ui` (ADR-043): nothing new starts, not even the scheduler's moves
        var control = new FactoryControl(FactoryState.ControlPath());
        if (apply && control.Paused)
        {
            Console.WriteLine("the factory is paused (factory ui); this tick does nothing");
            return 0;
        }

        var running = new Dictionary<int, Running>();
        var waiting = new HashSet<int>();
        var ranAt = new Dictionary<int, string>();
        var failed = 0;
        var first = true;
        var changed = true;
        var anyRan = false;
        Task<bool>? deploying = null;
        var limitReached = false;
        var pauseSaid = false;
        while (true)
        {
            if (apply && control.Paused)
            {
                if (!pauseSaid)
                {
                    Console.WriteLine("the factory is paused (factory ui): nothing new starts; the stages that run finish");
                    pauseSaid = true;
                }

                if (running.Count == 0)
                {
                    break;
                }

                await WaitAsync(running, control, events, repo, cancellationToken);
                failed += Collect(running, waiting, ref changed);
                continue;
            }

            pauseSaid = false;
            // ADR-047: an issue a stage started outside this tick runs on is as busy as one of the tick's own
            var elsewhere = IssueLock.Held(FactoryState.IssueLocksPath(), repo, running.Keys.ToHashSet());
            changed |= await MoveAsync(gh, rules, events, budgets, repo, apply, running.Keys.Concat(elsewhere).ToHashSet(), tokens.Login, cancellationToken);
            changed |= await MergeGateAsync(paths, product, apply, cancellationToken);
            // ADR-062: the deploy step runs beside the stages, one at a time; its moves reach the board next round
            if (deploying is { IsCompleted: true })
            {
                changed |= await deploying;
                deploying = null;
            }

            if (apply)
            {
                deploying ??= Task.Run(() => DeployCommand.TickAsync(paths, product, apply, cancellationToken), cancellationToken);
            }
            else if (first)
            {
                await DeployCommand.TickAsync(paths, product, apply, cancellationToken);
            }

            if (changed)
            {
                // the board shows the moves before a long stage runs, and every move after it (ADR-033)
                await SyncBoardAsync(board, product, rules, apply, cancellationToken);
                changed = false;
            }

            var issues = await OpenIssuesAsync(gh, repo, cancellationToken);
            if (await RepairAsync(gh, rules, events, repo, [.. issues.Where(i => !running.ContainsKey(i.Number) && !elsewhere.Contains(i.Number))], apply, cancellationToken) && apply)
            {
                issues = await OpenIssuesAsync(gh, repo, cancellationToken);
                changed = true;
            }

            var state = new TickState(running.ToDictionary(r => r.Key, r => r.Value.Role), ranAt, apply ? parallel : int.MaxValue) { RetryAfter = retryAfter, Elsewhere = elsewhere };
            var steps = Tick.Plan(repo, issues, rules, models, new EventReader(events.Path), state);
            var hold = await BrakesAsync(brakes, repo, issues, Tick.StageStatuses(rules, models), new EventReader(events.Path).All(), first, apply, cancellationToken);
            if (hold is not null && hold != holding && steps.Any(s => s.Role is not null))
            {
                Console.WriteLine($"nothing new starts: {hold}");
                holding = hold;
            }

            if (apply)
            {
                // ADR-041: a lasting wait goes into the event log once per reason, not every round
                Tick.Journal(events, repo, steps);
            }

            if (first)
            {
                if (steps.Count == 0)
                {
                    Console.WriteLine("no open issue waits for a stage");
                }

                foreach (var wait in steps.Where(s => s.Role is null))
                {
                    Console.WriteLine($"#{Num(wait.Issue)}: waits, {wait.Reason}");
                }
            }

            if (!apply)
            {
                foreach (var step in steps.Where(s => s.Role is not null))
                {
                    Console.WriteLine($"#{Num(step.Issue)}: would run {step.Role} ({step.Reason})");
                }

                if (steps.Any(s => s.Role is not null))
                {
                    Console.Error.WriteLine("nothing ran; --apply runs them");
                }

                break;
            }

            // a held brake (ADR-040) starts nothing new; the stages already running finish
            foreach (var step in steps.Where(s => s.Role is not null && hold is null))
            {
                // checked here as well as in the stage: at the limit the stage would notify once per issue, every tick;
                // the running stages count as runs already, so starting them all at once can't pass the limit
                var limit = budgets.RateLimits.StageRunsPerDay;
                if (limit > 0 && !new EventReader(events.Path).WithinDailyRuns(limit - running.Count, DateTimeOffset.UtcNow))
                {
                    if (!limitReached)
                    {
                        Console.WriteLine($"the daily limit of {Num(limit)} stage runs (budgets.yml rate_limits.stage_runs_per_day) is reached; the rest waits for tomorrow");
                        limitReached = true;
                    }

                    break;
                }

                var role = step.Role!;
                Console.WriteLine($"#{Num(step.Issue)}: running {role} ({step.Reason})");
                ranAt[step.Issue] = issues.First(i => i.Number == step.Issue).Statuses.Single();
                var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                running[step.Issue] = new Running(role, DateTimeOffset.UtcNow, stop,
                    RunStageAsync(output, crashes, events, repo, root, product.Name, step.Issue, role, startedBy, stop.Token));
                anyRan = true;
            }

            if (running.Count == 0)
            {
                break;
            }

            control.WriteRunning(running.Select(r => new RunningStage(r.Key, r.Value.Role, r.Value.Since)));
            if (await WaitAsync(running, control, events, repo, cancellationToken))
            {
                // a stage that asked to wait (a review waiting for CI, ADR-036) may run again a minute later
                foreach (var issue in waiting)
                {
                    ranAt.Remove(issue);
                }

                waiting.Clear();
            }

            failed += Collect(running, waiting, ref changed);
            first = false;
        }

        // a deploy still running holds this tick, and so the next one, until it ends: one deploy at a time
        if (deploying is not null && await deploying)
        {
            anyRan = true;
        }

        if (apply)
        {
            control.WriteRunning([]);
        }

        if (anyRan)
        {
            await SyncBoardAsync(board, product, rules, apply, cancellationToken);
        }

        return failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// Waits until a stage ends or <see cref="Poll"/> passes, stopping meanwhile each stage a stop was
    /// asked for (ADR-043); true when the time passed. A stop for an issue nothing runs on is dropped,
    /// so an old request can't stop a later run.
    /// </summary>
    private static async Task<bool> WaitAsync(Dictionary<int, Running> running, FactoryControl control, EventLog events, string repo, CancellationToken cancellationToken)
    {
        var until = DateTimeOffset.UtcNow + Poll;
        while (true)
        {
            var nap = Task.Delay(StopCheck, cancellationToken);
            var done = await Task.WhenAny(running.Values.Select(r => (Task)r.Run).Append(nap));
            foreach (var issue in control.TakeStops())
            {
                if (running.TryGetValue(issue, out var run))
                {
                    Console.WriteLine($"#{Num(issue)}: stopping {run.Role}, asked from the UI");
                    await run.Stop.CancelAsync();
                }
                else
                {
                    Console.WriteLine($"#{Num(issue)}: a stop from the UI, but nothing runs on it");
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
    private static int Collect(Dictionary<int, Running> running, HashSet<int> waiting, ref bool changed)
    {
        var failed = 0;
        foreach (var (issue, run) in running.Where(r => r.Value.Run.IsCompleted).ToList())
        {
            running.Remove(issue);
            run.Stop.Dispose();
            // cancelled before it started: stopped; a stage that threw what the tick doesn't catch still ends the tick, as before
            var code = run.Run.IsCanceled ? Stopped : run.Run.GetAwaiter().GetResult();
            switch (code)
            {
                case 0:
                case Stopped:
                    changed = true;
                    break;
                case StageCommand.Waits:
                    waiting.Add(issue);
                    break;
                default:
                    changed = true;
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
    /// The spending, failure-rate and stall brakes (ADR-040): the stalls once per tick, then why no new
    /// stage may start, or null. A failure is a line in the log: a broken brake file never stops the tick.
    /// </summary>
    private static async Task<string?> BrakesAsync(TickBrakes brakes, string repo, IReadOnlyList<OpenIssue> issues, IReadOnlySet<string> stageStatuses,
        IReadOnlyList<System.Text.Json.Nodes.JsonObject> history, bool first, bool apply, CancellationToken cancellationToken)
    {
        try
        {
            if (first)
            {
                foreach (var stall in await brakes.StallsAsync(repo, issues, history, stageStatuses, apply, cancellationToken))
                {
                    Console.WriteLine($"#{Num(stall.Issue)}: stuck in status:{stall.Status} since {stall.Since.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC");
                }
            }

            return await brakes.HoldAsync(history, apply, cancellationToken);
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"brakes: {ex.Message}");
            return null;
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

    private static async Task<IReadOnlyList<OpenIssue>> OpenIssuesAsync(GhCli gh, string repo, CancellationToken cancellationToken)
    {
        var list = await gh.RunAsync(repo, ["issue", "list", "--repo", repo, "--state", "open", "--limit", "1000", "--json", "number,labels,createdAt"], null, cancellationToken);
        return list.ExitCode == 0
            ? OpenIssue.ParseList(list.Stdout)
            : throw new InvalidOperationException($"gh issue list failed: {SecretMasker.Mask(list.Stderr.Trim())}");
    }

    /// <summary>One stage on its own thread, its lines marked with the issue; its exit code, 1 when it threw.</summary>
    private static Task<int> RunStageAsync(IssueLines output, CrashLog crashes, EventLog events, string repo, string root, string product, int issue, string role, string startedBy,
        CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            using var mark = output.For(issue);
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
