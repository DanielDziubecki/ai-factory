using System.Globalization;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Cli;

/// <summary>
/// factory tick --product NAME [--repo OWNER/NAME] [--apply] [--root DIR]
///
/// One step of the pipeline for every open issue of the product (ADR-023): first the issues whose
/// factory PR a human merged move to merged (ADR-032), then the scheduler
/// (planned → refining, ready → in-dev), then each role models.yml marks `tick: true` on the issues in a status
/// it moves from (src/Factory.Core/Stages/Tick), each run as `factory stage ROLE --issue N --post`.
/// Last, for a product attention.yml lets merge without Daniel, Jev's merge gate (`factory merge-gate`, ADR-035).
/// One tick at a time (a lock file); it stops at the daily run limit without a notification per
/// issue. Without --apply it only shows what it would do. factory-tick.yml calls it on a schedule.
/// Exit 0, or 1 when a stage failed (the stage itself notified).
/// </summary>
public static class TickCommand
{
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
        var events = new EventLog(FactoryState.EventsPath());
        var repo = product.MainRepo;

        // first what humans merged since the last tick, so the scheduler sees those dependencies met (ADR-032)
        foreach (var m in await new MergeWatch(gh, rules, events).RunAsync(repo, apply, cancellationToken))
        {
            Console.WriteLine($"#{Num(m.Issue)}: {(apply ? "moved" : "would move")}, {m.Reason}");
        }

        foreach (var (lane, limit) in ScheduleCommand.Lanes(budgets))
        {
            foreach (var d in await new Scheduler(rules, new PlanStore(FactoryState.PlansPath()), gh, events, limit, lane: lane)
                         .RunAsync(repo, apply, cancellationToken))
            {
                if (d.Picked)
                {
                    Console.WriteLine($"#{Num(d.Issue)} {d.Key}: {(apply ? "moved" : "would move")}, {d.Reason}");
                }
            }
        }

        // the board shows the scheduler's moves before a long stage runs, and every move after it (ADR-033)
        var board = new BoardSync(gh, tokens.Login);
        await SyncBoardAsync(board, product, rules, apply, cancellationToken);

        var list = await gh.RunAsync(repo, ["issue", "list", "--repo", repo, "--state", "open", "--limit", "1000", "--json", "number,labels"], null, cancellationToken);
        if (list.ExitCode != 0)
        {
            throw new InvalidOperationException($"gh issue list failed: {SecretMasker.Mask(list.Stderr.Trim())}");
        }

        var steps = Tick.Plan(repo, OpenIssue.ParseList(list.Stdout), rules, models, new EventReader(events.Path));
        if (steps.Count == 0)
        {
            Console.WriteLine("no open issue waits for a stage");
        }

        var failed = 0;
        foreach (var step in steps)
        {
            if (step.Role is not { } role)
            {
                Console.WriteLine($"#{Num(step.Issue)}: waits, {step.Reason}");
                continue;
            }

            if (!apply)
            {
                Console.WriteLine($"#{Num(step.Issue)}: would run {role} ({step.Reason})");
                continue;
            }

            // checked here as well as in the stage: at the limit the stage would notify once per issue, every tick
            var limit = budgets.RateLimits.StageRunsPerDay;
            if (!new EventReader(events.Path).WithinDailyRuns(limit, DateTimeOffset.UtcNow))
            {
                Console.WriteLine($"the daily limit of {Num(limit)} stage runs (budgets.yml rate_limits.stage_runs_per_day) is reached; the rest waits for tomorrow");
                break;
            }

            Console.WriteLine($"#{Num(step.Issue)}: running {role} ({step.Reason})");
            var stage = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["root"] = root,
                ["product"] = product.Name,
                ["issue"] = Num(step.Issue),
                ["post"] = "true",
            };
            try
            {
                if (await StageCommand.RunAsync(role, stage, cancellationToken) != 0)
                {
                    failed++;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException or HttpRequestException or IOException
                or System.ComponentModel.Win32Exception)
            {
                // one issue's failure doesn't stop the others; the next tick tries it again
                failed++;
                Console.Error.WriteLine($"#{Num(step.Issue)}: {role} failed: {ex.Message}");
            }
        }

        if (!apply && steps.Any(s => s.Role is not null))
        {
            Console.Error.WriteLine("nothing ran; --apply runs them");
        }

        // after the stages, so a review that approved this tick is gated in it: Jev's merge gate (ADR-035),
        // only for a product attention.yml lets merge without Daniel; for any other, nothing
        var gated = false;
        try
        {
            gated = await MergeGateCommand.TickAsync(paths, product, apply, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or HttpRequestException or IOException)
        {
            failed++;
            Console.Error.WriteLine($"merge gate: {ex.Message}");
        }

        if (steps.Any(s => s.Role is not null) || gated)
        {
            await SyncBoardAsync(board, product, rules, apply, cancellationToken);
        }

        return failed == 0 ? 0 : 1;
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
