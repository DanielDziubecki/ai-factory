using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Factory.Core.Commands;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Ui;

namespace Factory.Core.Chat;

/// <summary>The names the issue chat writes under (ADR-054).</summary>
public static class IssueChat
{
    /// <summary>The role in models.yml, and the <c>stage</c> and <c>actor</c> of its events.</summary>
    public const string Role = "issue_chat";

    /// <summary>A turn that answered.</summary>
    public const string Replied = "replied";

    /// <summary>A turn that gave no answer: Pi failed, timed out or said nothing.</summary>
    public const string Failed = "failed";

    /// <summary>A turn a brake held before any model ran (<see cref="ChatBudget"/>).</summary>
    public const string Refused = "budget_exceeded";

    /// <summary>The injection gate's verdict on the chat's inputs: <c>gate_clean</c>, <c>gate_suspected</c>, <c>gate_unavailable</c>.</summary>
    public const string GatePrefix = "gate_";

    /// <summary>Whether an event's stage is a panel chat's turn, the issue chat's, the idea chat's or the inbox's (ADR-054, ADR-064, ADR-080): never a stage run.</summary>
    public static bool IsChat(string? stage) => stage is Role or IdeaChat.Role || Inbox.IsInbox(stage);
}

/// <summary>Everything a chat turn reads, assembled by the executor (ADR-054): the model fetches nothing.</summary>
public sealed record ChatSetup(
    string Title,
    IReadOnlyList<string> Statuses,
    string? Origin,
    IReadOnlyList<CommandKind> Allowed,
    IReadOnlyList<StageInput> Inputs,
    PullRequestSnapshot? Pr);

/// <summary>
/// The chat's inputs and facts (ADR-054). Inputs are data, each in its own untrusted block: the issue and
/// each comment (the spec, the critic's and reviewer's findings, escalations), the factory PR's title, body,
/// diff and comments when there is one, the page's sentence on why the issue waits, and the issue's
/// events from the factory's log. All of it but the issue and comments by accounts with write access goes
/// through the injection gate (ADR-024, ADR-027). The facts are the factory's own: status, origin and the
/// commands the issue takes now, never issue text.
/// </summary>
public static class ChatContext
{
    /// <summary>The most events of the issue a turn reads, newest kept.</summary>
    public const int EventsShown = 60;

    private const int FieldMax = 400;

    private static readonly string[] DetailKeys = ["summary", "reason", "error"];

    public static IReadOnlyList<StageInput> Inputs(string repo, int issue, IssueSnapshot snapshot, IReadOnlySet<string> writers,
        PullRequestSnapshot? pr, string? diff, IReadOnlySet<string>? prWriters, string? waitSummary, IEnumerable<JsonObject> events)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(events);
        var inputs = new List<StageInput>(IssueStage.Inputs(repo, issue, snapshot, writers));
        if (pr is not null)
        {
            inputs.AddRange(PullRequests.Inputs(repo, pr, diff ?? "", prWriters));
        }

        if (!string.IsNullOrWhiteSpace(waitSummary))
        {
            // the page's sentence: written by the factory, like its own comments, so trusted (ADR-027):
            // it tells Daniel which command to send, which reads to Jev as text aimed at the agents
            inputs.Add(new($"factory ui: why {repo}#{Num(issue)} waits", waitSummary.Trim(), Trusted: true));
        }

        var lines = Lines(repo, issue, events);
        if (lines.Count > 0)
        {
            inputs.Add(new($"the factory's event log for {repo}#{Num(issue)}, oldest first", string.Join('\n', lines), Trusted: true));
        }

        return inputs;
    }

    /// <summary>The issue's events in plain lines: time, what happened, the move, and the recorded reason or summary.</summary>
    public static IReadOnlyList<string> Lines(string repo, int issue, IEnumerable<JsonObject> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        return [.. events
            .Where(e => e["repo"]?.ToString() == repo && e["issue"] is JsonValue n && n.TryGetValue<int>(out var number) && number == issue
                && !EventReader.IsWait(e) && e["stage"]?.ToString() != IssueChat.Role)
            .TakeLast(EventsShown)
            .Select(e =>
            {
                var ts = Spend.Ts(e)?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "?";
                var line = $"{ts} {Dashboard.Say(e)}";
                foreach (var key in DetailKeys)
                {
                    if (e[key] is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) && !line.Contains(text, StringComparison.Ordinal))
                    {
                        line += $" | {key}: {Dashboard.Clean(text, FieldMax)}";
                    }
                }

                return line;
            })];
    }

    /// <summary>The factory's facts for the prompt: never issue text, so they sit outside the data blocks.</summary>
    public static string Facts(string repo, int issue, ChatSetup setup, string? worktree, string? worktreeOf)
    {
        ArgumentNullException.ThrowIfNull(setup);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"- Issue: {repo}#{Num(issue)}\n");
        sb.Append(CultureInfo.InvariantCulture, $"- Status now: {(setup.Statuses.Count == 0 ? "none" : string.Join(", ", setup.Statuses.Select(s => "status:" + s)))}\n");
        if (setup.Statuses is ["needs-human"])
        {
            sb.Append(CultureInfo.InvariantCulture, $"- It went to needs-human from: {setup.Origin ?? "unknown (the factory recorded no origin)"}\n");
        }

        sb.Append(CultureInfo.InvariantCulture, $"- Commands it takes now: {ChatCommands.Describe(setup.Allowed)}\n");
        if (setup.Pr is { } pr)
        {
            sb.Append(CultureInfo.InvariantCulture, $"- Its factory PR: #{Num(pr.Number)}, head {pr.HeadSha}\n");
        }

        sb.Append(worktree is null
            ? "- No checkout of the code this turn: you have no files to read.\n"
            : $"- Your working directory: a read-only checkout of the product at {worktreeOf}.\n");
        return sb.ToString();
    }

    /// <summary>A hash over every input's source and text: the gate asks Jev again only when it changes.</summary>
    public static string Hash(IEnumerable<StageInput> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var sb = new StringBuilder();
        foreach (var i in inputs)
        {
            sb.Append(i.Source).Append('\0').Append(i.Trusted ? '1' : '0').Append('\0').Append(i.Text).Append('\0');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}
