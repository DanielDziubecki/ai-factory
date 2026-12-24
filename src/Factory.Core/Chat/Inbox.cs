using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.Commands;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Factory.Core.Ui;

namespace Factory.Core.Chat;

/// <summary>
/// The factory-wide inbox (ADR-080): every wait for Daniel across the products, a brief of at most five
/// sentences on what needs him (<see cref="BriefRole"/>), and one conversation about all of them that can
/// propose several decisions at once (<see cref="ChatRole"/>). Both are `factory ui`'s, never the tick's.
/// </summary>
public static class Inbox
{
    /// <summary>The brief's role in models.yml, and the <c>stage</c> and <c>actor</c> of its events.</summary>
    public const string BriefRole = "inbox_brief";

    /// <summary>The inbox chat's role in models.yml, and the <c>stage</c> and <c>actor</c> of its events.</summary>
    public const string ChatRole = "inbox_chat";

    /// <summary>The fenced block the brief's answer carries its JSON in.</summary>
    public const string BriefMarker = "```brief";

    /// <summary>The fenced block an inbox chat answer carries its decisions in.</summary>
    public const string DecisionsMarker = "```decisions";

    public const string BriefSchema = "inbox-brief.schema.json";
    public const string DecisionsSchema = "inbox-decisions.schema.json";

    /// <summary>The most sentences a brief has.</summary>
    public const int SentencesMax = 5;

    /// <summary>The most characters of one sentence.</summary>
    public const int SentenceMax = 300;

    /// <summary>The newest comments of each waiting issue the inbox chat reads.</summary>
    public const int CommentsShown = 3;

    /// <summary>The most of one comment the inbox chat reads; the issue chat has the rest.</summary>
    public const int CommentMax = 3000;

    /// <summary>The name the inbox chat's file and lock go by: it is no repo's and no issue's.</summary>
    public const string ChatName = "factory-inbox";

    /// <summary>Whether an event's stage is the inbox's: a model run of the panel, never a stage run.</summary>
    public static bool IsInbox(string? stage) => stage is BriefRole or ChatRole;

    internal static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// One wait for Daniel as the inbox reads it: the page's wait item (ADR-052), its product and repo, and the
/// commands the issue takes now (<see cref="ChatCommands"/>): none for a merge or a closed issue, which no
/// command moves. <see cref="Author"/> is the login that opened the issue, when the page's list gave it: the brief
/// trusts its title when that login writes to the repo (ADR-159).
/// </summary>
public sealed record InboxWait(string Product, string Repo, int Issue, string Title, string Kind, string Summary, IReadOnlyList<CommandKind> Allowed, string? Author = null)
{
    /// <summary>How the brief and the chat name it: <c>shop #57</c>.</summary>
    public string Name => $"{Product} #{Inbox.Num(Issue)}";
}

/// <summary>The inbox's waits, built from the page's list (ADR-080), and what the two inbox roles read of them.</summary>
public static class InboxWaits
{
    /// <summary>
    /// The page's waits, in its order, each with its repo and the commands it takes. A wait of a product the
    /// panel doesn't know is left out. The summary is the wait's crux (ADR-052), or its short reason when it has none.
    /// </summary>
    public static IReadOnlyList<InboxWait> From(IEnumerable<WaitItem> waits, IReadOnlyDictionary<string, string> repos, Func<string, int, string, IReadOnlyList<CommandKind>> allowed)
    {
        ArgumentNullException.ThrowIfNull(waits);
        ArgumentNullException.ThrowIfNull(repos);
        ArgumentNullException.ThrowIfNull(allowed);
        return [.. waits.Where(w => repos.ContainsKey(w.Product)).Select(w =>
        {
            var repo = repos[w.Product];
            return new InboxWait(w.Product, repo, w.Issue, w.Title, w.Kind, w.Summary.Length > 0 ? w.Summary : w.Why, allowed(repo, w.Issue, w.Kind), w.Author);
        })];
    }

    /// <summary>
    /// The commands a wait of this kind takes, as the issue chat decides them: a plan or an escalation is in
    /// needs-human and takes what its origin and plan record allow; a merge, a closed issue or a failed deploy takes none.
    /// </summary>
    public static IReadOnlyList<CommandKind> Allowed(TransitionRules rules, string kind, string? origin, PlanRecord? plan) =>
        kind is "plan" or "escalation" ? ChatCommands.Allowed(rules, [TransitionRules.NeedsHuman], origin, plan) : [];

