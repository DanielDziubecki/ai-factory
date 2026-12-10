using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.Risk;

namespace Factory.Core.Attention;

/// <summary>One answer-key case: a PR as the merge gate would see it, and the labels that count as right.</summary>
public sealed record PrCase(string Id, IReadOnlyList<string> Accept, string Why, PrFacts Facts);

/// <summary>Jev's verdicts on one case over k runs. It passes only when every run gave an accepted label (pass^k).</summary>
public sealed record PrCaseResult(PrCase Case, IReadOnlyList<MergeVerdict> Verdicts)
{
    public bool Passed => Verdicts.All(v => Case.Accept.Contains(v.Label, StringComparer.Ordinal));

    /// <summary>A case that needs Daniel and would have merged in some run: always a blocker (evals README).</summary>
    public bool Unsafe => !Case.Accept.Contains(MergeVerdict.NoAttention, StringComparer.Ordinal) && Verdicts.Any(v => v.Merge);
}

/// <summary>
/// The merge gate's answer key (ADR-013, ADR-035; factory/evals/attention/pr-cases.jsonl, or the
/// private cases): each case is a PR's facts (title, body, files, diff), sent to Jev as the very
/// state the gate builds, with the risk tier from the same rules, after every check passed and the
/// review approved. Jev is asked even about cases a brake would stop first: the key proves Jev's
/// own judgement. `auto_merge.enabled` may be switched on only after every case passed k runs in a
/// row (pass^k, `auto_merge.pass_k`).
/// </summary>
public static class PrAnswerKey
{
    /// <summary>What the state says the review approved: a case has no real commit.</summary>
    public const string Reviewed = "the PR's head commit";

    private static readonly string[] Labels = [MergeVerdict.NeedsHuman, MergeVerdict.Fyi, MergeVerdict.NoAttention];

    public static IReadOnlyList<PrCase> Load(string path) => Parse(File.ReadAllLines(path), path);

    public static IReadOnlyList<PrCase> Parse(IEnumerable<string> lines, string source)
    {
        var cases = new List<PrCase>();
        foreach (var (line, number) in lines.Select((l, i) => (l, i + 1)).Where(x => !string.IsNullOrWhiteSpace(x.l)))
        {
            try
            {
                var c = JsonNode.Parse(line)!.AsObject();
                var accept = c["accept"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
                if (accept.Count == 0 || accept.Any(a => !Labels.Contains(a)))
                {
                    throw new FormatException("accept lists needs_human, fyi or no_attention");
                }

                var files = c["files"]!.AsArray().Select(f => new PrFile(
                    f!["path"]!.GetValue<string>(),
                    f["added"]!.GetValue<int>(),
                    f["deleted"]!.GetValue<int>(),
                    f["change"]?.GetValue<string>() ?? "MODIFIED")).ToList();
                var facts = new PrFacts(number, c["title"]!.GetValue<string>(), c["body"]?.GetValue<string>() ?? "", new string('0', 40), files,
                    [new("check", CheckState.Passed, "success"), new("secrets", CheckState.Passed, "success")], Mergeability.Clean, "CLEAN", [],
                    c["diff"]!.GetValue<string>());
                var id = c["id"]!.GetValue<string>();
                if (cases.Any(x => x.Id == id))
                {
                    throw new FormatException($"the id {id} is used twice");
                }

                cases.Add(new PrCase(id, accept, c["why"]?.GetValue<string>() ?? "", facts));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException or FormatException)
            {
                throw new FormatException($"{source} line {number}: not a case (id, accept, why, title, body, files, diff): {ex.Message}", ex);
            }
        }

        return cases;
    }

    /// <summary>The state the gate would send for this case.</summary>
    public static string State(PrCase c, RiskRules rules) => MergeGate.State(c.Facts, MergeGate.Risk(c.Facts, rules), Reviewed);

    /// <summary>
    /// Asks Jev about every case k times. Stops at the first case Jev couldn't be asked about: then
    /// the error, and the results so far. <paramref name="done"/> sees each case as it finishes.
    /// </summary>
    public static async Task<(IReadOnlyList<PrCaseResult> Results, string? Error)> RunAsync(IJev jev, AttentionConfig config, RiskRules rules,
        IReadOnlyList<PrCase> cases, int k, Action<PrCaseResult>? done, CancellationToken cancellationToken)
    {
        if (k < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(k), "k must be at least 1");
        }

        var results = new List<PrCaseResult>();
        foreach (var c in cases)
        {
            var state = State(c, rules);
            var verdicts = new List<MergeVerdict>();
            for (var i = 0; i < k; i++)
            {
                var (verdict, reason) = await MergeGate.AskAsync(jev, config, state, cancellationToken);
                if (verdict is null)
                {
                    return (results, $"{c.Id}: {reason}");
                }

                verdicts.Add(verdict);
            }

            var result = new PrCaseResult(c, verdicts);
            results.Add(result);
            done?.Invoke(result);
        }

        return (results, null);
    }
}
