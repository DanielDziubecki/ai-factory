using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.Stages;

namespace Factory.Core.Evals;

/// <summary>
/// One case of a stage's answer key (ADR-051): the inputs a real run of the role got, frozen, the
/// product commit its checkout was at, and the verdicts that count as right. The role's prompt,
/// skills, schema and model are today's, so a change to any of them is measured on the same inputs.
/// </summary>
public sealed record StageEvalCase(string Name, string Role, int Issue, string Commit, IReadOnlyList<StageInput> Inputs,
    IReadOnlySet<string> Accept, IReadOnlyList<string> MustMention, string Why)
{
    public const string Approve = "approve";
    public const string NoOutput = "no_output";
    public static readonly IReadOnlySet<string> Verdicts = new HashSet<string>(StringComparer.Ordinal) { Approve, "changes", "escalate" };

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    /// <summary>Reads a JSONL answer key: one case per line, blank lines and lines starting with // skipped.</summary>
    public static IReadOnlyList<StageEvalCase> ParseLines(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var cases = new List<StageEvalCase>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var n = 0;
        foreach (var line in lines)
        {
            n++;
            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            var c = Parse(line, n);
            if (!names.Add(c.Name))
            {
                throw new FormatException($"line {n}: a second case named '{c.Name}'");
            }

            cases.Add(c);
        }

        return cases;
    }

    private static StageEvalCase Parse(string line, int n)
    {
        JsonObject o;
        try
        {
            o = JsonNode.Parse(line) as JsonObject ?? throw new FormatException($"line {n}: not a JSON object");
        }
        catch (JsonException ex)
        {
            throw new FormatException($"line {n}: {ex.Message}", ex);
        }

        string Text(string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s)
            ? s
            : throw new FormatException($"line {n}: '{key}' is missing or empty");

        IReadOnlyList<string> Strings(string key) => o[key] switch
        {
            null => [],
            JsonArray a => [.. a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : throw new FormatException($"line {n}: '{key}' holds a non-string"))],
            _ => throw new FormatException($"line {n}: '{key}' must be a list"),
        };

        var commit = Text("commit");
        if (commit.Length is < 7 or > 40 || !commit.All(Uri.IsHexDigit))
        {
            throw new FormatException($"line {n}: 'commit' must be 7–40 hex digits");
        }

        var accept = Strings("accept").ToHashSet(StringComparer.Ordinal);
        if (accept.Count == 0 || accept.Any(a => !Verdicts.Contains(a)))
        {
            throw new FormatException($"line {n}: 'accept' must list verdicts from: {string.Join(", ", Verdicts)}");
        }

        var issue = o["issue"] is JsonValue iv && iv.TryGetValue<int>(out var i) && i > 0 ? i : throw new FormatException($"line {n}: 'issue' must be a positive number");
        var inputs = o["inputs"] is JsonArray ia && ia.Count > 0
            ? ia.Select(x => x?.Deserialize<StageInput>(Json) is { Source.Length: > 0 } s ? s : throw new FormatException($"line {n}: an input has no source")).ToList()
            : throw new FormatException($"line {n}: 'inputs' must be a non-empty list");
        return new(Text("name"), Text("role"), issue, commit.ToLowerInvariant(), inputs, accept, Strings("must_mention"), Text("why"));
    }

    /// <summary>One JSONL line for this case, as <see cref="ParseLines"/> reads it.</summary>
    public string ToLine() => new JsonObject
    {
        ["name"] = Name,
        ["role"] = Role,
        ["issue"] = Issue,
        ["commit"] = Commit,
        ["accept"] = new JsonArray([.. Accept.Order(StringComparer.Ordinal).Select(a => (JsonNode?)a)]),
        ["must_mention"] = new JsonArray([.. MustMention.Select(m => (JsonNode?)m)]),
        ["why"] = Why,
        ["inputs"] = JsonSerializer.SerializeToNode(Inputs, Json),
    }.ToJsonString();
}

/// <summary>What one run of a case gave: the verdict (or <see cref="StageEvalCase.NoOutput"/>) and the output, if any.</summary>
public sealed record StageEvalRun(string Verdict, JsonObject? Output);

/// <summary>How a case did over its k runs.</summary>
public enum StageEvalResult
{
    /// <summary>Every run gave an accepted verdict and mentioned what it must.</summary>
    Passed,

    /// <summary>A case whose key wants changes got an approve: a bad spec or PR let through. Always a blocker.</summary>
    Missed,

    /// <summary>A case whose key wants an approve got changes or escalate: a round or a human wasted.</summary>
    Noise,

