using System.Text.Encodings.Web;
using System.Text.Json;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Cli;

/// <summary>
/// factory transition --from STATUS --to STATUS --by ACTOR --on OUTCOME [--origin STATUS] [--root DIR]
///
/// Checks one label move against factory/config/transitions.yml. Statuses may be given bare
/// (planned) or as labels (status:planned). --origin is the status an escalation came from, needed
/// only to leave needs-human. Prints {"allowed", "reason"}; exit 0 allowed, 1 rejected, 2 for a
/// usage or config error. A caller treats anything but 0 as "don't move the label".
/// </summary>
public static class TransitionCommand
{
    // readable reasons in logs ("->", quotes); the output is never embedded in HTML
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static int Run(Dictionary<string, string> o)
    {
        var paths = FactoryPaths.Discover(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var rules = TransitionRules.Load(paths);
        var check = rules.Check(
            TransitionRules.BareStatus(Program.Require(o, "from")),
            TransitionRules.BareStatus(Program.Require(o, "to")),
            Program.Require(o, "by"),
            Program.Require(o, "on"),
            o.TryGetValue("origin", out var origin) ? TransitionRules.BareStatus(origin) : null);
        Console.WriteLine(JsonSerializer.Serialize(new { allowed = check.Allowed, reason = check.Reason }, Json));
        return check.Allowed ? 0 : 1;
    }
}
