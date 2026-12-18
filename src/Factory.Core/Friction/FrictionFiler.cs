using System.Globalization;
using Factory.Core.GitHub;
using Factory.Core.Stages;

namespace Factory.Core.Friction;

/// <summary>
/// The judge's GitHub side (ADR-057), as the factory's account (ADR-022): it reads the friction
/// issues that account opened, and opens or updates them. Title and labels come from the code;
/// the body through stdin, never an argument. A label the account may not set (no write access,
/// the fork path) only costs the label: the issue opens without it and the marker still finds it.
/// </summary>
public sealed class FrictionFiler(IGh gh, string factoryLogin, FrictionConfig config, EventLog events, TextWriter log)
{
    /// <summary>Every issue the factory's account opened in the friction repo with a friction marker, open or closed.</summary>
    public async Task<IReadOnlyList<KnownIssue>> KnownAsync(CancellationToken cancellationToken)
    {
        var list = await gh.RunAsync(config.Repo,
            ["issue", "list", "--repo", config.Repo, "--author", factoryLogin, "--state", "all", "--limit", "500",
             "--search", "factory-friction in:body", "--json", "number,state,createdAt,closedAt,body,author"], null, cancellationToken);
        return list.ExitCode == 0
            ? FrictionIssues.Parse(list.Stdout, factoryLogin)
            : throw new InvalidOperationException($"gh issue list failed: {SecretMasker.Mask(list.Stderr.Trim())}");
    }

    /// <summary>Opens and updates the issues the plan says; the issue numbers it opened. Each issue written is an event.</summary>
    public async Task<IReadOnlyList<int>> ApplyAsync(IReadOnlyList<FrictionStep> steps, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var opened = new List<int>();
        foreach (var step in steps)
        {
            switch (step.Action)
            {
                case FrictionAction.Open:
                    var number = await OpenAsync(step, now, cancellationToken);
                    opened.Add(number);
                    events.Append(FrictionIssues.Event(config.Repo, number, step, now));
                    log.WriteLine($"opened #{Num(number)}: {step.Finding.Fingerprint} ({Num(step.Count)})");
                    break;
                case FrictionAction.Update:
                    var edit = await gh.RunAsync(config.Repo, ["issue", "edit", Num(step.Issue!.Value), "--repo", config.Repo, "--body-file", "-"],
                        FrictionIssues.Body(step, config, now), cancellationToken);
                    if (edit.ExitCode != 0)
                    {
                        throw new InvalidOperationException($"gh issue edit #{Num(step.Issue.Value)} failed: {SecretMasker.Mask(edit.Stderr.Trim())}");
                    }

                    events.Append(FrictionIssues.Event(config.Repo, step.Issue.Value, step, now));
                    log.WriteLine($"updated #{Num(step.Issue.Value)}: {step.Finding.Fingerprint} ({Num(step.Count)})");
                    break;
                default:
                    break;
            }
        }

        return opened;
    }

    /// <summary>The labels a new friction issue gets: the friction label, and with a status (ADR-071) the pipeline's entry labels.</summary>
    public static IReadOnlyList<string> Labels(FrictionConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        List<string> labels = ["--label", config.Label];
        if (config.Status.Length > 0)
        {
            labels.AddRange(["--label", "status:" + config.Status, "--label", "source:agent"]);
        }

        return labels;
    }

    private async Task<int> OpenAsync(FrictionStep step, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var body = FrictionIssues.Body(step, config, now);
        string[] create = ["issue", "create", "--repo", config.Repo, "--title", FrictionIssues.Title(step.Finding), "--body-file", "-"];
        var result = await gh.RunAsync(config.Repo, [.. create, .. Labels(config)], body, cancellationToken);
        if (result.ExitCode != 0)
        {
            // the account may not label issues here (no write access): the marker is what the judge reads back
            log.WriteLine($"warning: couldn't open the issue with its labels ({string.Join(", ", Labels(config).Where(l => l != "--label"))}) ({SecretMasker.Mask(result.Stderr.Trim())}); opening it without");
            result = await gh.RunAsync(config.Repo, create, body, cancellationToken);
        }

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"gh issue create failed: {SecretMasker.Mask(result.Stderr.Trim())}");
        }

        var url = result.Stdout.Trim().Split('\n')[^1].Trim();
        var slash = url.LastIndexOf('/');
        return slash >= 0 && int.TryParse(url[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number
            : throw new InvalidOperationException("the issue was opened, but gh's answer had no issue number");
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}
