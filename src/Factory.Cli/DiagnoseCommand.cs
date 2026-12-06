using Factory.Core.Notify;

namespace Factory.Cli;

/// <summary>
/// factory diagnose --trace ID | --last
/// One run's diagnosis (ADR-020): its line in events.jsonl and, with a Viewer key, its
/// observations in Langfuse. Read-only; prints Markdown.
/// </summary>
public static class DiagnoseCommand
{
    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var events = new EventReader(FactoryState.EventsPath());
        var e = o.TryGetValue("trace", out var traceId)
            ? events.ByTrace(traceId) ?? throw new ArgumentException($"no event with trace {traceId} in {FactoryState.EventsPath()}")
            : o.ContainsKey("last")
                ? events.LastWithOutcome("needs_human", "escalate", "budget_exceeded") ?? throw new ArgumentException("no run that needed a human")
                : throw new ArgumentException("give --trace ID or --last");

        using var http = new HttpClient();
        IReadOnlyList<ObservationSummary> observations = [];
        var reader = FactoryState.LangfuseViewer(http, Console.Error);
        var trace = e["trace_id"]?.ToString();
        if (reader is not null && trace is not null && DateTimeOffset.TryParse(e["ts"]?.ToString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var ts))
        {
            try
            {
                observations = await reader.ObservationsAsync(trace, ts, cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException)
            {
                Console.Error.WriteLine($"warning: couldn't read the trace from Langfuse ({ex.Message}); using the event only");
            }
        }

        Console.WriteLine(Diagnosis.FromEvent(e, observations).ToMarkdown());
        return 0;
    }
}
