using Factory.Core.Deploy;
using Factory.Core.GitHub;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Cli;

/// <summary>
/// factory deploy --product NAME [--apply] [--retry] [--check] [--root DIR]
///
/// The deploy step (ADR-062): when issues wait in status:merged and products/NAME/deploy.yml is
/// enabled, deploys main's head to staging on Railway, runs the smoke suite against it in the
/// sandbox, deploys it to production and checks its health; then the issues move to deployed. A
/// failure opens a bug and rolls production back. Without --apply it says what it would deploy and
/// changes nothing. A commit that failed isn't tried again until the next merge; --retry tries it
/// again. The tick runs it with --apply each round, in the background. Exit 0, or 1 when the deploy
/// failed or couldn't run.
/// </summary>
public static class DeployCommand
{
    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var paths = FactoryPaths.Discover(root);
        var product = ProductRegistration.Load(paths, Program.Require(o, "product"));
        if (o.ContainsKey("check"))
        {
            return await CheckAsync(paths, product, cancellationToken);
        }

        var result = await DeployAsync(paths, product, o.ContainsKey("apply"), o.ContainsKey("retry"), cancellationToken);
        if (result is null)
        {
            Console.WriteLine("another deploy of this product is running; this one does nothing");
            return 0;
        }

        Console.WriteLine($"deploy: {result.Kind.ToString().ToUpperInvariant()}, {result.Reason}{(result.BugUrl is null ? "" : " — " + result.BugUrl)}");
        return result.Kind is DeployKind.Failed or DeployKind.Error or DeployKind.RollbackFailed ? 1 : 0;
    }

    /// <summary>
    /// The tick's deploy step: nothing (null) for a product with no deploy.yml, or with no Railway
    /// tokens yet; otherwise the deploy, true when a status label moved. A failure is a line in the log.
    /// </summary>
    public static async Task<bool> TickAsync(FactoryPaths paths, ProductRegistration product, bool apply, CancellationToken cancellationToken)
    {
        try
        {
            var config = DeployConfig.Load(paths, product.Name);
            if (config is null || !config.Enabled)
            {
                return false;
            }

            var result = await DeployAsync(paths, product, apply, retry: false, cancellationToken);
            if (result is not null && result.Kind != DeployKind.Nothing)
            {
                Console.WriteLine($"deploy: {result.Reason}");
            }

            return result?.Moves == true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or HttpRequestException or IOException or ArgumentException
            or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine($"deploy: {ex.Message}");
            return false;
        }
    }

    /// <summary>The deploy under the product's deploy lock; null when another holds it.</summary>
    private static async Task<DeployResult?> DeployAsync(FactoryPaths paths, ProductRegistration product, bool apply, bool retry, CancellationToken cancellationToken)
    {
        var config = DeployConfig.Load(paths, product.Name)
            ?? throw new InvalidOperationException($"products/{product.Name}/{DeployConfig.FileName} doesn't exist: the factory doesn't deploy {product.Name}");
        using var held = TickLock.TryAcquire(FactoryState.DeployLockPath(product.Name));
        if (held is null)
        {
            return null;
        }

        var tokens = FactoryState.GitHub()
            ?? throw new InvalidOperationException($"the deploy needs the factory's GitHub token in {FactoryState.GitHubEnvPath()} (bash scripts/setup-github.sh)");
        var railwayTokens = RailwayTokens.Load(FactoryState.RailwayEnvPath(), product.Name, config.Production is not null);
        if (railwayTokens is null && apply)
        {
            throw new InvalidOperationException($"no Railway tokens in {FactoryState.RailwayEnvPath()} (bash scripts/setup-railway.sh {product.Name})");
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var gh = new GhCli(tokens);
        var run = new DeployRun(gh, railwayTokens is null ? new NoRailway() : new RailwayClient(http, railwayTokens), new SandboxSmokeRunner(new IncusSandbox(), product, config),
            new HttpHealthProbe(http), config, TransitionRules.Load(paths), new EventLog(FactoryState.EventsPath()).For(EventLog.NewJobId(), EventLog.ByTick),
            FactoryState.Notifier(http, Console.Error, paths), Console.Out);
        return await run.RunAsync(product.MainRepo, apply, retry, cancellationToken);
    }

    /// <summary>
    /// --check (scripts/setup-railway.sh runs it): deploy.yml loads, each environment's token reaches
    /// that environment in Railway with every service deploy.yml names, and Railway's schema has every
    /// operation the deploy step uses. Changes nothing. Exit 0 when all hold.
    /// </summary>
    private static async Task<int> CheckAsync(FactoryPaths paths, ProductRegistration product, CancellationToken cancellationToken)
    {
        var config = DeployConfig.Load(paths, product.Name)
            ?? throw new InvalidOperationException($"products/{product.Name}/{DeployConfig.FileName} doesn't exist");
        var tokens = RailwayTokens.Load(FactoryState.RailwayEnvPath(), product.Name, config.Production is not null)
            ?? throw new InvalidOperationException($"no {FactoryState.RailwayEnvPath()} (bash scripts/setup-railway.sh {product.Name})");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var railway = new RailwayClient(http, tokens);
        var ok = true;
        foreach (var target in new[] { config.Staging, config.Production }.OfType<DeployTarget>())
        {
            try
            {
                var env = await railway.OpenAsync(target, config.Services, cancellationToken);
                Console.WriteLine($"  ok    {target.Key}: the token reaches Railway environment '{env.Name}' with services {string.Join(", ", config.Services)}");
                foreach (var service in config.Services)
                {
                    var live = await env.ActiveAsync(service, cancellationToken);
                    Console.WriteLine($"  {(live is null ? "note " : "ok   ")} {target.Key}/{service}: {(live is null ? "no live deployment yet (deploy it once by hand; a rollback needs one)" : "live deployment " + live.Id)}");
                }

                var missing = await railway.MissingOperationsAsync(target, cancellationToken);
                if (missing.Count > 0)
                {
                    Console.WriteLine($"  FAIL  {target.Key}: Railway's API has no {string.Join(", ", missing)}");
                    ok = false;
                }
            }
            catch (RailwayException ex)
            {
                Console.WriteLine($"  FAIL  {target.Key}: {ex.Message}");
                ok = false;
            }
        }

        Console.WriteLine(config.Enabled ? "  ok    deploy.yml: enabled" : "  note  deploy.yml: enabled: false, so the tick doesn't deploy yet");
        return ok ? 0 : 1;
    }

    /// <summary>Without tokens a dry run still says what it would deploy; it never reaches Railway.</summary>
    private sealed class NoRailway : IRailway
    {
        public Task<IRailwayEnvironment> OpenAsync(DeployTarget target, IReadOnlyList<string> services, CancellationToken cancellationToken) =>
            throw new RailwayException("no Railway tokens");
    }
}
