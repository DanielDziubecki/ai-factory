using System.Text.Json;
using System.Text.Json.Nodes;

namespace Factory.Core.Stages;

/// <summary>
/// The JSON object in a model's answer. Models are told to answer with JSON only, but often wrap
/// it in a ```json fence or a sentence; this takes the outermost object and nothing else.
/// </summary>
public static class JsonOutput
{
    public static JsonObject? Extract(string text)
    {
        var start = text.IndexOf('{', StringComparison.Ordinal);
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text[start..(end + 1)]) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
