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
/// factory command --product NAME --issue N --author LOGIN [--repo OWNER/NAME] [--body FILE|-] [--dry-run] [--root DIR]
///
/// Applies a human's comment command (/approve, /reject, /answer, /pick) to an issue of the
/// product's main repo. --repo, when given, must be that repo (factory-commands.yml passes the
/// event's). The comment's text comes from a file or stdin, never from an argument, and
/// FACTORY_HUMANS from the environment (a JSON array of logins). --dry-run decides and writes
/// nothing. Prints {status, command, from, to, reason}; exit 0 when applied, accepted or ignored,
/// 1 when a human's command was refused, 2 on a usage or config error.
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
        var handler = new CommandHandler(rules, humans, new EventLog(FactoryState.EventsPath()), new GhCli(tokens), plans: new PlanStore(FactoryState.PlansPath()));
        var d = await handler.HandleAsync(new CommandRequest(product.MainRepo, issue, author, body), apply, cancellationToken);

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
        return d.Status == CommandStatus.Rejected ? 1 : 0;
    }
}
