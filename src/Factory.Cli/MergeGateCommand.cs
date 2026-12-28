using System.Globalization;
using Factory.Core.Attention;
using Factory.Core.GitHub;
using Factory.Core.Risk;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Cli;

/// <summary>
/// factory merge-gate --product NAME [--issue N] [--apply] [--root DIR]
///
/// Jev's merge gate (ADR-013, ADR-035) on the product's approved issues: in-review → ready-to-merge
/// when the review approved the PR's head and every check passed, then a merge by the factory only
/// when every deterministic brake holds and Jev finds nothing that needs Daniel (ADR-055); anything else waits for
/// Daniel with attention:needs-human and a push. Without --apply it decides and asks Jev, and
/// changes nothing. --apply needs attention.yml `auto_merge.enabled` and the product in
/// `auto_merge.products`; the tick runs it with --apply for such products. Exit 0, or 1 when the
/// gate couldn't decide about an issue.
/// </summary>
public static class MergeGateCommand
{
    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var paths = FactoryPaths.Discover(root);
        var product = ProductRegistration.Load(paths, Program.Require(o, "product"));
        var attention = AttentionConfig.Load(Path.Combine(paths.Config, "attention.yml"));
        var apply = o.ContainsKey("apply");
        if (apply && !attention.AutoMerge.EnabledFor(product.Name))
        {
            throw new ArgumentException($"auto-merge is off for {product.Name} (attention.yml auto_merge.enabled and auto_merge.products); without --apply the gate only shows what it would do");
        }

        int? only = o.TryGetValue("issue", out var i)
            ? int.TryParse(i, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : throw new ArgumentException("--issue must be an issue number")
            : null;
        var steps = await GateAsync(paths, product, attention, only, apply, cancellationToken);
        return steps.Any(s => s.Failed) ? 1 : 0;
    }

    /// <summary>
    /// The tick's step after the stages: the gate with --apply, only for a product attention.yml lets
    /// merge; for any other nothing at all, as before Step 4. True when a status label moved.
    /// </summary>
    public static async Task<bool> TickAsync(FactoryPaths paths, ProductRegistration product, bool apply, CancellationToken cancellationToken)
    {
        var attention = AttentionConfig.Load(Path.Combine(paths.Config, "attention.yml"));
        if (!attention.AutoMerge.EnabledFor(product.Name))
        {
            return false;
        }

        var steps = await GateAsync(paths, product, attention, null, apply, cancellationToken);
        return apply && steps.Any(s => s.Moves);
    }

    private static async Task<IReadOnlyList<MergeGateStep>> GateAsync(FactoryPaths paths, ProductRegistration product, AttentionConfig attention, int? only, bool apply,
        CancellationToken cancellationToken)
    {
        var tokens = FactoryState.GitHub()
            ?? throw new InvalidOperationException($"the merge gate needs the factory's GitHub token in {FactoryState.GitHubEnvPath()} (bash scripts/setup-github.sh)");
        var key = FactoryState.OpenRouterKey()
            ?? throw new InvalidOperationException($"the merge gate needs Jev's OpenRouter key in {FactoryState.OpenRouterEnvPath()} (bash scripts/setup-jev.sh)");
        var gh = new GhCli(tokens);
        var repo = product.MainRepo;
        var list = await gh.RunAsync(repo, ["issue", "list", "--repo", repo, "--state", "open", "--limit", "1000", "--json", "number,labels"], null, cancellationToken);
        if (list.ExitCode != 0)
        {
            throw new InvalidOperationException($"gh issue list failed: {SecretMasker.Mask(list.Stderr.Trim())}");
        }

        var open = OpenIssue.ParseList(list.Stdout);
        var issues = open.Where(x => only is null || x.Number == only).ToList();
        using var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ai-factory-merge-gate");
        var budgets = BudgetsConfig.Load(Path.Combine(paths.Config, "budgets.yml"));
        var gate = new MergeGateRun(gh, new OpenRouterJev(http, attention, key), attention, RiskRules.Load(Path.Combine(paths.Config, "risk-rules.yml")),
            TransitionRules.Load(paths), new EventLog(FactoryState.EventsPath()), FactoryState.Notifier(http, Console.Error, paths), tokens.Login,
            budgets.RateLimits.AutoMergesPerDay, Console.Error)
        {
            SizeExempt = product.Stage == ProductStage.Mvp,
            AllIssues = open,
        };
        var steps = await gate.RunAsync(repo, issues, apply, cancellationToken);
        foreach (var s in steps)
        {
            var pr = s.Pr is { } p ? $" PR #{p.ToString(CultureInfo.InvariantCulture)}" : "";
            var verb = s.Kind switch
            {
                GateKind.Merge => apply ? "merged" : "would merge",
                GateKind.Hold => apply ? "held for Daniel" : "would hold for Daniel",
                GateKind.Advance or GateKind.Escalate or GateKind.Rebuild or GateKind.SendBack => (apply ? "moved " : "would move ") + $"{s.From} → {s.To}",
                _ => "waits",
            };
            Console.WriteLine($"merge gate #{s.Issue.ToString(CultureInfo.InvariantCulture)}{pr}: {verb}, {s.Reason}");
        }

        return steps;
    }
}
