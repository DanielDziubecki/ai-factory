using System.Text.Json.Nodes;

namespace Factory.Core.Stages;

/// <summary>
/// Picks a role's provider from its pool by load (ADR-107): the one whose share of the subscriptions' work in
/// the last week is smallest against its <c>share</c> in models.yml goes first, so a busy Claude hands work to
/// an idle ChatGPT or Qwen. Load is the weighted tokens the factory's own events record per provider family
/// (ADR-139); an event without a load is older than that count and left out. Nothing is read from the providers. A provider to avoid (the author of the work a reviewer judges) never comes up.
/// </summary>
public static class ProviderBalance
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    /// <summary>The pool's providers, least loaded first; <paramref name="avoid"/> is left out.</summary>
    public static IReadOnlyList<string> Order(ModelsConfig models, IReadOnlyList<string> pool, IEnumerable<JsonObject> events, DateTimeOffset now, string? avoid = null)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(events);
        var since = now - Window;
        var loads = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var e in events)
        {
            if (e["family"]?.ToString() is not { Length: > 0 } family
                || e["ts"] is not JsonValue ts || !ts.TryGetValue<DateTimeOffset>(out var at) || at < since)
            {
                continue;
            }

            loads[family] = loads.GetValueOrDefault(family) + (LoadOf(e) ?? 0);
        }

        return [.. pool.Where(p => p != avoid && models.Providers.ContainsKey(p))
            .Select((p, i) => (Name: p, Index: i, Load: loads.GetValueOrDefault(models.Providers[p].Provider) / Math.Max(0.01, models.Providers[p].Share)))
            .OrderBy(p => p.Load).ThenBy(p => p.Index)
            .Select(p => p.Name)];
    }

    /// <summary>The models.yml provider of the latest run of <paramref name="role"/> on the issue, from its family; null if none ran.</summary>
    public static string? LastProvider(ModelsConfig models, IEnumerable<JsonObject> events, string repo, int issue, string role)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(events);
        var family = events.LastOrDefault(e => e["repo"]?.ToString() == repo && e["issue"] is JsonValue n && n.TryGetValue<int>(out var i) && i == issue
            && e["stage"]?.ToString() == role && e["family"]?.ToString() is { Length: > 0 })?["family"]?.ToString();
        return family is null ? null : models.Providers.FirstOrDefault(p => p.Value.Provider == family).Key;
    }

    /// <summary>The event's weighted tokens; null on an event from before they were counted (ADR-139).</summary>
    public static double? LoadOf(JsonObject e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return e["load"] is JsonValue v && v.TryGetValue<double>(out var n) && n >= 0 ? n : null;
    }
}
