using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Factory.Core.Notify;

/// <summary>One observation of a run in Langfuse, cut down to what a diagnosis needs.</summary>
public sealed record ObservationSummary(string Name, string? Type, string? Level, string? StatusMessage, string? Model, string? Output, DateTimeOffset? StartTime);

/// <summary>Reads a run's observations from Langfuse.</summary>
public interface ILangfuseReader
{
    Task<IReadOnlyList<ObservationSummary>> ObservationsAsync(string traceId, DateTimeOffset around, CancellationToken cancellationToken);
}

/// <summary>
/// Langfuse's public API with a read-only Viewer key (ADR-020): GET /api/public/v2/observations
/// filtered by traceId, always within a bounded time range (the docs require it; the old /traces
/// endpoints were removed on 2026-11-16). Field names are read defensively.
/// </summary>
public sealed class HttpLangfuseReader(HttpClient http, string host, string publicKey, string secretKey) : ILangfuseReader
{
    public const int OutputCap = 2000;

    public async Task<IReadOnlyList<ObservationSummary>> ObservationsAsync(string traceId, DateTimeOffset around, CancellationToken cancellationToken)
    {
        var from = around.AddHours(-2).ToString("O", CultureInfo.InvariantCulture);
        var to = around.AddHours(2).ToString("O", CultureInfo.InvariantCulture);
        var url = new Uri($"{host.TrimEnd('/')}/api/public/v2/observations?traceId={Uri.EscapeDataString(traceId)}"
            + $"&fromStartTime={Uri.EscapeDataString(from)}&toStartTime={Uri.EscapeDataString(to)}"
            + "&fields=core,basic,time,io,metadata,model&limit=100");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{publicKey}:{secretKey}")));
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Langfuse answered HTTP {(int)response.StatusCode} for trace {traceId}");
        }

        return Parse(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    public static IReadOnlyList<ObservationSummary> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<ObservationSummary>();
        foreach (var o in data.EnumerateArray())
        {
            var output = o.TryGetProperty("output", out var out1) ? Text(out1) : null;
            result.Add(new ObservationSummary(
                Str(o, "name") ?? "?",
                Str(o, "type"),
                Str(o, "level"),
                Str(o, "statusMessage"),
                Str(o, "providedModelName") ?? Str(o, "model"),
                output is null ? null : Cap(output, OutputCap),
                DateTimeOffset.TryParse(Str(o, "startTime"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null));
        }

        return result.OrderBy(r => r.StartTime).ToList();
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? Text(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => e.GetRawText(),
    };

    public static string Cap(string text, int max) => text.Length <= max ? text : text[..max] + $"… [{text.Length - max} more characters]";
}
