using System.Globalization;
using System.Text.Json;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Cli;

/// <summary>
/// factory status --product NAME [--events N] [--root DIR]
///
/// Where the product's pipeline stands now (src/Factory.Core/Notify/StatusReport): whether a tick
/// runs, today's stage runs against the limit, the open issues per status with the last thing that
/// happened to each, what waits for Daniel, and the latest events. Reads only: GitHub's open issues
/// with the factory's token, and the event log. Exit 0.
/// </summary>
public static class StatusCommand
{
    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var paths = FactoryPaths.Discover(root);
        var product = ProductRegistration.Load(paths, Program.Require(o, "product"));
        var recent = o.TryGetValue("events", out var n) ? int.Parse(n, NumberStyles.None, CultureInfo.InvariantCulture) : 10;
        var rules = TransitionRules.Load(paths);
        var budgets = BudgetsConfig.Load(Path.Combine(paths.Config, "budgets.yml"));
        var tokens = FactoryState.GitHub()
            ?? throw new InvalidOperationException($"status reads the issues with the factory's GitHub token in {FactoryState.GitHubEnvPath()} (bash scripts/setup-github.sh)");
        var repo = product.MainRepo;

        var list = await new GhCli(tokens).RunAsync(repo,
            ["issue", "list", "--repo", repo, "--state", "open", "--limit", "1000", "--json", "number,title,labels"], null, cancellationToken);
        if (list.ExitCode != 0)
        {
            throw new InvalidOperationException($"gh issue list failed: {SecretMasker.Mask(list.Stderr.Trim())}");
        }

        // the lock is held while a tick runs; taking it for a moment and letting go is how to ask
        bool running;
        using (var probe = TickLock.TryAcquire(FactoryState.TickLockPath()))
        {
            running = probe is null;
        }

        Console.Write(StatusReport.Build(repo, Parse(list.Stdout), new EventReader(FactoryState.EventsPath()).All(), Order(rules),
            DateTimeOffset.UtcNow, budgets.RateLimits.StageRunsPerDay, running, recent));
        return 0;
    }

    /// <summary>Statuses in the order transitions.yml first names them: the pipeline's order.</summary>
    public static IReadOnlyList<string> Order(TransitionRules rules) =>
        [.. rules.All.SelectMany(t => new[] { t.From, t.To }).Distinct(StringComparer.Ordinal)];

    public static IReadOnlyList<StatusIssue> Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return [.. doc.RootElement.EnumerateArray().Select(i => new StatusIssue(
                i.GetProperty("number").GetInt32(),
                i.GetProperty("title").GetString() ?? "",
                [.. i.GetProperty("labels").EnumerateArray().Select(l => l.GetProperty("name").GetString() ?? "")])
            {
                Author = i.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("login", out var l) ? l.GetString() : null,
                WaitsFor = i.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String
                    ? OpenIssue.Dependencies(i.GetProperty("title").GetString(), body.GetString())
                    : [],
            })];
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException("gh issue list returned no issue list", ex);
        }
    }
}
