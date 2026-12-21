using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.Commands;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Core.Chat;

/// <summary>
/// The commands an issue takes now, as <see cref="CommandHandler"/> would decide them (ADR-054): none unless
/// its one status is needs-human; a plan the factory posted takes /approve or /reject, and an idea's plan
/// that no approval started building also /answer (ADR-061); otherwise each
/// command whose move transitions.yml allows from needs-human by a human, given the escalation's origin
/// (/pick answers, so it goes with /answer). The chat shows only these, and the agent may propose only
/// these; Apply still goes through the handler, which checks all of it again.
/// </summary>
public static class ChatCommands
{
    public static IReadOnlyList<CommandKind> Allowed(TransitionRules rules, IReadOnlyList<string> statuses, string? origin, PlanRecord? plan)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(statuses);
        if (statuses is not [TransitionRules.NeedsHuman])
        {
            return [];
        }

        if (plan is not null)
        {
            // as CommandHandler decides it: /answer sends an idea's plan back to the planner, until an approval started building it
            return plan.Idea && !plan.Built ? [CommandKind.Approve, CommandKind.Answer, CommandKind.Reject] : [CommandKind.Approve, CommandKind.Reject];
        }

        var allowed = new List<CommandKind>();
        bool Moves(string on) => rules.Resolve(TransitionRules.NeedsHuman, TransitionRules.HumanActor, on, origin).To is not null;
        if (Moves("answer"))
        {
            allowed.Add(CommandKind.Answer);
            allowed.Add(CommandKind.Pick);
        }

        if (Moves("approve"))
        {
            allowed.Add(CommandKind.Approve);
        }

        if (Moves("reject"))
        {
            allowed.Add(CommandKind.Reject);
        }

        return allowed;
    }

    /// <summary>How the prompt and the page name them: <c>/answer &lt;text&gt;, /reject &lt;reason&gt;</c>.</summary>
    public static string Describe(IReadOnlyList<CommandKind> allowed) =>
        allowed.Count == 0 ? "none" : string.Join(", ", allowed.Select(k => k switch
        {
            CommandKind.Answer => "/answer <text>",
            CommandKind.Pick => "/pick <n>",
            CommandKind.Approve => "/approve",
            _ => "/reject <reason>",
        }));
}

/// <summary>
/// The agent's answer in a chat turn (ADR-054): prose for Daniel, and, when they settled on a decision,
/// one fenced block opened by <see cref="Marker"/> holding one JSON object (chat-proposal.schema.json).
/// The prose streams to the page as it comes; the block never shows as text.
/// </summary>
public static class ChatReply
{
    public const string Marker = "```proposal";

    /// <summary>The schema of the proposal block, in factory/schemas.</summary>
    public const string Schema = "chat-proposal.schema.json";

    /// <summary>The most of a reply the chat keeps and shows.</summary>
    public const int TextMax = 12_000;

    /// <summary>
    /// What of the text so far the page may show: everything before the proposal block, less a tail that
    /// could still turn out to be the start of the block's marker.
    /// </summary>
    public static string Visible(string soFar, string marker = Marker)
    {
        ArgumentNullException.ThrowIfNull(soFar);
        ArgumentNullException.ThrowIfNull(marker);
        var at = soFar.IndexOf(marker, StringComparison.Ordinal);
        if (at >= 0)
        {
            return soFar[..at];
        }

        for (var keep = Math.Min(marker.Length - 1, soFar.Length); keep > 0; keep--)
        {
            if (marker.StartsWith(soFar[^keep..], StringComparison.Ordinal))
            {
                return soFar[..^keep];
            }
        }

        return soFar;
    }

    /// <summary>The prose (trimmed, cut at <see cref="TextMax"/>) and the proposal block's text, if any.</summary>
    public static (string Text, string? Proposal) Split(string answer, string marker = Marker)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(marker);
        var at = answer.IndexOf(marker, StringComparison.Ordinal);
        var text = (at < 0 ? answer : answer[..at]).Trim();
        if (text.Length > TextMax)
        {
            text = text[..TextMax] + "\n…(cut)";
        }

        if (at < 0)
        {
            return (text, null);
        }

        var body = answer[(at + marker.Length)..];
        var end = body.IndexOf("```", StringComparison.Ordinal);
        return (text, (end < 0 ? body : body[..end]).Trim());
    }

    /// <summary>
    /// The proposal, checked: one JSON object that matches the schema, a command the issue takes now, and
    /// a command <see cref="CommandParser"/> reads the same way a comment would be read. Otherwise null
    /// and why, in the factory's words (never the model's text).
    /// </summary>
    public static (ChatProposal? Proposal, string? Error) Check(string block, IReadOnlyList<CommandKind> allowed, SchemaValidator schemas, string id)
    {
        ArgumentNullException.ThrowIfNull(block);
        ArgumentNullException.ThrowIfNull(allowed);
        ArgumentNullException.ThrowIfNull(schemas);
        JsonObject? json;
        try
        {
            json = JsonNode.Parse(block) as JsonObject;
        }
        catch (JsonException)
        {
            json = null;
        }

        if (json is null)
        {
            return (null, "the proposal block holds no JSON object");
        }

        var errors = schemas.ValidateAnswer(Schema, json);
        if (errors.Count > 0)
        {
            return (null, "the proposal doesn't match its schema: " + string.Join("; ", errors.Take(3)));
        }

        var kind = Enum.Parse<CommandKind>(json["command"]!.GetValue<string>(), ignoreCase: true);
        if (!allowed.Contains(kind))
        {
            return (null, $"/{kind.ToString().ToLowerInvariant()} isn't a command this issue takes now (it takes {ChatCommands.Describe(allowed)})");
        }

        var argument = json["argument"]?.GetValue<string>()?.Trim();
        var proposal = new ChatProposal(id, kind, string.IsNullOrEmpty(argument) ? null : argument, json["reason"]!.GetValue<string>().Trim());
        var parsed = CommandParser.Parse(proposal.Body);
        if (parsed.Command is not { } command || command.Kind != kind)
        {
            return (null, "the proposed command isn't one a comment could carry: " + (parsed.Error ?? "it doesn't parse"));
        }

        return (proposal with { Argument = command.Argument }, null);
    }
}
