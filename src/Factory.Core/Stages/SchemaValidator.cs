using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;

namespace Factory.Core.Stages;

/// <summary>
/// Validates stage outputs against factory/schemas. All schemas share one base address, so a
/// $ref such as "escalation.schema.json" resolves to the schema with that file name. The schemas
/// a schema refers to are built first.
/// </summary>
public sealed class SchemaValidator
{
    private static readonly Uri BaseUri = new("https://ai-factory.invalid/");
    private readonly Dictionary<string, JsonSchema> _schemas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _texts = new(StringComparer.Ordinal);

    public SchemaValidator(string schemasFolder)
    {
        var options = new BuildOptions { SchemaRegistry = new SchemaRegistry() };
        var pending = Directory.GetFiles(schemasFolder, "*.schema.json")
            .ToDictionary(f => Path.GetFileName(f), File.ReadAllText, StringComparer.Ordinal);
        foreach (var (name, text) in pending)
        {
            _texts[name] = text;
        }

        // a schema whose $refs aren't built yet fails; build the others and come back to it
        while (pending.Count > 0)
        {
            var built = 0;
            foreach (var (name, text) in pending.ToList())
            {
                try
                {
                    _schemas[name] = JsonSchema.FromText(text, options, new Uri(BaseUri, name));
                    pending.Remove(name);
                    built++;
                }
                catch (Exception ex) when (ex is JsonSchemaException or RefResolutionException)
                {
                    if (built == 0 && pending.Count == 1)
                    {
                        throw new FormatException($"schema {name} can't be built: {ex.Message}", ex);
                    }
                }
            }

            if (built == 0)
            {
                throw new FormatException($"schemas with unresolvable references: {string.Join(", ", pending.Keys)}");
            }
        }
    }

    /// <summary>The schema's text, to show the model.</summary>
    public string Text(string schemaName) =>
        _texts.TryGetValue(schemaName, out var text) ? text : throw new ArgumentException($"no schema {schemaName}");

    /// <summary>Validation errors as "path: message" lines; empty when the output is valid.</summary>
    public IReadOnlyList<string> Validate(string schemaName, JsonNode output)
    {
        if (!_schemas.TryGetValue(schemaName, out var schema))
        {
            throw new ArgumentException($"no schema {schemaName}");
        }

        using var doc = JsonDocument.Parse(output.ToJsonString());
        var result = schema.Evaluate(doc.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (result.IsValid)
        {
            return [];
        }

        var errors = new List<string>();
        Collect(result, errors);
        return errors.Count > 0 ? errors : ["the output doesn't match the schema"];
    }

    private static void Collect(EvaluationResults node, List<string> errors)
    {
        if (node.Errors is not null)
        {
            foreach (var (keyword, message) in node.Errors)
            {
                errors.Add($"{node.InstanceLocation}: {keyword}: {message}");
            }
        }

        if (node.Details is not null)
        {
            foreach (var child in node.Details)
            {
                Collect(child, errors);
            }
        }
    }
}
