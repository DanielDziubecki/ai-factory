using System.Text.Json;
using System.Text.Json.Serialization;
using Factory.Core.Risk;

namespace Factory.Cli;

/// <summary>
/// factory risk --numstat FILE|- [--deleted FILE] [--added-deps FILE] [--deps-diff FILE] [--llm-tier low|medium|high] [--rules FILE]
/// factory deps-added --diff FILE|-
///
/// factory stage &lt;role&gt; --product NAME [--issue N] [--post] [--dry-run] [--started-by WHO] [--as-status S] [--root DIR]   (ADR-017, ADR-041, ADR-063)
/// factory diagnose --trace ID | --last                                                (ADR-020)
/// factory summary [--hours 24] [--notify] [--root DIR]                                            (ADR-021)
/// factory transition --from S --to S --by ACTOR --on OUTCOME [--origin S] [--root DIR]  (transitions.yml)
/// factory command --product NAME --issue N --author LOGIN [--repo R] [--body FILE|-] [--dry-run] [--no-wake]    (ARCHITECTURE §4)
/// factory schedule --product NAME [--apply] [--root DIR]                              (planned → refining)
/// factory tick [--all | --product NAME [--repo R]] [--apply] [--started-by WHO] [--root DIR]    (ADR-023, ADR-041)
/// factory status --product NAME [--events N] [--root DIR]                          (where the pipeline stands)
/// factory metrics [--product NAME] [--days N] [--json] [--root DIR]                  (how well it works, ADR-083)
/// factory board --product NAME [--create] [--apply] [--root DIR]                  (the GitHub Projects board, ADR-033)
/// factory watch [--once]                                                          (the agents at work, live)
/// factory jev-eval [--pr] [--cases FILE] [--k N] [--variants [--questions FILE]] [--root DIR]   (ADR-024, ADR-035)
/// factory stage-eval --product NAME --role ROLE [--cases FILE] [--k N] [--thinking LEVEL] [--root DIR]   (a stage's answer key, ADR-051)
/// factory stage-eval --capture RUNFILE --commit SHA --accept V[,V] --why TEXT [--name NAME] [--must-mention W[,W]]
/// factory merge-gate --product NAME [--issue N] [--apply] [--root DIR]              (ADR-013, ADR-035)
/// factory deploy --product NAME [--apply] [--retry] [--check] [--root DIR]                    (ADR-062)
/// factory ui [--product NAME] [--port 7700] [--tailnet-host NAME] [--root DIR]     (one page to see and steer it, ADR-043, ADR-049)
/// factory product add NAME --repo OWNER/NAME [--memory 8GiB] [--disk 30GiB] [--apply] [--root DIR]   (ADR-060)
/// factory revision [--role ROLE] [--labels L1,L2] [--root DIR]                       (ADR-041)
/// factory judge [--apply] [--root DIR]                                               (the factory judges its own logs, ADR-057)
/// factory ops --issue N [--apply] [--no-evals] [--root DIR]                         (factory-ops proposes a fix, ADR-057)
/// </summary>
public static class Program
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static async Task<int> Main(string[] args)
    {
        try
        {
            return args.FirstOrDefault() switch
            {
                "risk" => Risk(ParseOptions(args.Skip(1))),
                "deps-added" => DepsAdded(ParseOptions(args.Skip(1))),
                "stage" when args.Length > 1 => await StageCommand.RunAsync(args[1], ParseOptions(args.Skip(2)), CancellationToken.None),
                "diagnose" => await DiagnoseCommand.RunAsync(ParseOptions(args.Skip(1)), CancellationToken.None),
                "summary" => await SummaryCommand.RunAsync(ParseOptions(args.Skip(1)), CancellationToken.None),
                "transition" => TransitionCommand.Run(ParseOptions(args.Skip(1))),
                "command" => await CommandCommand.RunAsync(ParseOptions(args.Skip(1)), CancellationToken.None),
                "schedule" => await ScheduleCommand.RunAsync(ParseOptions(args.Skip(1)), CancellationToken.None),
                "tick" => await TickCommand.RunAsync(ParseOptions(args.Skip(1)), CancellationToken.None),
                "status" => await StatusCommand.RunAsync(ParseOptions(args.Skip(1)), CancellationToken.None),
                "metrics" => await MetricsCommand.RunAsync(ParseOptions(args.Skip(1)), CancellationToken.None),
                "board" => await BoardCommand.RunAsync(ParseOptions(args.Skip(1)), CancellationToken.None),
                "watch" => await WatchCommand.RunAsync(ParseOptions(args.Skip(1))),
                "jev-eval" => await JevEvalCommand.RunAsync(ParseOptions(args.Skip(1)), CancellationToken.None),
                "stage-eval" => await StageEvalCommand.RunAsync(ParseOptions(args.Skip(1)), CancellationToken.None),
                "merge-gate" => await MergeGateCommand.RunAsync(ParseOptions(args.Skip(1)), CancellationToken.None),
                "deploy" => await DeployCommand.RunAsync(ParseOptions(args.Skip(1)), CancellationToken.None),
                "ui" => await UiCommand.RunAsync(ParseOptions(args.Skip(1)), CancellationToken.None),
                "product" when args.Length > 2 => await ProductCommand.RunAsync(args[1], args[2], ParseOptions(args.Skip(3)), CancellationToken.None),
                "revision" => RevisionCommand.Run(ParseOptions(args.Skip(1))),
                "judge" => await JudgeCommand.RunAsync(ParseOptions(args.Skip(1)), CancellationToken.None),
                "ops" => await OpsCommand.RunAsync(ParseOptions(args.Skip(1)), CancellationToken.None),
                _ => Usage(),
            };
        }
        catch (Exception ex) when (ex is FormatException or FileNotFoundException or ArgumentException)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 2;
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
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
              factory transition --from STATUS --to STATUS --by ACTOR --on OUTCOME [--origin STATUS] [--root DIR]
              factory command --product NAME --issue N --author LOGIN [--repo OWNER/NAME] [--body FILE|-] [--dry-run] [--no-wake] [--root DIR]
              factory schedule --product NAME [--apply] [--root DIR]
              factory tick [--all | --product NAME [--repo OWNER/NAME]] [--apply] [--started-by tick|command] [--root DIR]
              factory status --product NAME [--events N] [--root DIR]
              factory metrics [--product NAME] [--days N] [--json] [--root DIR]
              factory board --product NAME [--create] [--apply] [--root DIR]
              factory watch [--once]
              factory jev-eval [--pr] [--cases FILE] [--k N] [--variants [--questions FILE]] [--root DIR]
              factory stage-eval --product NAME --role ROLE [--cases FILE] [--k N] [--thinking LEVEL] [--root DIR]
              factory stage-eval --capture RUNFILE --commit SHA --accept V[,V] --why TEXT [--name NAME] [--must-mention W[,W]]
              factory merge-gate --product NAME [--issue N] [--apply] [--root DIR]
              factory deploy --product NAME [--apply] [--retry] [--check] [--root DIR]
              factory ui [--product NAME] [--port 7700] [--tailnet-host NAME] [--root DIR]
              factory product add NAME --repo OWNER/NAME [--memory 8GiB] [--disk 30GiB] [--apply] [--root DIR]
              factory revision [--role ROLE] [--labels L1,L2] [--root DIR]
              factory judge [--apply] [--root DIR]
              factory ops --issue N [--apply] [--no-evals] [--root DIR]
            """);
        return 2;
    }

    // options that take no value
    private static readonly HashSet<string> Flags = new(StringComparer.Ordinal) { "--post", "--dry-run", "--last", "--notify", "--apply", "--variants", "--create", "--once", "--pr", "--no-wake", "--all", "--no-evals", "--check", "--retry", "--json" };

    private static Dictionary<string, string> ParseOptions(IEnumerable<string> args)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var e = args.GetEnumerator();
        while (e.MoveNext())
        {
            var key = e.Current;
            if (Flags.Contains(key))
            {
                result[key[2..]] = "true";
                continue;
            }

            if (!key.StartsWith("--", StringComparison.Ordinal) || !e.MoveNext())
            {
                throw new ArgumentException($"Expected '--option value', got '{key}'.");
            }

            result[key[2..]] = e.Current;
        }

        return result;
    }

    internal static string Require(Dictionary<string, string> o, string key) =>
        o.TryGetValue(key, out var v) ? v : throw new ArgumentException($"Missing --{key}.");

    private static string ReadInput(string pathOrDash) =>
        pathOrDash == "-" ? Console.In.ReadToEnd() : File.ReadAllText(pathOrDash);
}
