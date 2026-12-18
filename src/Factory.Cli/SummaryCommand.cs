using System.Globalization;
using System.Text;
using Factory.Core.Attention;
using Factory.Core.Friction;
using Factory.Core.Notify;
using Factory.Core.Stages;

namespace Factory.Cli;

/// <summary>
/// factory summary [--hours 24] [--notify] [--root DIR]
/// What the factory did lately, from events.jsonl: runs per outcome, the estimated cost, and the
/// runs that needed a human, after the panel's brief on what needs Daniel now (ADR-080). --notify sends it as a normal-priority notification (the daily
/// summary of ADR-021; schedule it with a systemd timer or cron, docs/SETUP.md).
/// </summary>
public static class SummaryCommand
{
    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var hours = o.TryGetValue("hours", out var h) ? int.Parse(h, CultureInfo.InvariantCulture) : 24;
        var since = DateTimeOffset.UtcNow.AddHours(-hours);
        // the tick's journaled waits (ADR-041) are no runs
        var runs = new EventReader(FactoryState.EventsPath()).Since(since).Where(e => !EventReader.IsWait(e)).ToList();
        // ADR-060: the products by name; outside a checkout the lines name the repos
        var products = Products(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));

        var sb = new StringBuilder();
        // ADR-080: the panel's brief on what needs Daniel, first: the same one the page shows
        foreach (var line in Factory.Core.Chat.InboxBriefView.Lines(new Factory.Core.Chat.InboxBriefStore(FactoryState.InboxBriefPath()).Load(), DateTimeOffset.UtcNow))
        {
            sb.AppendLine(line);
        }

        sb.AppendLine(CultureInfo.InvariantCulture, $"Last {hours} h: {runs.Count} run(s).");
        foreach (var group in runs.GroupBy(e => e["outcome"]?.ToString() ?? "?").OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"- {group.Key}: {group.Count()}");
        }

        var cost = runs.Sum(e => e["cost_usd"]?.GetValue<double>() ?? 0);
        sb.AppendLine(CultureInfo.InvariantCulture, $"Estimated cost at API prices: ${cost:0.00} (billed to the subscriptions).");
        foreach (var line in ProductSummary.Lines(runs, products))
        {
            sb.AppendLine(line);
        }

        var attention = runs.Where(e => e["outcome"]?.ToString() is "needs_human" or "escalate" or "budget_exceeded" or Factory.Core.Deploy.DeployRun.OnRollbackFailed).ToList();
        if (attention.Count > 0)
        {
            sb.AppendLine("Needed a human:");
            foreach (var e in attention.TakeLast(10))
            {
                var error = e["error"]?.ToString();
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"- {e["stage"]} {ProductSummary.NameOf(e["repo"]?.ToString() ?? "?", products)}: {e["outcome"]}{(error is null ? "" : " - " + HttpLangfuseReader.Cap(error, 120))}");
            }
        }

        foreach (var line in MergeGate.Summary(runs))
        {
            sb.AppendLine(line);
        }

        // ADR-057: what the judge filed about the factory itself, and what factory-ops proposed
        var friction = Path.Combine(FactoryPaths.Discover(o.GetValueOrDefault("root", Directory.GetCurrentDirectory())).Config, "friction.yml");
        if (File.Exists(friction))
        {
            foreach (var line in FrictionReport.SummaryLines(runs, FrictionConfig.Load(friction).Repo, since))
            {
                sb.AppendLine(line);
            }
        }

        // ADR-062: what each deploy came to
        foreach (var line in Factory.Core.Deploy.DeployRun.Summary(runs))
        {
            sb.AppendLine(line);
        }

        var text = SecretMasker.Mask(sb.ToString());
        Console.WriteLine(text);
        if (o.ContainsKey("notify"))
        {
            using var http = new HttpClient();
            await FactoryState.NotifyAsync(FactoryState.Notifier(http, Console.Error),
                new Notification($"Factory: {runs.Count} run(s) in {hours} h, {attention.Count} for you", text, Urgency.Normal, null, ["clipboard"]),
                Console.Error, cancellationToken);
        }

        return 0;
    }

    private static IReadOnlyList<ProductRegistration> Products(string root)
    {
        try
        {
            return ProductRegistration.All(FactoryPaths.Discover(Path.GetFullPath(root)));
        }
        catch (FileNotFoundException)
        {
            return [];
        }
    }
}
