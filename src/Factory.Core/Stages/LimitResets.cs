using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Factory.Core.Stages;

/// <summary>When a provider's usage limit resets, as it said when it refused a run, and when it said so.</summary>
public sealed record LimitReset(DateTimeOffset Until, DateTimeOffset RefusedAt)
{
    /// <summary>How long a refusal keeps the provider last in line: then one run asks again, in case the plan was raised.</summary>
    public static readonly TimeSpan AskAgainAfter = TimeSpan.FromDays(1);

    /// <summary>Whether to try every other provider first at <paramref name="now"/>.</summary>
    public bool GoesLast(DateTimeOffset now) => Until > now && now - RefusedAt < AskAgainAfter;
}

/// <summary>
/// Reads the reset date some providers put in their usage-limit error (ADR-152), and what the factory's events know of it.
/// Qwen writes "The quota will reset at 01-20 16:00:00 UTC."; a provider that names no date is tried as before.
/// </summary>
public static partial class LimitResets
{
    /// <summary>A date further away than this isn't believed: the longest plan window is a month.</summary>
    public static readonly TimeSpan Furthest = TimeSpan.FromDays(35);

    /// <summary>The reset date in a provider's error; null when it names none, one that passed, or one too far away.</summary>
    public static DateTimeOffset? Read(string? error, DateTimeOffset now)
    {
        if (error is null || ResetAt().Match(error) is not { Success: true } m)
        {
            return null;
        }

        // without a year it is the next such date: a reset in January, read in December
        int[] years = m.Groups["year"].Success ? [int.Parse(m.Groups["year"].Value, CultureInfo.InvariantCulture)] : [now.UtcDateTime.Year, now.UtcDateTime.Year + 1];
        foreach (var year in years)
        {
            if (DateTimeOffset.TryParseExact($"{year:0000}-{m.Groups["date"].Value} {m.Groups["time"].Value}", "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
                && at > now && at - now <= Furthest)
            {
                return at;
            }
        }

        return null;
    }

    /// <summary>
    /// Each provider family's last known reset that is still ahead, from the runs' <c>limit_resets</c>. A run the family
    /// answered since then ends it: the plan was raised or renewed early.
    /// </summary>
    public static IReadOnlyDictionary<string, LimitReset> Known(IEnumerable<JsonObject> events, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(events);
        var known = new Dictionary<string, LimitReset>(StringComparer.Ordinal);
        foreach (var e in events)
        {
            if (Spend.Ts(e) is not { } at || at > now)
            {
                continue;
            }

            if (e["model"] is JsonValue && e["family"]?.ToString() is { Length: > 0 } family && !Tick.IsThrottledError(e["error"]?.ToString()))
            {
                known.Remove(family);
            }

            foreach (var (name, value) in e["limit_resets"] as JsonObject ?? [])
            {
                if (DateTimeOffset.TryParse(value?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until))
                {
                    known[name] = new LimitReset(until, at);
                }
            }
        }

        return known.Where(k => k.Value.Until > now).ToDictionary(k => k.Key, k => k.Value, StringComparer.Ordinal);
    }

    /// <summary>
    /// The models.yml providers in the same order, those at a limit with a known reset last. None is left out: when every
    /// other one is at its limit too, asking costs a second.
    /// </summary>
    public static IReadOnlyList<string> Last(ModelsConfig models, IEnumerable<string> providers, IReadOnlyDictionary<string, LimitReset> known, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(known);
        return [.. providers.OrderBy(p => known.TryGetValue(models.Providers[p].Provider, out var reset) && reset.GoesLast(now))];
    }

    [GeneratedRegex(@"\breset at (?:(?<year>20\d\d)-)?(?<date>\d\d-\d\d) (?<time>\d\d:\d\d:\d\d) UTC\b", RegexOptions.CultureInvariant)]
    private static partial Regex ResetAt();
}