    /// <summary>
    /// The brief's cache key: a hash over every wait's product, issue, kind, title, summary and commands, in a
    /// fixed order. The page's order and its refreshes don't change it; a new, gone or changed wait does.
    /// </summary>
    /// <summary>
    /// Which issues wait and for what, without their sentences: a brief written for the same issues still serves while
    /// their summaries settle (<see cref="InboxBriefWriter.Settle"/>, ADR-093).
    /// </summary>
    public static string Issues(IEnumerable<InboxWait> waits)
    {
        ArgumentNullException.ThrowIfNull(waits);
        var all = waits.OrderBy(w => w.Product, StringComparer.Ordinal).ThenBy(w => w.Issue).Select(w => $"{w.Product}\0{Inbox.Num(w.Issue)}\0{w.Kind}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', all))));
    }

    public static string Key(IEnumerable<InboxWait> waits)
    {
        ArgumentNullException.ThrowIfNull(waits);
        var sb = new StringBuilder();
        foreach (var w in waits.OrderBy(w => w.Product, StringComparer.Ordinal).ThenBy(w => w.Issue))
        {
            sb.Append(w.Product).Append('\0').Append(Inbox.Num(w.Issue)).Append('\0').Append(w.Kind).Append('\0').Append(w.Title).Append('\0')
                .Append(w.Summary).Append('\0').Append(string.Join(',', w.Allowed)).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>The factory's facts on the waits, one line each: never issue text, so they sit outside the data blocks.</summary>
    public static string Facts(IReadOnlyList<InboxWait> waits)
    {
        ArgumentNullException.ThrowIfNull(waits);
        if (waits.Count == 0)
        {
            return "- Nothing waits for Daniel.\n";
        }

        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"- {Inbox.Num(waits.Count)} wait(s) for Daniel, in the panel's order:\n");
        foreach (var w in waits)
        {
            sb.Append(CultureInfo.InvariantCulture, $"  - {w.Name} ({w.Repo}#{Inbox.Num(w.Issue)}): {w.Kind}; takes {ChatCommands.Describe(w.Allowed)}\n");
        }

        return sb.ToString();
    }

    /// <summary>
    /// What the brief reads of each wait: its title, from GitHub, trusted only when its author has write access to the
    /// wait's repo (<paramref name="writers"/>, per repo; ADR-027, ADR-159), otherwise untrusted data the injection gate
    /// reads; and the page's sentence on why it waits, the factory's own record (ADR-052), trusted as in the issue chat (ADR-054).
    /// A wait with no known author, or a repo missing from <paramref name="writers"/>, is untrusted.
    /// </summary>
    public static IReadOnlyList<StageInput> BriefInputs(IReadOnlyList<InboxWait> waits, IReadOnlyDictionary<string, IReadOnlySet<string>> writers)
    {
        ArgumentNullException.ThrowIfNull(waits);
        ArgumentNullException.ThrowIfNull(writers);
        var inputs = new List<StageInput>();
        foreach (var w in waits)
        {
            var trusted = w.Author is { } author && writers.TryGetValue(w.Repo, out var repoWriters) && repoWriters.Contains(author);
            inputs.Add(new($"{w.Name}: the issue's title on GitHub, by {w.Author ?? "an unknown author"}", w.Title, trusted));
            if (!string.IsNullOrWhiteSpace(w.Summary))
            {
                inputs.Add(new($"factory ui: why {w.Name} waits", w.Summary.Trim(), Trusted: true));
            }
        }

        return inputs;
    }

    /// <summary>
    /// The writers among the waits' authors, per repo (<see cref="RepoWriters.AmongAsync"/>): asked once per repo for its
    /// distinct authors. Fails closed: a repo whose lookup can't run (gh missing, a broken process) has no writers.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, IReadOnlySet<string>>> WritersAsync(IGh gh, IReadOnlyList<InboxWait> waits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gh);
        ArgumentNullException.ThrowIfNull(waits);
        var writers = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var repo in waits.GroupBy(w => w.Repo, StringComparer.Ordinal))
        {
            var authors = repo.Select(w => w.Author).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            if (authors.Count == 0)
            {
                continue;
            }

            try
            {
                writers[repo.Key] = await RepoWriters.AmongAsync(gh, repo.Key, authors, cancellationToken);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                writers[repo.Key] = new HashSet<string>();
            }
        }

        return writers;
    }

