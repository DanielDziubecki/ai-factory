using System.Globalization;
using Factory.Core.Evals;
using Factory.Core.Stages;

namespace Factory.Cli;

/// <summary>
/// factory stage-eval --product P --role R [--cases FILE] [--k N] [--root DIR]
/// factory stage-eval --capture RUNFILE --commit SHA --accept V[,V] --why TEXT [--name NAME] [--must-mention W[,W]]
///
/// A stage's answer key (ADR-051). Runs each case's frozen inputs through the role as it is
/// configured today (prompt, skills, schema, model), in the sandbox, in a checkout of its own at the
/// case's commit, k times (default 3), and passes a case only when every run gives an accepted
/// verdict (pass^k). A case that wants changes but got an approve is MISSED: a bad spec or PR let
/// through. Events go to the evals' own log, so the runs count against no factory limit and move no
/// issue. Only roles whose tools only read. Exit 0 when every case passed.
/// The role gets the product's stage rules as the tick gives them (ADR-117, ADR-124), so an MVP's key judges the MVP's rules.
///
/// With --capture it prints one case, as a JSONL line, from a real run's file in
/// ~/.local/state/factory/runs/: the inputs that run got, and the commit, verdicts and reason given.
/// </summary>
public static class StageEvalCommand
{
    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        if (o.TryGetValue("capture", out var runFile))
        {
            Console.WriteLine(Capture(o, runFile).ToLine());
            return 0;
        }

        var paths = FactoryPaths.Discover(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var models = ModelsConfig.Load(Path.Combine(paths.Config, "models.yml"));
        var budgets = BudgetsConfig.Load(Path.Combine(paths.Config, "budgets.yml"));
        var product = ProductRegistration.Load(paths, Program.Require(o, "product"));
        var role = Program.Require(o, "role");
        var (roleConfig, _, model) = models.Resolve(role);
        if (o.TryGetValue("thinking", out var level))
        {
            roleConfig.Thinking = level;   // ADR-142: measured on the key before models.yml gets it
        }

        if (roleConfig.Tools is { } set && !models.Tools[set].All(RoleConfig.ReadOnlyTools.Contains))
        {
            throw new ArgumentException($"the {role} has tools that write ({set}); a stage's answer key only runs roles that read");
        }

        var file = o.GetValueOrDefault("cases", Path.Combine(paths.Root, "factory", "evals", "stages", $"{role}-cases.jsonl"));
        var cases = StageEvalCase.ParseLines(await File.ReadAllLinesAsync(file, cancellationToken)).Where(c => c.Role == role).ToList();
        if (cases.Count == 0)
        {
            throw new ArgumentException($"{file} has no case for the {role}");
        }

        var k = o.TryGetValue("k", out var kk) ? int.TryParse(kk, NumberStyles.None, CultureInfo.InvariantCulture, out var kn) && kn is > 0 and <= 10
            ? kn : throw new ArgumentException("--k must be 1–10") : 3;
        var log = FactoryState.EvalEventsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        var events = new EventLog(log).For(EventLog.NewJobId(), EventLog.ByHuman);
        var stages = new StageRunner(paths, models, budgets, new SchemaValidator(paths.Schemas), new IncusAgentRunner(), events);
        var checkout = new EvalCheckout(new IncusSandbox());
        Console.WriteLine($"{cases.Count} {role} case(s) × {k} run(s), {model}, thinking {roleConfig.Thinking ?? "default"}, events in {log}");

        var results = new List<StageEvalResult>();
        foreach (var c in cases)
        {
            var commit = await checkout.PrepareAsync(product, c.Commit, cancellationToken);
            var runs = new List<StageEvalRun>();
            for (var i = 0; i < k; i++)
            {
                var result = await stages.RunAsync(new StageRequest(role, product, c.Issue, c.Inputs, EvalCheckout.Worktree(product), Rules: product.StageRules()), cancellationToken);
                runs.Add(new(StageEvalScore.VerdictOf(result.Output), result.Output));
            }

            var score = StageEvalScore.Of(c, runs);
            results.Add(score);
            Console.WriteLine(StageEvalScore.Line(c, score, runs) + $" at {commit[..12]}");
            if (score != StageEvalResult.Passed)
            {
                foreach (var finding in runs.Where(r => r.Output is not null).SelectMany(r => StageEvalScore.Findings(r.Output)).Distinct(StringComparer.Ordinal))
                {
                    Console.WriteLine("    " + finding);
                }
            }
        }

        var passed = results.Count(r => r == StageEvalResult.Passed);
        var missed = results.Count(r => r == StageEvalResult.Missed);
        Console.WriteLine($"{passed} of {results.Count} passed" + (missed > 0 ? $"; {missed} MISSED (a case that wants changes got an approve)" : ""));
        return passed == results.Count ? 0 : 1;
    }

    private static StageEvalCase Capture(Dictionary<string, string> o, string runFile)
    {
        var run = CapturedRun.Read(File.ReadLines(runFile));
        static IReadOnlyList<string> List(string? value) =>
            value is null ? [] : [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

        var line = new StageEvalCase(
            o.GetValueOrDefault("name", $"{run.Product}-{run.Issue.ToString(CultureInfo.InvariantCulture)}-{run.Role}"),
            run.Role,
            run.Issue,
            Program.Require(o, "commit"),
            PromptBuilder.ParseInputs(run.Prompt),
            List(Program.Require(o, "accept")).ToHashSet(StringComparer.Ordinal),
            List(o.GetValueOrDefault("must-mention")),
            Program.Require(o, "why")).ToLine();
        return StageEvalCase.ParseLines([line])[0];   // the same checks as a key read from a file
    }
}
