using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.Stages;

namespace Factory.Core.Attention;

/// <summary>
/// One answer from Jev, as the Decisions API returns it: its type (`noul`, `choice`, … or
/// `refusal`), the value for that type, and the confidence when given. Anything else is not an
/// answer, and the caller fails closed on it.
/// </summary>
public sealed record JevAnswer(string Type, double? Noul, string? Choice, IReadOnlyDictionary<string, double> Probabilities, double? Confidence)
{
    public bool Refused => Type == "refusal";
}

/// <summary>Jev couldn't be asked or gave no readable answer (HTTP error, timeout, a changed answer shape).</summary>
public sealed class JevUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Asks Jev typed questions about one state (ADR-012). An interface: the Decisions API is alpha.</summary>
public interface IJev
{
    /// <summary>The model that answered, and one answer per question key; a key without an answer is missing.</summary>
    Task<(string Model, IReadOnlyDictionary<string, JevAnswer> Answers)> AskAsync(string state, IReadOnlyDictionary<string, JevQuestion> questions, CancellationToken cancellationToken);
}

/// <summary>
/// Jev through OpenRouter's Decisions API (`POST /api/alpha/decisions`), from the executor on the
/// VPS, never from a sandbox (ADR-024). The key travels only in the Authorization header; errors
/// never quote the request.
/// </summary>
public sealed class OpenRouterJev(HttpClient http, AttentionConfig config, string apiKey) : IJev
{
    public async Task<(string Model, IReadOnlyDictionary<string, JevAnswer> Answers)> AskAsync(string state, IReadOnlyDictionary<string, JevQuestion> questions, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, config.Jev.Endpoint)
        {
            Content = new StringContent(Body(config, state, questions).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(config.Jev.TimeoutSeconds));
        string text;
        System.Net.HttpStatusCode status;
        try
        {
            using var response = await http.SendAsync(request, timeout.Token);
            status = response.StatusCode;
            text = await response.Content.ReadAsStringAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new JevUnavailableException(ex is OperationCanceledException
                ? $"Jev didn't answer within {config.Jev.TimeoutSeconds.ToString(CultureInfo.InvariantCulture)} s"
                : $"Jev couldn't be reached: {ex.Message}", ex);
        }

        if ((int)status is < 200 or > 299)
        {
            throw new JevUnavailableException($"Jev answered HTTP {((int)status).ToString(CultureInfo.InvariantCulture)}{ErrorMessage(text)}");
        }

        return Parse(text);
    }

    /// <summary>The request body: the pinned model, the state, the questions with the shared instructions, and the provider routing.</summary>
    public static JsonObject Body(AttentionConfig config, string state, IReadOnlyDictionary<string, JevQuestion> questions)
    {
        var qs = new JsonObject();
        foreach (var (key, q) in questions)
        {
            var spec = new JsonObject
            {
                ["type"] = q.Type,
                ["instructions"] = string.IsNullOrWhiteSpace(config.CommonInstructions) ? q.Instructions : $"{config.CommonInstructions.Trim()} {q.Instructions}",
            };
            if (q.Criteria.Count > 0)
            {
                var criteria = new JsonObject();
                foreach (var (option, meaning) in q.Criteria)
                {
                    criteria[option] = meaning;
                }

                spec["criteria"] = criteria;
            }

            qs[key] = spec;
        }

        return new JsonObject
        {
            ["model"] = config.Jev.Model,
            ["state"] = state,
            ["questions"] = qs,
            ["provider"] = new JsonObject
            {
                ["zdr"] = config.Jev.Provider.Zdr,
                ["data_collection"] = config.Jev.Provider.DataCollection,
                ["allow_fallbacks"] = config.Jev.Provider.AllowFallbacks,
            },
        };
    }

    /// <summary>Reads `{"model": …, "answers": {key: {"type": …, …}}}`; anything else is unavailable.</summary>
    public static (string Model, IReadOnlyDictionary<string, JevAnswer> Answers) Parse(string json)
    {
        try
        {
            var root = JsonNode.Parse(json) as JsonObject ?? throw new JsonException("not an object");
            if (root["answers"] is not JsonObject answers)
            {
                throw new JsonException("no answers");
            }

            var result = new Dictionary<string, JevAnswer>(StringComparer.Ordinal);
            foreach (var (key, node) in answers)
            {
                if (node is not JsonObject a || a["type"] is not JsonValue t || !t.TryGetValue<string>(out var type))
                {
                    continue;   // an answer without a type is no answer: the key counts as missing
                }

                var probabilities = new Dictionary<string, double>(StringComparer.Ordinal);
                if (a["probabilities"] is JsonObject p)
                {
                    foreach (var (option, value) in p)
                    {
                        if (Number(value) is { } d)
                        {
                            probabilities[option] = d;
                        }
                    }
                }

                result[key] = new JevAnswer(type, Number(a["noul"]), a["choice"] is JsonValue c && c.TryGetValue<string>(out var choice) ? choice : null,
                    probabilities, Number(a["confidence"]));
            }

            return (root["model"]?.ToString() ?? "?", result);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            throw new JevUnavailableException("Jev's answer wasn't in the shape the factory knows (the Decisions API is alpha)", ex);
        }
    }

    private static double? Number(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : null;

    // OpenRouter's own error message, short and masked; never the request
    private static string ErrorMessage(string body)
    {
        try
        {
            var message = JsonNode.Parse(body)?["error"]?["message"]?.ToString();
            if (string.IsNullOrWhiteSpace(message))
            {
                return "";
            }

            message = message.ReplaceLineEndings(" ");
            return ": " + SecretMasker.Mask(message.Length <= 200 ? message : message[..200] + "…");
        }
        catch (JsonException)
        {
            return "";
        }
    }
}
