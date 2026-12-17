using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Core.Stages;

namespace Factory.Core.Notify;

/// <summary>
/// The daily summary's lines per product (ADR-060): each product's runs, estimated cost and the runs
/// that needed a human, named by the product's name where products/ registers its repo, else by the repo.
/// Events about the whole factory (no repo) are left out; nothing is said when no run names a repo.
/// </summary>
public static class ProductSummary
{
    private static readonly HashSet<string> ForHuman = new(StringComparer.Ordinal) { "needs_human", "escalate", "budget_exceeded" };

    public static IReadOnlyList<string> Lines(IEnumerable<JsonObject> runs, IReadOnlyList<ProductRegistration> products)
    {
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(products);
        var groups = runs
            .Where(e => e["repo"]?.ToString() is { Length: > 0 })
            .GroupBy(e => NameOf(e["repo"]!.ToString(), products), StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
        if (groups.Count == 0)
        {
            return [];
        }

        var lines = new List<string> { "Per product:" };
        foreach (var g in groups)
        {
            var cost = g.Sum(e => e["cost_usd"] is JsonValue v && v.TryGetValue<double>(out var c) && c > 0 ? c : 0);
            var human = g.Count(e => ForHuman.Contains(e["outcome"]?.ToString() ?? ""));
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"- {g.Key}: {g.Count()} run(s), ${cost:0.00}{(human > 0 ? $", {human} for you" : "")}"));
        }

        return lines;
    }

    /// <summary>The product whose main repo it is, else the repo itself.</summary>
    public static string NameOf(string repo, IReadOnlyList<ProductRegistration> products)
    {
        ArgumentNullException.ThrowIfNull(products);
        return products.FirstOrDefault(p => p.IsMainRepo(repo))?.Name ?? repo;
    }
}
