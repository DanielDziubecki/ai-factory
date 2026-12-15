using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Factory.Core.Commands;
using Factory.Core.GitHub;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Cli;

/// <summary>
/// factory command --product NAME --issue N --author LOGIN [--repo OWNER/NAME] [--body FILE|-] [--dry-run] [--no-wake] [--root DIR]
///
/// Applies a human's comment command (/approve, /reject, /answer, /pick) to an issue of the
/// product's main repo. --repo, when given, must be that repo (factory-commands.yml passes the
/// event's). The comment's text comes from a file or stdin, never from an argument, and
/// FACTORY_HUMANS from the environment (a JSON array of logins). --dry-run decides and writes
/// nothing. Prints {status, command, from, to, reason}; exit 0 when applied, accepted or ignored,
/// 1 when a human's command was refused, 2 on a usage or config error.
/// A command that moved a label starts a tick in the background (ADR-041), unless --no-wake; its
/// events share one job id and say a command started them.
/// </summary>
public static class CommandCommand
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var paths = FactoryPaths.Discover(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var rules = TransitionRules.Load(paths);
        var product = ProductRegistration.Load(paths, Program.Require(o, "product"));
        // the workflow names the repo the comment came from: an issue number means nothing elsewhere
        if (o.TryGetValue("repo", out var repo) && !product.IsMainRepo(repo))
        {
            throw new ArgumentException($"--repo isn't the main repo in products/{product.Name}/sandbox.env, so its issue numbers mean nothing here");
        }

        var issue = int.TryParse(Program.Require(o, "issue"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
            ? n
            : throw new ArgumentException("--issue must be a positive issue number");
        var author = Program.Require(o, "author");
        var bodySource = o.GetValueOrDefault("body", "-");
        var body = bodySource == "-" ? await Console.In.ReadToEndAsync(cancellationToken) : await File.ReadAllTextAsync(bodySource, cancellationToken);
        var humans = FactoryHumans.Parse(Environment.GetEnvironmentVariable("FACTORY_HUMANS"));
        if (humans.Count == 0)
        {
            Console.Error.WriteLine("warning: FACTORY_HUMANS is empty, so every command is ignored");
        }

        var apply = !o.ContainsKey("dry-run");

        // the factory's GitHub token (ADR-022); a dry run reads the labels with it too
        var tokens = FactoryState.GitHub()
            ?? throw new InvalidOperationException($"commands need the factory's GitHub token in {FactoryState.GitHubEnvPath()} (bash scripts/setup-github.sh)");
        var gh = new GhCli(tokens);

        // a command on the factory's PR applies to the issue its branch is for (ADR-039)
        // only a human's command is looked up: anyone else's is ignored as before, with no reply
        var parsed = CommandParser.Parse(body);
        var target = parsed.Command is null || !humans.Contains(author)
            ? new CommandTarget(issue, null, null)
            : await CommandTarget.ResolveAsync(gh, product.MainRepo, issue, cancellationToken);
        CommandDecision d;
        if (target.Refused is not null)
        {
            d = new CommandDecision(CommandStatus.Rejected, parsed.Command?.Name, null, null, target.Refused);
        }
        else
        {
            var handler = new CommandHandler(rules, humans, new EventLog(FactoryState.EventsPath()).For(EventLog.NewJobId(), EventLog.ByCommand), gh, plans: new PlanStore(FactoryState.PlansPath()));
            d = await handler.HandleAsync(new CommandRequest(product.MainRepo, target.Issue, author, body), apply, cancellationToken);
        }

        if (apply && target.FromPr is { } pr && d.Status is CommandStatus.Applied or CommandStatus.Accepted or CommandStatus.Rejected)
        {
            await ReplyOnPrAsync(gh, product.MainRepo, pr, target, d, cancellationToken);
        }

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            status = d.Status switch
            {
                CommandStatus.Applied => "applied",
                CommandStatus.Accepted => "accepted",
                CommandStatus.Rejected => "rejected",
                _ => "ignored",
            },
            command = d.Command,
            from = d.From,
            to = d.To,
            reason = d.Reason,
        }, Json));

        // ADR-041: a moved label wakes the tick now, not at the next cron round; its lock keeps it to one
        if (TickWaker.ShouldWake(d.Status == CommandStatus.Applied, apply, o.ContainsKey("no-wake")))
        {
            var self = TickWaker.Self(Environment.ProcessPath ?? "dotnet", typeof(CommandCommand).Assembly.Location);
            if (TickWaker.Wake(TickWaker.Command(self, product.Name, paths.Root, FactoryState.TickLogPath()), Console.Error))
            {
                Console.Error.WriteLine("woke the tick");
            }
        }

        return d.Status == CommandStatus.Rejected ? 1 : 0;
    }

    /// <summary>The comment was on a PR: say there what happened and on which issue, so the human isn't left guessing (ADR-039).</summary>
    private static async Task ReplyOnPrAsync(GhCli gh, string repo, int pr, CommandTarget target, CommandDecision d, CancellationToken cancellationToken)
    {
        var issue = target.Issue.ToString(CultureInfo.InvariantCulture);
        var text = d.Status == CommandStatus.Rejected
            ? $"`{d.Command}` not applied: {d.Reason}."
            : $"`{d.Command}` applied to #{issue}{(d.From is not null && d.To is not null ? $": status:{d.From} → status:{d.To}" : "")}.";
        var reply = await gh.RunAsync(repo, ["pr", "comment", pr.ToString(CultureInfo.InvariantCulture), "--repo", repo, "--body-file", "-"],
            text + "\n\n<sub>Written by the factory's command handler.</sub>\n", cancellationToken);
        if (reply.ExitCode != 0)
        {
            Console.Error.WriteLine($"warning: the reply on PR #{pr.ToString(CultureInfo.InvariantCulture)} wasn't posted; the command's outcome stands");
        }
    }
}