    /// <summary>
    /// What the inbox chat reads of one wait: its title, the page's sentence on why it waits (trusted, the factory's
    /// record), and its newest <see cref="Inbox.CommentsShown"/> comments, each cut at <see cref="Inbox.CommentMax"/>.
    /// The title and each comment are trusted only when their author has write access (ADR-027), as for a stage.
    /// </summary>
    public static IReadOnlyList<StageInput> ChatInputs(InboxWait wait, IssueSnapshot snapshot, IReadOnlySet<string> writers)
    {
        ArgumentNullException.ThrowIfNull(wait);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(writers);
        var inputs = new List<StageInput> { new($"{wait.Name}: its title on GitHub, by {snapshot.Author}", snapshot.Title, writers.Contains(snapshot.Author)) };
        if (!string.IsNullOrWhiteSpace(wait.Summary))
        {
            inputs.Add(new($"factory ui: why {wait.Name} waits", wait.Summary.Trim(), Trusted: true));
        }

        var first = Math.Max(0, snapshot.Comments.Count - Inbox.CommentsShown);
        for (var i = first; i < snapshot.Comments.Count; i++)
        {
            var c = snapshot.Comments[i];
            var trusted = writers.Contains(c.Author);
            var body = c.Body.Length <= Inbox.CommentMax ? c.Body : c.Body[..Inbox.CommentMax] + "\n…(cut; the issue has the rest)";
            inputs.Add(new(IssueStage.CommentSource(wait.Repo, wait.Issue, i + 1, c.Author, c.Body, trusted), body, trusted));
        }

        return inputs;
    }
}

/// <summary>
/// One decision the inbox chat proposes (ADR-080): which product's issue, the command a comment would carry, and
/// a short reason. Checked against the issue's commands before it is shown; applied only by Daniel's Apply, through
/// the issue chat's path (<see cref="PanelApply"/>).
/// </summary>
public sealed record InboxProposal(string Id, string Product, int Issue, CommandKind Kind, string? Argument, string Reason)
{
    /// <summary>The command as a comment would carry it: <c>/answer text</c>, <c>/approve</c>.</summary>
    public string Body => "/" + Kind.ToString().ToLowerInvariant() + (string.IsNullOrEmpty(Argument) ? "" : " " + Argument);

    /// <summary>Set once Daniel applied it.</summary>
    public ChatApplied? Applied { get; init; }

    public string Name => $"{Product} #{Inbox.Num(Issue)}";
}

/// <summary>
/// The decisions block of an inbox chat answer (inbox-decisions.schema.json), checked: each decision names a wait
/// the turn read, a command that issue takes now, and a command <see cref="CommandParser"/> reads the way a comment
/// would be read. A decision that fails is left out with the factory's reason (never the model's text); the others stay.
/// </summary>
public static class InboxReply
{
    public static (IReadOnlyList<InboxProposal> Kept, IReadOnlyList<string> LeftOut) Check(string block, IReadOnlyList<InboxWait> waits, SchemaValidator schemas, Func<string> newId)
    {
        ArgumentNullException.ThrowIfNull(block);
        ArgumentNullException.ThrowIfNull(waits);
        ArgumentNullException.ThrowIfNull(schemas);
        ArgumentNullException.ThrowIfNull(newId);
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
            return ([], ["the decisions block holds no JSON object"]);
        }

        var errors = schemas.ValidateAnswer(Inbox.DecisionsSchema, json);
        if (errors.Count > 0)
        {
            return ([], ["the decisions don't match their schema: " + string.Join("; ", errors.Take(3))]);
        }

        var kept = new List<InboxProposal>();
        var leftOut = new List<string>();
        foreach (var item in json["decisions"]!.AsArray().OfType<JsonObject>())
        {
            var product = item["product"]!.GetValue<string>();
            var issue = item["issue"]!.GetValue<int>();
            var kind = Enum.Parse<CommandKind>(item["command"]!.GetValue<string>(), ignoreCase: true);
            var name = $"{Dashboard.Clean(product, 40)} #{Inbox.Num(issue)}";
            var wait = waits.FirstOrDefault(w => w.Product == product && w.Issue == issue);
            if (wait is null)
            {
                leftOut.Add($"{name} isn't one of the waits the chat read");
                continue;
            }

            if (kept.Any(p => p.Product == product && p.Issue == issue))
            {
                leftOut.Add($"a second decision for {name}: one per issue");
                continue;
            }

            if (!wait.Allowed.Contains(kind))
            {
                leftOut.Add($"/{kind.ToString().ToLowerInvariant()} isn't a command {name} takes now (it takes {ChatCommands.Describe(wait.Allowed)})");
                continue;
            }

            var argument = item["argument"]?.GetValue<string>()?.Trim();
            var proposal = new InboxProposal(newId(), product, issue, kind, string.IsNullOrEmpty(argument) ? null : argument, item["reason"]!.GetValue<string>().Trim());
            var parsed = CommandParser.Parse(proposal.Body);
            if (parsed.Command is not { } command || command.Kind != kind)
            {
                leftOut.Add($"the command for {name} isn't one a comment could carry: " + (parsed.Error ?? "it doesn't parse"));
                continue;
            }

            kept.Add(proposal with { Argument = command.Argument });
        }

