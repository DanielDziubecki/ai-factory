using Factory.Core.GitHub;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Cli;

/// <summary>
/// factory schedule --product NAME [--apply] [--root DIR]
///
/// Moves the product's planned tickets into the spec loop (planned → refining) and its ready
/// tickets into development (ready → in-dev, ADR-026), in the plan's order, as far as budgets.yml
/// `wip_refining` and `wip_in_dev` allow and once every dependency is merged or deployed (src/Factory.Core/Plans/Scheduler). Without --apply it only shows what it would do.
/// Prints one line per planned ticket; exit 0.
/// </summary>
public static class ScheduleCommand
{
    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var paths = FactoryPaths.Discover(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var rules = TransitionRules.Load(paths);
        var budgets = BudgetsConfig.Load(Path.Combine(paths.Config, "budgets.yml"));
        var product = ProductRegistration.Load(paths, Program.Require(o, "product"));
        var tokens = FactoryState.GitHub()
            ?? throw new InvalidOperationException($"the scheduler needs the factory's GitHub token in {FactoryState.GitHubEnvPath()} (bash scripts/setup-github.sh)");
        var apply = o.ContainsKey("apply");

        var decisions = new List<ScheduleDecision>();
        foreach (var (lane, limit) in Lanes(budgets))
        {
            decisions.AddRange(await new Scheduler(rules, new PlanStore(FactoryState.PlansPath()), new GhCli(tokens),
                    new EventLog(FactoryState.EventsPath()), limit, lane: lane, factoryLogin: tokens.Login)
                .RunAsync(product.MainRepo, apply, cancellationToken));
        }

        if (decisions.Count == 0)
        {
            Console.WriteLine("no ticket is waiting in status:planned or status:ready");
        }

        foreach (var d in decisions)
        {
            var verb = d.Picked ? apply ? "moved" : "would move" : "stays";
            Console.WriteLine($"#{d.Issue} {d.Key}: {verb}, {d.Reason}");
        }

        if (!apply && decisions.Any(d => d.Picked))
        {
            Console.Error.WriteLine("nothing changed; --apply moves them");
        }

        return 0;
    }

    /// <summary>Both lanes with their budgets.yml limits: the spec loop first, then development (ADR-026).</summary>
    public static IEnumerable<(SchedulerLane Lane, int Limit)> Lanes(BudgetsConfig budgets) =>
    [
        (SchedulerLane.Spec, budgets.RateLimits.WipRefining),
        (SchedulerLane.Development, budgets.RateLimits.WipInDev),
    ];
}
