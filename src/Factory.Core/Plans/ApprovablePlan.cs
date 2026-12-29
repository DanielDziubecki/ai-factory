using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Factory.Core.Plans;

public sealed record PlanTicket(string Key, string Title, string Type, string Summary, string AcceptanceHint, IReadOnlyList<string> DependsOn, string Size)
{
    /// <summary>Issues outside this plan the ticket waits for (`waits_for`, ADR-175); empty in a plan from before the field.</summary>
    public IReadOnlyList<int> WaitsFor { get; init; } = [];
}

public sealed record PlanMilestone(string Key, string Title, string Goal, IReadOnlyList<PlanTicket> Tickets)
{
    /// <summary>The milestone's title on GitHub: its key and title, e.g. "M1: Offers in one list".</summary>
    public string GitHubTitle => $"{Key}: {Title}";
}

/// <summary>
/// A planner's output (plan.schema.json) checked for everything `/approve` turns into GitHub
/// objects: keys are unique and well formed, ticket types are the four `type:*` labels, and
/// dependencies name ticket keys, waits are positive issue numbers. Anything else fails closed with a FormatException that names
/// the field, never its text.
/// </summary>
public sealed partial record ApprovablePlan(IReadOnlyList<PlanMilestone> Milestones, bool InjectionSuspected)
{
    public static readonly IReadOnlySet<string> TicketTypes = new HashSet<string>(StringComparer.Ordinal) { "feature", "bug", "chore", "spike" };

    /// <summary>The largest issue number a "Waits for: #N" line carries (<see cref="Stages.OpenIssue.Dependencies"/> reads nine digits).</summary>
    public const int MaxIssueNumber = 999_999_999;

    public int TicketCount => Milestones.Sum(m => m.Tickets.Count);

    /// <summary>Whether a stage's output is a plan (milestones), rather than a question or something else.</summary>
    public static bool IsPlan(JsonObject output) => output["milestones"] is JsonArray && output["escalation"] is null;

    public static ApprovablePlan Parse(JsonObject output)
    {
        if (output["milestones"] is not JsonArray milestones || milestones.Count == 0)
        {
            throw new FormatException("the plan has no milestones");
        }

        var injection = output["injection_suspected"] is JsonValue flag && flag.TryGetValue<bool>(out var b) ? b
            : throw new FormatException("the plan has no injection_suspected flag");
        var milestoneKeys = new HashSet<string>(StringComparer.Ordinal);
        var ticketKeys = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<PlanMilestone>();
        foreach (var node in milestones)
        {
            var m = node as JsonObject ?? throw new FormatException("a milestone isn't an object");
            var key = Key(m, "key", MilestoneKey(), "milestone");
            if (!milestoneKeys.Add(key))
            {
                throw new FormatException($"milestone key {key} appears twice");
            }

            if (m["tickets"] is not JsonArray tickets || tickets.Count is 0 or > 25)
            {
                throw new FormatException($"milestone {key} needs 1 to 25 tickets");
            }

            var parsed = new List<PlanTicket>();
            foreach (var t in tickets)
            {
                var ticket = Ticket(t as JsonObject ?? throw new FormatException($"a ticket of {key} isn't an object"));
                if (!ticketKeys.Add(ticket.Key))
                {
                    throw new FormatException($"ticket key {ticket.Key} appears twice");
                }

                parsed.Add(ticket);
            }

            result.Add(new PlanMilestone(key, Text(m, "title", key), Text(m, "goal", key), parsed));
        }

        return new ApprovablePlan(result, injection);
    }

    private static PlanTicket Ticket(JsonObject t)
    {
        var key = Key(t, "key", TicketKey(), "ticket");
        var type = t["type"]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? t["type"]!.GetValue<string>() : "";
        if (!TicketTypes.Contains(type))
        {
            throw new FormatException($"ticket {key} has no valid type (feature, bug, chore or spike)");
        }

        var deps = new List<string>();
        foreach (var d in t["depends_on"] as JsonArray ?? throw new FormatException($"ticket {key} has no depends_on list"))
        {
            var dep = d?.GetValueKind() == System.Text.Json.JsonValueKind.String ? d.GetValue<string>() : "";
            if (!TicketKey().IsMatch(dep))
            {
                throw new FormatException($"ticket {key} depends on something that isn't a ticket key");
            }

            deps.Add(dep);
        }

        var size = t["size"]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? t["size"]!.GetValue<string>() : "";
        if (size is not ("S" or "M" or "L"))
        {
            throw new FormatException($"ticket {key} has no valid size (S, M or L)");
        }

        return new PlanTicket(key, Text(t, "title", key), type, Text(t, "summary", key), Text(t, "acceptance_hint", key), deps, size) { WaitsFor = Waits(t, key) };
    }

    private static List<int> Waits(JsonObject t, string key)
    {
        if (t["waits_for"] is not { } node)
        {
            return [];
        }

        var waits = new List<int>();
        foreach (var w in node as JsonArray ?? throw new FormatException($"ticket {key} has a waits_for that isn't a list"))
        {
            if (w is not JsonValue value || !value.TryGetValue<int>(out var number) || number is < 1 or > MaxIssueNumber)
            {
                throw new FormatException($"ticket {key} waits for something that isn't an issue number");
            }

            if (!waits.Contains(number))
            {
                waits.Add(number);
            }
        }

        return waits;
    }

    private static string Key(JsonObject o, string name, Regex pattern, string what)
    {
        var value = o[name]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? o[name]!.GetValue<string>() : "";
        return pattern.IsMatch(value) ? value : throw new FormatException($"a {what} has no valid key");
    }

    private static string Text(JsonObject o, string name, string owner)
    {
        var value = o[name]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? o[name]!.GetValue<string>().Trim() : "";
        return value.Length > 0 ? value : throw new FormatException($"{owner} has no {name}");
    }

    [GeneratedRegex("^M[0-9]{1,4}$")]
    private static partial Regex MilestoneKey();

    [GeneratedRegex("^M[0-9]{1,4}-T[0-9]{1,4}$")]
    private static partial Regex TicketKey();
}