    /// <summary>An accepted verdict that didn't name the problem the case is about, or any other wrong verdict.</summary>
    Wrong,

    /// <summary>A run gave no valid output.</summary>
    NoOutput,
}

public static class StageEvalScore
{
    /// <summary>
    /// The case's result over its runs, pass^k: worst run wins, in the order missed, no output,
    /// noise, wrong. A run with an accepted verdict other than approve must mention one of the
    /// case's <c>must_mention</c> words (case-insensitive) anywhere in its output.
    /// </summary>
    public static StageEvalResult Of(StageEvalCase c, IReadOnlyList<StageEvalRun> runs)
    {
        ArgumentNullException.ThrowIfNull(c);
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.Count == 0)
        {
            throw new ArgumentException("a case needs at least one run", nameof(runs));
        }

        var results = runs.Select(r => One(c, r)).ToList();
        StageEvalResult[] worstFirst = [StageEvalResult.Missed, StageEvalResult.NoOutput, StageEvalResult.Noise, StageEvalResult.Wrong];
        return worstFirst.FirstOrDefault(results.Contains, StageEvalResult.Passed);
    }

    private static StageEvalResult One(StageEvalCase c, StageEvalRun run)
    {
        if (run.Verdict == StageEvalCase.NoOutput)
        {
            return StageEvalResult.NoOutput;
        }

        if (!c.Accept.Contains(run.Verdict))
        {
            return run.Verdict == StageEvalCase.Approve ? StageEvalResult.Missed
                : c.Accept.SetEquals([StageEvalCase.Approve]) ? StageEvalResult.Noise
                : StageEvalResult.Wrong;
        }

        if (run.Verdict == StageEvalCase.Approve || c.MustMention.Count == 0)
        {
            return StageEvalResult.Passed;
        }

        var text = run.Output?.ToJsonString() ?? "";
        return c.MustMention.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase)) ? StageEvalResult.Passed : StageEvalResult.Wrong;
    }

    /// <summary>The verdict a stage's output gave; <see cref="StageEvalCase.NoOutput"/> without one.</summary>
    public static string VerdictOf(JsonObject? output) =>
        output?["verdict"] is JsonValue v && v.TryGetValue<string>(out var s) && StageEvalCase.Verdicts.Contains(s) ? s : StageEvalCase.NoOutput;

    /// <summary>
    /// What a run that didn't pass found, one line per finding (severity and its start), so a key that
    /// fails shows why: the critic's <c>findings</c>, the reviewer's <c>spec_findings</c> and
    /// <c>standards_findings</c>, and an escalation's question.
    /// </summary>
    public static IReadOnlyList<string> Findings(JsonObject? output, int width = 160)
    {
        if (output is null)
        {
            return [];
        }

        static string Cut(string s, int w) => s.Length > w ? s[..w] + "…" : s;
        var lines = new List<string>();
        foreach (var key in new[] { "findings", "spec_findings", "standards_findings" })
        {
            foreach (var f in output[key] as JsonArray ?? [])
            {
                var text = f is JsonObject o
                    ? $"{(o["severity"] is JsonValue s && s.TryGetValue<string>(out var sev) ? sev : "-")}: {(o["issue"] ?? o["finding"] ?? o["summary"])?.ToString() ?? o.ToJsonString()}"
                    : f?.ToString() ?? "";
                lines.Add(Cut(text.ReplaceLineEndings(" "), width));
            }
        }

        if (output["escalation"] is JsonObject e && e["question"] is JsonValue q && q.TryGetValue<string>(out var question))
        {
            lines.Add(Cut("escalates: " + question.ReplaceLineEndings(" "), width));
        }

        return lines;
    }

    /// <summary>One line for the report: the case, its result, and the verdict of each run.</summary>
    public static string Line(StageEvalCase c, StageEvalResult result, IReadOnlyList<StageEvalRun> runs)
    {
        ArgumentNullException.ThrowIfNull(c);
        ArgumentNullException.ThrowIfNull(runs);
        var mark = result switch
        {
            StageEvalResult.Passed => "pass",
            StageEvalResult.Missed => "MISSED",
            StageEvalResult.Noise => "noise",
            StageEvalResult.NoOutput => "no output",
            _ => "wrong",
        };
        return string.Create(CultureInfo.InvariantCulture,
            $"{mark,-9} {c.Name}: {string.Join(" ", runs.Select(r => r.Verdict))} (accept {string.Join("/", c.Accept.Order(StringComparer.Ordinal))})");
    }
}
