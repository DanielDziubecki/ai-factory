using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.Risk;

namespace Factory.Core.Stages;

/// <summary>
/// What an approved PR means for the person who merges it (ADR-141): the reviewer's own words, from
/// review.schema.json's <c>card</c>. The approval's event records it, the panel shows it on the waiting
/// PR and the review's comment carries it. It names no product, stack or screen of its own: what a
/// change has no answer for stays empty and isn't shown. Model text: masked, on one line, cut.
/// </summary>
public sealed record ReviewCard
{
    public const string Merge = "merge";
    public const string Wait = "wait";

    /// <summary>The schemas' maxLength for each text and maxItems for each list.</summary>
    public const int TextMax = 240;
    public const int ItemsMax = 3;

    public required string Change { get; init; }
    public string? Before { get; init; }
    public string? After { get; init; }
    public IReadOnlyList<string> Departures { get; init; } = [];
    public IReadOnlyList<string> Dangers { get; init; } = [];
    public IReadOnlyList<string> NotWorkingYet { get; init; } = [];
    public required string Undo { get; init; }
    public required string Recommendation { get; init; }
    public required string Why { get; init; }

    /// <summary>How many acceptance criteria the review found met; counted by code, not said by the model.</summary>
    public int CriteriaMet { get; init; }

    /// <summary>The card in a review's output; null when it has none or an incomplete one.</summary>
    public static ReviewCard? Of(JsonObject? output)
    {
        if (output?["card"] is not JsonObject card || Text(card["change"]) is not { } change || Text(card["undo"]) is not { } undo || Text(card["why"]) is not { } why)
        {
            return null;
        }

        return new ReviewCard
        {
            Change = change,
            Before = Text(card["before"]),
            After = Text(card["after"]),
            Departures = Items(card["departures"]),
            Dangers = Items(card["dangers"]),
            NotWorkingYet = Items(card["not_working_yet"]),
            Undo = undo,
            // anything but a clear "merge" reads as "wait"
            Recommendation = Text(card["recommendation"]) == Merge ? Merge : Wait,
            Why = why,
            CriteriaMet = (output["acceptance_check"] as JsonArray ?? []).OfType<JsonObject>().Count(c => c["status"]?.ToString() == "met"),
        };
    }

    /// <summary>The card an event recorded; null when it has none or it can't be read.</summary>
    public static ReviewCard? Read(JsonObject? e)
    {
        try
        {
            return e?["card"] is JsonObject card ? card.Deserialize<ReviewCard>(EventLog.Json) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<string> Items(JsonNode? node) =>
        [.. (node as JsonArray ?? []).Select(Text).OfType<string>().Take(ItemsMax)];

    private static string? Text(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? HumanBrief.Clean(s.Trim(), TextMax) : null;
}

/// <summary>A held PR's size by what its lines are (ADR-141), counted by code from the files GitHub lists.</summary>
public sealed record PrSize
{
    public int Files { get; init; }
    public int Code { get; init; }
    public int Tests { get; init; }
    public int Docs { get; init; }
    public int Design { get; init; }
    public int Generated { get; init; }

    private static readonly string[] DesignGlobs = ["design/**"];

    private static readonly string[] GeneratedGlobs =
    [
        "**/generated/**", "**/__generated__/**", "**/*.{g,designer,generated}.*", "**/*ModelSnapshot.cs", "**/*.min.{js,css}", "**/*.snap",
        "**/{packages.lock.json,package-lock.json,npm-shrinkwrap.json,yarn.lock,pnpm-lock.yaml,poetry.lock,uv.lock,Pipfile.lock,Cargo.lock,Gemfile.lock,composer.lock,go.sum}",
    ];

    private static readonly string[] TestGlobs =
    [
        "**/{test,tests,__tests__,spec,e2e}/**", "**/*.{Test,Tests}/**", "**/*.{test,spec}.*", "**/*_test.*", "**/test_*.*",
    ];

    private static readonly string[] DocGlobs = ["docs/**", "**/*.{md,mdx,rst,adoc,txt}"];

    public static PrSize Of(IEnumerable<(string Path, int Lines)> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var size = new PrSize();
        foreach (var (path, lines) in files)
        {
            size = size with { Files = size.Files + 1 };
            size = Any(path, DesignGlobs) ? size with { Design = size.Design + lines }
                : Any(path, GeneratedGlobs) ? size with { Generated = size.Generated + lines }
                : Any(path, TestGlobs) ? size with { Tests = size.Tests + lines }
                : Any(path, DocGlobs) ? size with { Docs = size.Docs + lines }
                : size with { Code = size.Code + lines };
        }

        return size;
    }

    /// <summary>The size an event recorded; null when it has none or it can't be read.</summary>
    public static PrSize? Read(JsonObject? e)
    {
        try
        {
            return e?["pr_size"] is JsonObject size ? size.Deserialize<PrSize>(EventLog.Json) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool Any(string path, string[] globs) => globs.Any(g => Glob.IsMatch(path, g));
}
