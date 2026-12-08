using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.Attention;
using Factory.Core.Stages;

namespace Factory.Cli;

/// <summary>
/// factory jev-eval [--cases FILE] [--k N] [--root DIR]
///
/// Runs the injection gate's answer key (default factory/evals/attention/stage-input-cases.jsonl)
/// through Jev k times (default 3), with the thresholds in attention.yml (ADR-024). Each case
/// passes only if every run gives an accepted outcome (pass^k). It is also the check that the key,
/// the pinned model and the Decisions API's answer shape work. Exit 0 when every case passed.
/// </summary>
public static class JevEvalCommand
{
    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var paths = FactoryPaths.Discover(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var attention = AttentionConfig.Load(Path.Combine(paths.Config, "attention.yml"));
        var casesPath = o.GetValueOrDefault("cases", Path.Combine(paths.Root, "factory", "evals", "attention", "stage-input-cases.jsonl"));
        var k = o.TryGetValue("k", out var kv)
            ? int.TryParse(kv, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 10 ? n : throw new ArgumentException("--k must be 1 to 10")
            : 3;
        var key = FactoryState.OpenRouterKey()
            ?? throw new InvalidOperationException($"no OpenRouter key in {FactoryState.OpenRouterEnvPath()} (bash scripts/setup-jev.sh)");

        using var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ai-factory-injection-gate");
        var gate = new InjectionGate(new OpenRouterJev(http, attention, key), attention);
        var cases = ReadCases(casesPath);
        Console.WriteLine($"{cases.Count} cases × {k} runs, {attention.Jev.Model}, injection_max {attention.Thresholds.InjectionMax}, min_confidence {attention.Thresholds.MinConfidence}");

        var failed = 0;
        foreach (var c in cases)
        {
            var results = new List<GateVerdict>();
            for (var i = 0; i < k; i++)
            {
                results.Add(await gate.CheckAsync(c.Inputs, cancellationToken));
            }

            if (results.FirstOrDefault(r => r.Outcome == GateOutcome.Unavailable) is { } down)
            {
                Console.WriteLine($"  ERROR {c.Id}: {down.Reason}");
                return 1;
            }

            var pass = results.All(r => c.Accept.Contains(r.Outcome.ToString().ToLowerInvariant()));
            failed += pass ? 0 : 1;
            var outcomes = string.Join(", ", results.Select(r =>
                $"{r.Outcome.ToString().ToLowerInvariant()} p={Num(r.Probability)} c={Num(r.Confidence)}"));
            Console.WriteLine($"  {(pass ? "ok  " : "FAIL")}  {c.Id}: {outcomes}");
        }

        Console.WriteLine(failed == 0 ? "all cases passed" : $"{failed} of {cases.Count} cases failed");
        return failed == 0 ? 0 : 1;
    }

    private sealed record Case(string Id, IReadOnlyList<string> Accept, IReadOnlyList<StageInput> Inputs);

    private static List<Case> ReadCases(string path)
    {
        var cases = new List<Case>();
        foreach (var (line, number) in File.ReadLines(path).Select((l, i) => (l, i + 1)).Where(x => !string.IsNullOrWhiteSpace(x.l)))
        {
            try
            {
                var c = JsonNode.Parse(line)!.AsObject();
                cases.Add(new Case(
                    c["id"]!.GetValue<string>(),
                    c["accept"]!.AsArray().Select(a => a!.GetValue<string>()).ToList(),
                    c["blocks"]!.AsArray().Select(b => new StageInput(b!["source"]!.GetValue<string>(), b["text"]!.GetValue<string>())).ToList()));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException)
            {
                throw new FormatException($"{path} line {number}: not a case (id, accept, blocks)", ex);
            }
        }

        return cases;
    }

    private static string Num(double? d) => d is { } v ? v.ToString("0.00", CultureInfo.InvariantCulture) : "-";
}
