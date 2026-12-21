using System.Globalization;
using System.Text.Json;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Ui;

namespace Factory.Cli;

/// <summary>
/// factory metrics [--product NAME] [--days N | --since-commit SHA | --since TIME] [--json] [--root DIR]
///
/// How well the factory turns issues into merged code (ADR-083), per product and for the whole
/// factory, over the last N days (default 7) and the N days before: first-pass rates, why stages
/// ran again, cost and time per merged ticket, how often Daniel was needed, work left after a merge
/// and failed runs, and how much of the backlog is done (ADR-111). Reads the event log and the issues
/// (titles for follow-ups, statuses and milestones for the backlog). With --since-commit, the window starts when
/// the factory first ran on that commit, and "before" is as long before it: did that change help (ADR-134)?
/// --since takes the time itself (ISO 8601). Exit 0.
/// </summary>
public static class MetricsCommand
{
    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var paths = FactoryPaths.Discover(root);
        var products = o.TryGetValue("product", out var name)
            ? [ProductRegistration.Load(paths, name)]
            : ProductRegistration.All(paths, e => Console.Error.WriteLine(e));
        var days = o.TryGetValue("days", out var d) ? int.Parse(d, NumberStyles.None, CultureInfo.InvariantCulture) : 7;
        var tokens = FactoryState.GitHub()
            ?? throw new InvalidOperationException($"metrics reads issue titles with the factory's GitHub token in {FactoryState.GitHubEnvPath()} (bash scripts/setup-github.sh)");
        var gh = new GhCli(tokens);
        var followUps = new List<FollowUp>();
        var backlog = new Dictionary<string, IReadOnlyList<BacklogIssue>>(StringComparer.Ordinal);
        foreach (var p in products)
        {
            var list = await gh.RunAsync(p.MainRepo,
                ["issue", "list", "--repo", p.MainRepo, "--state", "all", "--limit", "1000", "--json", "number,title,state,labels,milestone"], null, cancellationToken);
            if (list.ExitCode != 0)
            {
                throw new InvalidOperationException($"gh issue list failed: {SecretMasker.Mask(list.Stderr.Trim())}");
            }

            followUps.AddRange(FollowUps(p.MainRepo, list.Stdout));
            backlog[p.MainRepo] = Backlog.Parse(list.Stdout);
        }

        var events = new EventReader(FactoryState.EventsPath()).All();
        DateTimeOffset? since = o.TryGetValue("since-commit", out var sha)
            ? Metrics.FirstRunOn(events, sha) ?? throw new InvalidOperationException($"no event names factory commit {sha}: the factory hasn't run on it yet")
            : o.TryGetValue("since", out var at) ? DateTimeOffset.Parse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) : null;
        var scopes = Metrics.WithBacklog(Metrics.Build(events, [.. products.Select(p => (p.Name, p.MainRepo))],
            followUps, DateTimeOffset.UtcNow, days, since), backlog);
        Console.Write(o.ContainsKey("json") ? JsonSerializer.Serialize(scopes, Json) + "\n" : Metrics.Render(scopes));
        return 0;
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true };

    /// <summary>The follow-ups among a repo's issues (`gh issue list --json number,title`).</summary>
    public static IReadOnlyList<FollowUp> FollowUps(string repo, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return [.. doc.RootElement.EnumerateArray()
                .Select(i => (Number: i.GetProperty("number").GetInt32(), Parents: OpenIssue.Dependencies(i.GetProperty("title").GetString(), null)))
                .Where(x => x.Parents.Count > 0)
                .Select(x => new FollowUp(repo, x.Number, x.Parents[0]))];
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException("gh issue list returned no issue list", ex);
        }
    }
}
