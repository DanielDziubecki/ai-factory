using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Json.Schema;

namespace Factory.Core.Stages;

/// <summary>
/// Validates stage outputs against factory/schemas. All schemas share one base address, so a
/// $ref such as "escalation.schema.json" resolves to the schema with that file name. The schemas
/// a schema refers to are built first.
/// </summary>
public sealed partial class SchemaValidator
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
    public IReadOnlyList<string> Validate(string schemaName, JsonNode output) =>
        Validate(schemaName, output, lengthSlack: false);

    /// <summary>
    /// A model's answer: as <see cref="Validate(string, JsonNode)"/>, but text up to a quarter over its
    /// maxLength passes (ADR-131). The factory's own records stay exact.
    /// </summary>
    public IReadOnlyList<string> ValidateAnswer(string schemaName, JsonNode output) =>
        Validate(schemaName, output, lengthSlack: true);

    private List<string> Validate(string schemaName, JsonNode output, bool lengthSlack)
    {
        if (!_schemas.TryGetValue(schemaName, out var schema))
        {
            throw new ArgumentException($"no schema {schemaName}");
        }

        using var doc = JsonDocument.Parse(output.ToJsonString());
        var result = schema.Evaluate(doc.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.Hierarchical });
        if (result.IsValid)
        {
            return [];
        }

        var errors = new List<string>();
        Collect(result, errors);
        if (errors.Count == 0)
        {
            return ["the output doesn't match the schema"];
        }

        // The validator's container lines ("Some properties did not match", "Some items do not match", a
        // failed anyOf) name nothing to fix, and with a few bad fields they pushed the real errors past
        // the ten a retry shows (a 15-ticket plan, ADR-069): kept only when nothing else is left. Each line once.
        var leaves = errors.Where(e => !IsContainer(e)).Distinct(StringComparer.Ordinal).ToList();
        if (leaves.Count == 0)
        {
            return [.. errors.Distinct(StringComparer.Ordinal)];
        }

        // ADR-131: text a little over its maxLength passes; when that was all, the containers above it go too
        return lengthSlack ? [.. leaves.Where(e => !WithinSlack(e, output))] : leaves;
    }

    /// <summary>How far over a maxLength a text may run and still pass: a quarter (ADR-131).</summary>
    public const int LengthSlackPercent = 25;

    // Models can't count characters: 194 of 226 answers rejected from 2026-12-14 to 12-21 were only text
    // up to a quarter over a limit, and each cost a full second run of the stage (ADR-131).
    private static bool WithinSlack(string error, JsonNode output)
    {
        var match = PromptBuilder.MaxLengthError.Match(error);
        if (!match.Success
            || !int.TryParse(match.Groups["limit"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
            || PromptBuilder.Resolve(output, match.Groups["path"].Value) is not JsonValue value
            || !value.TryGetValue<string>(out var text))
        {
            return false;
        }

        return new StringInfo(text).LengthInTextElements <= limit + (limit * LengthSlackPercent / 100);
    }

    private static bool IsContainer(string error) =>
        ContainerError().IsMatch(error);

    [GeneratedRegex(@"^\S*: (properties|items|prefixItems|anyOf|oneOf|allOf|if|then|else|dependentSchemas|\$ref): ")]
    private static partial Regex ContainerError();

    // What a rule tried on the way to being met is no fault of the answer (ADR-147), and a retry note that lists it tells
    // the model to add what no rule asks for: everything under a rule that holds, an `if` that didn't apply (ADR-130), what
    // a `not` forbids and the answer rightly lacks, and the branches of an `anyOf` or `oneOf` that another branch met.
    private static void Collect(EvaluationResults node, List<string> errors)
    {
        if (node.IsValid)
        {
            return;
        }

        if (node.Errors is not null)
        {
            foreach (var (keyword, message) in node.Errors)
            {
                errors.Add($"{node.InstanceLocation}: {keyword}: {message}");
            }
        }

        var depth = node.EvaluationPath.ToString().Split('/').Length;
        foreach (var child in node.Details ?? [])
        {
            var rule = child.EvaluationPath.ToString().Split('/').ElementAtOrDefault(depth);
            var met = rule is "if" or "not" || (rule is "anyOf" or "oneOf" && node.Errors?.ContainsKey(rule) != true);
            if (!met)
            {
                Collect(child, errors);
            }
        }
    }
}