        return (kept, leftOut);
    }
}

/// <summary>
/// Apply in the panel (ADR-054, ADR-080): one decision runs through <see cref="CommandHandler"/> as a comment
/// command would, by <c>human</c> via the panel, so the issue gets the `## Decided in the factory panel` comment
/// (ADR-072). The issue chat and the inbox both apply through here, each under the issue's chat lock.
/// </summary>
public static class PanelApply
{
    /// <summary>The handler's decision on one command from the panel.</summary>
    public static Task<CommandDecision> DecideAsync(CommandHandler handler, string repo, int issue, string body, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return handler.HandleAsync(new CommandRequest(repo, issue, TransitionRules.HumanActor, body, CommandVia.Panel, reason), apply: true, cancellationToken);
    }

    /// <summary>
    /// One decision under the issue's chat lock (<c>locks/chat</c>, the one an issue chat's turn and Apply hold), so it
    /// never runs beside that issue's chat: a held lock is a refusal, and nothing moves.
    /// </summary>
    public static async Task<ChatApplied> RunAsync(CommandHandler handler, string chatLocks, string repo, int issue, string body, string reason, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        using var held = IssueLock.TryTake(chatLocks, repo, issue);
        if (held is null)
        {
            return new ChatApplied(now, Refused, null, null, "a chat turn or another Apply runs on this issue; try again when it ended");
        }

        CommandDecision d;
        try
        {
            d = await DecideAsync(handler, repo, issue, body, reason, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return new ChatApplied(now, Refused, null, null, "not applied: " + SecretMasker.Mask(ex.Message));
        }

        return d.Status == CommandStatus.Applied
            ? new ChatApplied(now, Applied, d.From, d.To, d.Reason)
            : new ChatApplied(now, Refused, d.From, d.To, "not applied: " + d.Reason);
    }

    public const string Applied = "applied";
    public const string Refused = "refused";
}

/// <summary>What an Apply leaves in the inbox chat (ADR-080): the outcome on the decision it applied.</summary>
public static class InboxApply
{
    /// <summary>The decisions of the chat's newest answer that aren't applied yet: a newer answer replaces them.</summary>
    public static IReadOnlyList<InboxProposal> Open(ChatConversation chat)
    {
        ArgumentNullException.ThrowIfNull(chat);
        return chat.Messages.LastOrDefault(m => m.From == ChatMessage.Agent) is { Decisions: { } d } ? [.. d.Where(p => p.Applied is null)] : [];
    }

    /// <summary>The open decision with this id; otherwise why it can't be applied.</summary>
    public static (InboxProposal? Proposal, string? Refusal) Find(ChatConversation chat, string id)
    {
        ArgumentNullException.ThrowIfNull(chat);
        return Open(chat).FirstOrDefault(p => p.Id == id) is { } open
            ? (open, null)
            : (null, chat.Messages.Any(m => m.Decisions?.Any(p => p.Id == id && p.Applied is not null) == true)
                ? "this decision was already applied"
                : "this isn't one of the chat's open decisions: a newer answer replaced it, or there is none");
    }

    public static ChatConversation Mark(ChatConversation chat, string id, ChatApplied applied)
    {
        ArgumentNullException.ThrowIfNull(chat);
        var i = chat.Messages.FindLastIndex(m => m.Decisions?.Any(p => p.Id == id) == true);
        if (i < 0)
        {
            throw new InvalidOperationException("no message carries that decision");
        }

        chat.Messages[i] = chat.Messages[i] with { Decisions = [.. chat.Messages[i].Decisions!.Select(p => p.Id == id ? p with { Applied = applied } : p)] };
        return chat;
    }

    /// <summary>
    /// Apply all: each open decision, in the order the agent gave them, through <paramref name="applyOne"/>, the
    /// per-issue path (<see cref="PanelApply.RunAsync"/>). A refusal doesn't stop the others; each outcome is returned.
    /// </summary>
    public static async Task<IReadOnlyList<(InboxProposal Proposal, ChatApplied Outcome)>> AllAsync(ChatConversation chat,
        Func<InboxProposal, CancellationToken, Task<ChatApplied>> applyOne, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(applyOne);
        var outcomes = new List<(InboxProposal, ChatApplied)>();
        foreach (var p in Open(chat))
        {
            cancellationToken.ThrowIfCancellationRequested();
            outcomes.Add((p, await applyOne(p, cancellationToken)));
        }

        return outcomes;
    }
}
