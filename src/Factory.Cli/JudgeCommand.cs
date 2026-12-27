using Factory.Core.Friction;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Factory.Core.Ui;

namespace Factory.Cli;

/// <summary>
/// factory judge [--apply] [--root DIR]
///
/// The factory's daily judge of its own behaviour (ADR-057): code, not a model. Reads events.jsonl
/// over friction.yml's window (every registered product's events, ADR-060, ADR-165), and the open issues of each
/// registered product that isn't paused, and finds recurring
/// friction (factory/config/friction.yml). Prints what it found and what it would do; with --apply
/// it opens one issue per new finding in the factory's repo (at most budgets.yml
/// rate_limits.friction_issues_per_day a day) and updates the count of one already open. Meant to
/// run once a day from cron (docs/SETUP.md); without --apply it changes nothing. Exit 0.
/// </summary>
public static class JudgeCommand
{
    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var paths = FactoryPaths.Discover(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var config = FrictionConfig.Load(Path.Combine(paths.Config, "friction.yml"));
        var budgets = BudgetsConfig.Load(Path.Combine(paths.Config, "budgets.yml"));
        var models = ModelsConfig.Load(Path.Combine(paths.Config, "models.yml"));
        var rules = TransitionRules.Load(paths);
        var apply = o.ContainsKey("apply");
        var now = DateTimeOffset.UtcNow;
        var events = new EventLog(FactoryState.EventsPath());

        var tokens = FactoryState.GitHub();
        if (tokens is null && apply)
        {
            throw new InvalidOperationException($"the judge needs the factory's GitHub token in {FactoryState.GitHubEnvPath()} to file issues (bash scripts/setup-github.sh)");
        }

        // the open issues of every registered product, for the stuck detector; without a token, none.
        // A paused product's issues wait because Daniel paused it, not friction; a product GitHub won't
        // list is said and left out, and the others go on (as the tick does, ADR-060)
        var open = new Dictionary<string, IReadOnlyList<OpenIssue>>(StringComparer.Ordinal);
        GhCli? gh = tokens is null ? null : new GhCli(tokens);
        if (gh is null)
        {
            Console.Error.WriteLine("warning: no GitHub token: stuck issues aren't judged and known friction issues aren't read");
        }
        else
        {
            var control = new FactoryControl(FactoryState.ControlPath());
            foreach (var product in ProductRegistration.All(paths, why => Console.Error.WriteLine($"warning: {why}")))
            {
                if (control.PausedFor(product.Name))
                {
                    Console.Error.WriteLine($"{product.Name} is paused: its issues aren't judged stuck");
                    continue;
                }

                var list = await gh.RunAsync(product.MainRepo, ["issue", "list", "--repo", product.MainRepo, "--state", "open", "--limit", "1000", "--json", "number,labels,createdAt"], null, cancellationToken);
                if (list.ExitCode != 0)
                {
                    Console.Error.WriteLine($"warning: gh issue list failed for {product.MainRepo} ({SecretMasker.Mask(list.Stderr.Trim())}); its issues aren't judged stuck");
                    continue;
                }

                open[product.MainRepo] = OpenIssue.ParseList(list.Stdout);
            }
        }

        var world = new JudgeWorld(open, Tick.StageStatuses(rules, models)) { Repos = JudgeWorld.RegisteredRepos(paths, config.Repo) };
        var findings = Detectors.Find(new EventReader(events.Path).All(), config, budgets, world, now);
        var filer = gh is null ? null : new FrictionFiler(gh, tokens!.Login, config, events, Console.Error);
        var known = filer is null ? [] : await filer.KnownAsync(cancellationToken);
        var steps = FrictionIssues.Plan(findings, known, budgets.RateLimits.FrictionIssuesPerDay, now);

        Console.WriteLine(FrictionIssues.Report(findings, steps, config, now));
        if (!apply)
        {
            foreach (var step in steps.Where(s => s.Action == FrictionAction.Open))
            {
                Console.WriteLine($"---- would open in {config.Repo}: {FrictionIssues.Title(step.Finding)}");
                Console.WriteLine(FrictionIssues.Body(step, config, now));
            }

            Console.Error.WriteLine("nothing changed; --apply files them");
            return 0;
        }

        await filer!.ApplyAsync(steps, now, cancellationToken);
        return 0;
    }
}
