using Factory.Core.GitHub;
using Factory.Core.Stages;

namespace Factory.Cli;

/// <summary>
/// factory product add NAME --repo OWNER/NAME [--memory 8GiB] [--disk 30GiB] [--apply] [--root DIR]
///
/// Registers a product (ADR-060, src/Factory.Core/Stages/ProductSetup): checks with the factory's
/// GitHub account that the repo exists and can be pushed to, sets labels.yml's labels there, and writes
/// products/NAME/sandbox.env for a PR (risk:high, Daniel merges). Without --apply it changes nothing.
/// It runs no sudo: it prints the sandbox step for Daniel. Exit 0, 1 when refused.
/// </summary>
public static class ProductCommand
{
    public static async Task<int> RunAsync(string verb, string name, Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        if (verb != "add")
        {
            throw new ArgumentException($"factory product knows only add, not {verb}");
        }

        var root = Path.GetFullPath(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var paths = FactoryPaths.Discover(root);
        var tokens = FactoryState.GitHub()
            ?? throw new InvalidOperationException($"`product add` checks the repo with the factory's GitHub token in {FactoryState.GitHubEnvPath()} (bash scripts/setup-github.sh)");
        var labels = FactoryLabel.Parse(await File.ReadAllTextAsync(Path.Combine(paths.Config, "labels.yml"), cancellationToken));
        var apply = o.ContainsKey("apply");
        var result = await new ProductSetup(new GhCli(tokens)).AddAsync(paths, name, Program.Require(o, "repo"),
            o.GetValueOrDefault("memory"), o.GetValueOrDefault("disk"), labels, apply, cancellationToken);
        foreach (var line in result.Lines)
        {
            Console.WriteLine(line);
        }

        if (!result.Ok)
        {
            return 1;
        }

        if (!apply)
        {
            Console.WriteLine();
            Console.WriteLine(result.SandboxEnv);
            Console.Error.WriteLine("nothing changed; --apply does it");
            return 0;
        }

        Console.WriteLine($"""

            Next:
            1. A PR with products/{name}/ (risk:high: Daniel reviews and merges it). Until it is on main
               in ~/src/ai-factory, the tick doesn't see the product.
            2. Daniel, on the VPS in ~/src/ai-factory after `git pull` (root; the factory never runs sudo):
                 sudo bash scripts/sandbox.sh create {name}
               then the rest of docs/SETUP.md §8 for it: provision, the agent's logins, repos, snapshot.
            3. The board: factory board --product {name} --create --apply
            4. The product repo's workflows and FACTORY_HUMANS come from scripts/bootstrap-product.sh (§7),
               and its plan from the planner. The tick (`tick --all`) picks the product up by itself.
            """);
        return 0;
    }
}
