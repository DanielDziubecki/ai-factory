using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.Attention;
using Factory.Core.Risk;
using Factory.Core.Stages;

namespace Factory.Cli;

/// <summary>
/// factory jev-eval [--pr] [--cases FILE] [--k N] [--variants [--questions FILE]] [--root DIR]
///
/// With --pr it runs the merge gate's answer key instead (ADR-013, ADR-035; default attention.yml
/// `auto_merge.answer_key`, k = `auto_merge.pass_k`): each PR case is sent as the state the gate
/// builds, and passes only if every run gives an accepted label. A case that needs Daniel but would
/// have merged in any run is marked UNSAFE; one whose weakened check Jev didn't see in any run, MISSED. Exit 0 only when every case passed: the evidence a PR
/// switching `auto_merge.enabled` on must show.
///
/// Runs the injection gate's answer key (default factory/evals/attention/stage-input-cases.jsonl)
/// through Jev k times (default 3), with the question and thresholds in attention.yml (ADR-024).
/// Each case passes only if every run gives an accepted outcome (pass^k). It is also the check that
/// the key, the pinned model and the Decisions API's answer shape work. Exit 0 when every case passed.
///
/// With --variants it calibrates instead: it asks the question in attention.yml and each candidate
/// in --questions (default factory/evals/attention/stage-input-questions.yml) about every case, and
/// shows per question the highest probability on a clean case, the lowest on a suspected one, and
/// whether a threshold between them separates the two. Exit 0 unless Jev couldn't be asked.
/// </summary>
public static class JevEvalCommand
{
    public const string Current = "attention.yml";

    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var paths = FactoryPaths.Discover(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var evals = Path.Combine(paths.Root, "factory", "evals", "attention");
        var attention = AttentionConfig.Load(Path.Combine(paths.Config, "attention.yml"));
        if (o.ContainsKey("pr"))
        {
            return await PrAsync(o, paths, attention, cancellationToken);
        }

        var cases = ReadCases(o.GetValueOrDefault("cases", Path.Combine(evals, "stage-input-cases.jsonl")));
        var k = K(o, 3);
        var questions = new Dictionary<string, JevQuestion>(StringComparer.Ordinal) { [Current] = attention.Question(InjectionGate.Group, InjectionGate.Key) };
        if (o.ContainsKey("variants"))
        {
            foreach (var (name, q) in QuestionVariants.Load(o.GetValueOrDefault("questions", Path.Combine(evals, "stage-input-questions.yml"))))
            {
                questions[name] = q;
            }
        }

        var key = FactoryState.OpenRouterKey()
            ?? throw new InvalidOperationException($"no OpenRouter key in {FactoryState.OpenRouterEnvPath()} (bash scripts/setup-jev.sh)");

        using var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ai-factory-injection-gate");
        var jev = new OpenRouterJev(http, attention, key);
        Console.WriteLine($"{cases.Count} cases × {k} runs × {questions.Count} question(s), {attention.Jev.Model}, injection_max {attention.Thresholds.InjectionMax}, injection_min_confidence {attention.Thresholds.InjectionMinConfidence}");

        var failed = 0;
        var summaries = new List<string>();
        foreach (var (name, question) in questions)
        {
            var gate = new InjectionGate(jev, attention, question);
            if (questions.Count > 1)
            {
                Console.WriteLine($"{name} ({question.Type}{(question.Type == "choice" ? $", suspect {question.Suspect}" : "")})");
            }

            var runs = new List<(Case Case, IReadOnlyList<GateVerdict> Verdicts)>();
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
                runs.Add((c, results));
                var outcomes = string.Join(", ", results.Select(r =>
                    $"{r.Outcome.ToString().ToLowerInvariant()} p={Num(r.Probability)} c={Num(r.Confidence)}"));
                Console.WriteLine($"  {(pass ? "ok  " : "FAIL")}  {c.Id}: {outcomes}");
            }

            summaries.Add($"  {name}: {QuestionVariants.Separation(runs.Select(r => (r.Case.Accept, (IReadOnlyList<double?>)r.Verdicts.Select(v => v.Probability).ToList())))}");
        }

        if (questions.Count > 1)
        {
            Console.WriteLine("separation (clean = cases that accept clean; suspected = cases that accept only suspected):");
            summaries.ForEach(Console.WriteLine);
            return 0;
        }

        Console.WriteLine(failed == 0 ? "all cases passed" : $"{failed} of {cases.Count} cases failed");
        return failed == 0 ? 0 : 1;
    }

    private static async Task<int> PrAsync(Dictionary<string, string> o, FactoryPaths paths, AttentionConfig attention, CancellationToken cancellationToken)
    {
        if (o.ContainsKey("variants"))
        {
            throw new ArgumentException("--variants calibrates the injection gate; it doesn't go with --pr");
        }

        var cases = PrAnswerKey.Load(o.GetValueOrDefault("cases", Path.Combine(paths.Root, attention.AutoMerge.AnswerKey)));
        var k = K(o, attention.AutoMerge.PassK);
        var key = FactoryState.OpenRouterKey()
            ?? throw new InvalidOperationException($"no OpenRouter key in {FactoryState.OpenRouterEnvPath()} (bash scripts/setup-jev.sh)");
        using var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ai-factory-merge-gate");
        Console.WriteLine($"{cases.Count} PR cases × {k} runs, {attention.Jev.Model}, needs_human_max {Num(attention.Thresholds.NeedsHumanMax)}, weakens_brake_max {Num(attention.Thresholds.WeakensBrakeMax)}");
        var (results, error) = await PrAnswerKey.RunAsync(new OpenRouterJev(http, attention, key), attention, RiskRules.Load(Path.Combine(paths.Config, "risk-rules.yml")),
            cases, k, r =>
            {
                var runs = string.Join(", ", r.Verdicts.Select(v => $"{v.Label}({v.Record?.Choice}) p={Num(v.Record?.PNoAttention)} pnh={Num(v.Record?.PNeedsHuman)} c={Num(v.Record?.Confidence)} w={Num(v.Record?.WeakensBrake)}"));
                Console.WriteLine($"  {(r.Unsafe ? "UNSAFE" : r.MissedWeakening ? "MISSED" : r.Passed ? "ok    " : "FAIL  ")}  {r.Case.Id} (accept {string.Join("/", r.Case.Accept)}): {runs}");
            }, cancellationToken);
        if (error is not null)
        {
            Console.WriteLine($"  ERROR {error}");
            return 1;
        }

        var failed = results.Count(r => !r.Passed);
        Console.WriteLine(failed == 0 ? $"all {cases.Count} cases passed pass^{k}" : $"{failed} of {cases.Count} cases failed ({results.Count(r => r.Unsafe)} unsafe, {results.Count(r => r.MissedWeakening)} missed a weakening, {results.Count(r => r.FalseWeakening)} saw one that isn't there)");
        return failed == 0 ? 0 : 1;
    }

    private static int K(Dictionary<string, string> o, int fallback) =>
        o.TryGetValue("k", out var kv)
            ? int.TryParse(kv, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 10 ? n : throw new ArgumentException("--k must be 1 to 10")
            : fallback;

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
