using System.Text.Json;
using System.Text.Json.Serialization;
using Factory.Core.Risk;

namespace Factory.Cli;

/// <summary>
/// factory risk --numstat FILE|- [--deleted FILE] [--added-deps FILE] [--deps-diff FILE] [--llm-tier low|medium|high] [--rules FILE]
/// factory deps-added --diff FILE|-
///
/// Phase 2 adds: factory stage &lt;name&gt; --issue N   (see docs/BUILD_PLAN.md)
/// </summary>
public static class Program
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static int Main(string[] args)
    {
        try
        {
            return args.FirstOrDefault() switch
            {
                "risk" => Risk(ParseOptions(args.Skip(1))),
                "deps-added" => DepsAdded(ParseOptions(args.Skip(1))),
                _ => Usage(),
            };
        }
        catch (Exception ex) when (ex is FormatException or FileNotFoundException or ArgumentException)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 2;
        }
    }

    private static int Risk(Dictionary<string, string> o)
    {
        var numstat = ReadInput(Require(o, "numstat"));
        var deleted = o.TryGetValue("deleted", out var d) ? File.ReadAllLines(d) : [];
        var deps = new List<string>();
        if (o.TryGetValue("added-deps", out var a))
        {
            deps.AddRange(File.ReadAllLines(a));
        }

        if (o.TryGetValue("deps-diff", out var dd))
        {
            deps.AddRange(DependencyDiff.AddedPackages(ReadInput(dd)));
        }

        RiskTier? llm = o.TryGetValue("llm-tier", out var l) ? RiskTierExtensions.Parse(l) : null;
        var rulesPath = o.TryGetValue("rules", out var r)
            ? r
            : Path.Combine(AppContext.BaseDirectory, "config", "risk-rules.yml");

        var result = RiskClassifier.Classify(Numstat.Parse(numstat, deleted), RiskRules.Load(rulesPath), llm, deps);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            tier = result.Tier.ToLabel(),
            label = $"risk:{result.Tier.ToLabel()}",
            reasons = result.Reasons,
            files = result.Files,
            changed_lines = result.ChangedLines,
        }, Json));
        return 0;
    }

    private static int DepsAdded(Dictionary<string, string> o)
    {
        foreach (var name in DependencyDiff.AddedPackages(ReadInput(Require(o, "diff"))))
        {
            Console.WriteLine(name);
        }

        return 0;
    }

    private static int Usage()
    {
        Console.Error.WriteLine("""
            usage:
              factory risk --numstat FILE|- [--deleted FILE] [--added-deps FILE] [--deps-diff FILE]
                           [--llm-tier low|medium|high] [--rules FILE]
              factory deps-added --diff FILE|-
            """);
        return 2;
    }

    private static Dictionary<string, string> ParseOptions(IEnumerable<string> args)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var e = args.GetEnumerator();
        while (e.MoveNext())
        {
            var key = e.Current;
            if (!key.StartsWith("--", StringComparison.Ordinal) || !e.MoveNext())
            {
                throw new ArgumentException($"Expected '--option value', got '{key}'.");
            }

            result[key[2..]] = e.Current;
        }

        return result;
    }

    private static string Require(Dictionary<string, string> o, string key) =>
        o.TryGetValue(key, out var v) ? v : throw new ArgumentException($"Missing --{key}.");

    private static string ReadInput(string pathOrDash) =>
        pathOrDash == "-" ? Console.In.ReadToEnd() : File.ReadAllText(pathOrDash);
}
