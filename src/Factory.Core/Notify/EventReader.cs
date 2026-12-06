using System.Text.Json;
using System.Text.Json.Nodes;

namespace Factory.Core.Notify;

/// <summary>Reads the factory's events.jsonl: one JSON object per line, written by the executor.</summary>
public sealed class EventReader(string path)
{
    public IReadOnlyList<JsonObject> All()
    {
        if (!File.Exists(path))
        {
            return [];
        }

        var events = new List<JsonObject>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                if (JsonNode.Parse(line) is JsonObject e)
                {
                    events.Add(e);
                }
            }
            catch (JsonException)
            {
                // a broken line is skipped, not fatal: the log is append-only and must stay readable
            }
        }

        return events;
    }

    public JsonObject? ByTrace(string traceId) => All().LastOrDefault(e => e["trace_id"]?.ToString() == traceId);

    public JsonObject? LastWithOutcome(params string[] outcomes) =>
        All().LastOrDefault(e => outcomes.Contains(e["outcome"]?.ToString(), StringComparer.Ordinal));

    public IReadOnlyList<JsonObject> Since(DateTimeOffset from) =>
        All().Where(e => DateTimeOffset.TryParse(e["ts"]?.ToString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var ts) && ts >= from).ToList();

    /// <summary>
    /// True if fewer than <paramref name="limit"/> stage runs started since midnight UTC
    /// (budgets.yml rate_limits.stage_runs_per_day; a budget refusal isn't a run).
    /// </summary>
    public bool WithinDailyRuns(int limit, DateTimeOffset now) =>
        limit <= 0 || Since(new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero)).Count(e => e["outcome"]?.ToString() != "budget_exceeded") < limit;
}
