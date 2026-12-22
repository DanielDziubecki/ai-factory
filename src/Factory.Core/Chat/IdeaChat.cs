using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.Attention;
using Factory.Core.GitHub;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Core.Chat;

/// <summary>The names the idea chat writes under (ADR-064).</summary>
public static class IdeaChat
{
    /// <summary>The role in models.yml, and the <c>stage</c> and <c>actor</c> of its events.</summary>
    public const string Role = "idea_chat";

    /// <summary>A draft has no issue yet: its conversation, lock and events are the product's issue 0.</summary>
    public const int Conversation = 0;

    /// <summary>The block that carries the draft, and its name in the prompt.</summary>
    public const string Block = "draft";

    public const string Marker = "```" + Block;

    /// <summary>The schema of the draft block, in factory/schemas.</summary>
    public const string Schema = "idea-draft.schema.json";

    public const string OneTicket = "one_ticket";
    public const string SeveralTickets = "several_tickets";

    /// <summary>What Daniel did with a draft, as the conversation records it.</summary>
    public const string Accepted = "accepted";

    public const string Planned = "planned";

    /// <summary>The status an accepted draft opens in: the scheduler moves it to refining within the WIP limit.</summary>
    public const string AcceptedStatus = "planned";

    /// <summary>The chat's read-only worktree in the product's sandbox, beside the stages' ones: <c>~/work/&lt;repo&gt;-idea-chat</c>.</summary>
    public static string Worktree(ProductRegistration product)
    {
        ArgumentNullException.ThrowIfNull(product);
        return $"{IncusAgentRunner.AgentHome}/work/{product.RepoFolder}-idea-chat";
    }
}

/// <summary>An existing issue the draft overlaps or depends on (ADR-064).</summary>
public sealed record IdeaRelated(int Issue, string Note);

/// <summary>
/// The idea chat's draft (ADR-064, idea-draft.schema.json), checked by the executor: what Accept or Plan it
/// opens. The issue's description is rendered from it here, never taken from the page.
/// </summary>
public sealed record IdeaDraft
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Type { get; init; }
    public required string Size { get; init; }
    public required string SizeReason { get; init; }
    public required string Problem { get; init; }
    public required string Outcome { get; init; }
    public List<string> AcceptanceCriteria { get; init; } = [];
    public List<string> OutOfScope { get; init; } = [];
    public List<string> OpenQuestions { get; init; } = [];
    public List<IdeaRelated> Related { get; init; } = [];

    public bool OneTicket => Size == IdeaChat.OneTicket;

    /// <summary>The issue's description: Markdown sections, the empty ones left out.</summary>
    public string Description()
    {
        var sb = new StringBuilder();
        sb.Append("## Problem\n").Append(Problem.Trim()).Append("\n\n");
        sb.Append("## Outcome\n").Append(Outcome.Trim()).Append("\n\n");
        sb.Append("## Acceptance criteria\n");
        foreach (var c in AcceptanceCriteria)
        {
            sb.Append("- [ ] ").Append(OneLine(c)).Append('\n');
        }

        List(sb, "Out of scope", OutOfScope);
        List(sb, "Open questions", OpenQuestions);
        List(sb, "Related issues", [.. Related.Select(r => $"#{r.Issue.ToString(CultureInfo.InvariantCulture)}: {r.Note}")]);
        return sb.ToString().Trim();
    }

    /// <summary>The body an accepted draft opens with: its description, and where it came from and what happens next.</summary>
    public string AcceptedBody() =>
        Description() + "\n\n<sub>Drafted with the factory's idea chat in `factory ui` and accepted there (ADR-064). It skips the idea planner: "
        + "the scheduler moves it to the refiner, then the spec critic, as every planned ticket.</sub>";

    private static void List(StringBuilder sb, string heading, List<string> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        sb.Append("\n## ").Append(heading).Append('\n');
        foreach (var item in items)
        {
            sb.Append("- ").Append(OneLine(item)).Append('\n');
        }
    }

    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>
    /// The draft block, checked: one JSON object that matches the schema, a one-line title, and a description
    /// within ADR-061's limits once rendered. A related issue the executor didn't list is dropped. Otherwise
    /// null and why, in the factory's words (never the model's text).
    /// </summary>
    public static (IdeaDraft? Draft, string? Error) Check(string block, SchemaValidator schemas, IReadOnlySet<int> known, string id)
    {
        ArgumentNullException.ThrowIfNull(block);
        ArgumentNullException.ThrowIfNull(schemas);
        ArgumentNullException.ThrowIfNull(known);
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
            return (null, "the draft block holds no JSON object");
        }

        var errors = schemas.ValidateAnswer(IdeaChat.Schema, json);
        if (errors.Count > 0)
        {
            return (null, "the draft doesn't match its schema: " + string.Join("; ", errors.Take(3)));
        }

        static string S(JsonObject o, string key) => o[key]!.GetValue<string>().Trim();
        static List<string> L(JsonObject o, string key) => [.. o[key]!.AsArray().Select(n => n!.GetValue<string>().Trim()).Where(s => s.Length > 0)];
        var related = json["related"]!.AsArray().Select(n => n!.AsObject())
            .Select(o => new IdeaRelated(o["issue"]!.GetValue<int>(), OneLine(o["note"]!.GetValue<string>())))
            .Where(r => known.Contains(r.Issue))
            .DistinctBy(r => r.Issue)
            .ToList();
        var draft = new IdeaDraft
        {
            Id = id,
            Title = S(json, "title"),
            Type = S(json, "type"),
            Size = S(json, "size"),
            SizeReason = S(json, "size_reason"),
            Problem = S(json, "problem"),
            Outcome = S(json, "outcome"),
            AcceptanceCriteria = L(json, "acceptance_criteria"),
            OutOfScope = L(json, "out_of_scope"),
            OpenQuestions = L(json, "left_open"),
            Related = related,
        };
        if (draft.AcceptanceCriteria.Count == 0)
        {
            return (null, "the draft has no acceptance criteria");
        }

        return IdeaPlan.Check(draft.Title, draft.Description(), out var error) is null
            ? (null, "the draft can't be opened as an issue: " + error)
            : (draft, null);
    }
}

/// <summary>Everything a draft turn reads, assembled by the executor (ADR-064): the model fetches nothing.</summary>
public sealed record IdeaChatSetup(IReadOnlyList<StageInput> Inputs, IReadOnlySet<int> Issues);

/// <summary>What a draft turn needs from the world outside it: the product's issues, Jev, and the sandbox's git.</summary>
public interface IIdeaChatWorld
{
    /// <summary>The product's open and recently closed issues, as the turn's inputs.</summary>
    Task<IdeaChatSetup> ReadAsync(CancellationToken cancellationToken);

    /// <summary>The injection gate on the inputs (ADR-024).</summary>
    Task<GateVerdict> GateAsync(IReadOnlyList<StageInput> inputs, CancellationToken cancellationToken);

    /// <summary>The chat's read-only worktree at main: its path, commit and what it is.</summary>
    Task<(string Worktree, string Sha, string Of)> CheckoutAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The idea chat's inputs and facts (ADR-064). The input is the product's issues, one line each (number,
/// state, status and type labels, title), in one untrusted block the injection gate reads: their titles are
/// GitHub text anyone who can open an issue writes. The facts are the factory's own.
/// </summary>
public static class IdeaChatContext
{
    /// <summary>The most open and the most recently closed issues a turn reads.</summary>
    public const int OpenShown = 200;

    public const int ClosedShown = 30;

    private const int TitleMax = 160;

    /// <summary>The input from `gh issue list --json number,title,labels` for open and closed issues.</summary>
    public static IdeaChatSetup Setup(string repo, string openJson, string closedJson)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var lines = new List<string>();
        var numbers = new HashSet<int>();
        foreach (var (json, state, most) in new[] { (openJson, "open", OpenShown), (closedJson, "closed", ClosedShown) })
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var i in doc.RootElement.EnumerateArray().Take(most))
            {
                var number = i.GetProperty("number").GetInt32();
                var labels = i.TryGetProperty("labels", out var ls) && ls.ValueKind == JsonValueKind.Array
                    ? ls.EnumerateArray().Select(l => l.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "")
                        .Where(n => n.StartsWith("status:", StringComparison.Ordinal) || n.StartsWith("type:", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList()
                    : [];
                var title = Ui.Dashboard.Clean(i.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "", TitleMax);
                if (numbers.Add(number))
                {
                    lines.Add($"#{number.ToString(CultureInfo.InvariantCulture)} [{state}{(labels.Count == 0 ? "" : " " + string.Join(' ', labels))}] {title}");
                }
            }
        }

        var text = lines.Count == 0 ? "(none: the product has no issues yet)" : string.Join('\n', lines);
        return new([new StageInput($"the open and recently closed issues of {repo}", text)], numbers);
    }

    /// <summary>The factory's facts for the prompt: never issue text, so they sit outside the data blocks.</summary>
    public static string Facts(ProductRegistration product, string worktreeOf, int issues)
    {
        ArgumentNullException.ThrowIfNull(product);
        return $"- Product: {product.Name}, repo {product.MainRepo}\n"
            + $"- Your working directory: a read-only checkout of {product.MainRepo} at {worktreeOf}.\n"
            + $"- Issues listed below: {issues.ToString(CultureInfo.InvariantCulture)}; `related` may name only these.\n"
            + $"- Limits: title ≤ {IdeaPlan.TitleMax.ToString(CultureInfo.InvariantCulture)} characters, one line; the rendered description ≤ {IdeaPlan.DescriptionMax.ToString(CultureInfo.InvariantCulture)} characters.\n";
    }
}

/// <summary>
/// One turn of a product's idea chat (ADR-064), run by `factory ui` and never by the model, as the issue chat's
/// (<see cref="ChatTurn"/>): the brakes (<see cref="ChatBudget"/>, with no ticket), the product's issues read
/// fresh, the injection gate when they changed since it last let them through, the read-only worktree at main,
/// then one `pi -p` run with read-only tools streamed to <see cref="ChatLive"/>. The reply and its draft, checked,
/// go into the conversation's file; the run is an event (issue 0) with its model and cost. A turn opens nothing:
/// only Daniel's Accept or Plan it does. The caller holds the product's draft lock.
/// </summary>
public sealed class IdeaChatTurn(ChatRole role, ProductRegistration product, IIdeaChatWorld world, IAgentRunner runner, ChatStore store, EventLog events,
    SchemaValidator schemas, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private string Repo => product.MainRepo;

    public async Task<ChatMessage> RunAsync(string message, ChatLive live, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(live);
        var chat = store.Load(Repo, IdeaChat.Conversation);
        var history = chat.Messages.ToList();
        chat.Messages.Add(new ChatMessage { From = ChatMessage.Daniel, Ts = _clock.GetUtcNow(), Text = message.Trim() });
        store.Save(chat);

        ChatMessage reply;
        try
        {
            reply = await AnswerAsync(message, history, chat, live, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonException or FormatException or KeyNotFoundException
            or System.ComponentModel.Win32Exception)
        {
            reply = Error("the turn stopped: " + ChatTurn.Cut(SecretMasker.Mask(ex.Message)));
        }
        catch (OperationCanceledException)
        {
            reply = Error("the turn was stopped before it answered");
            Save(reply);
            live.Finish(reply);
            throw;
        }

        Save(reply);
        live.Finish(reply);
        return reply;
    }

    private async Task<ChatMessage> AnswerAsync(string message, List<ChatMessage> history, ChatConversation chat, ChatLive live, CancellationToken cancellationToken)
    {
        if (ChatBudget.Refusal(new Notify.EventReader(events.Path).All(), role.Budgets, Repo, null, _clock.GetUtcNow()) is { } refused)
        {
            Record(IssueChat.Refused, TransitionRules.SystemActor, error: refused);
            return Error($"no model ran: {refused}");
        }

        live.Phase("reading the product's issues");
        var setup = await world.ReadAsync(cancellationToken);

        // ADR-024: Jev reads what the model would read before it runs; asked again only when that changed
        var hash = ChatContext.Hash(setup.Inputs);
        if (chat.Gate is not { } gate || gate.InputsHash != hash || gate.Outcome != nameof(GateOutcome.Clean))
        {
            live.Phase("the injection gate reads the issues");
            var verdict = await world.GateAsync(setup.Inputs, cancellationToken);
            Record(IssueChat.GatePrefix + verdict.Outcome.ToString().ToLowerInvariant(), TransitionRules.SystemActor,
                error: verdict.Model is null ? verdict.Reason : $"{verdict.Reason} [{verdict.Model}]");
            Update(c => c with { Gate = new ChatGate(hash, verdict.Outcome.ToString(), ChatTurn.Cut(verdict.Reason)) });
            switch (verdict.Outcome)
            {
                case GateOutcome.Unavailable:
                    return Error($"the injection gate couldn't ask Jev ({ChatTurn.Cut(verdict.Reason)}), so no model read the issues; try again");
                case GateOutcome.Suspected:
                    return Error($"the injection gate suspects text in the product's issues tries to instruct the agents ({ChatTurn.Cut(verdict.Reason)}), "
                        + "so no model read them. Look at the issues' titles yourself; nothing was opened.");
                default:
                    break;
            }
        }

        live.Phase("preparing a read-only checkout");
        var (worktree, sha, of) = await world.CheckoutAsync(cancellationToken);
        Update(c => c with { WorktreeSha = sha, WorktreeOf = of });

        var prompt = ChatPrompt.Build(role.Prompt, role.Schema, IdeaChatContext.Facts(product, of, setup.Issues.Count), setup.Inputs, history, message,
            block: IdeaChat.Block);
        var (pi, error, took) = await ChatTurn.RunPiAsync(role, runner, prompt, worktree, live, cancellationToken);
        Record(error is null ? IssueChat.Replied : IssueChat.Failed, IdeaChat.Role, error: error, pi: pi, duration: took);
        if (error is not null)
        {
            return Error(error, pi);
        }

        var (text, block) = ChatReply.Split(SecretMasker.Mask(pi!.Text), IdeaChat.Marker);
        IdeaDraft? draft = null;
        string? draftError = null;
        if (block is not null)
        {
            (draft, draftError) = IdeaDraft.Check(block, schemas, setup.Issues, StageEvent.NewId());
        }

        return new ChatMessage
        {
            From = ChatMessage.Agent,
            Ts = _clock.GetUtcNow(),
            Text = text,
            Draft = draft,
            Error = draftError is null ? null : "its draft was left out: " + draftError,
            CostUsd = pi.CostUsd,
            Model = role.Model,
        };
    }

    private ChatMessage Error(string error, PiOutput? pi = null) => new()
    {
        From = ChatMessage.Agent,
        Ts = _clock.GetUtcNow(),
        Error = error,
        CostUsd = pi?.CostUsd,
    };

    private void Save(ChatMessage reply) =>
        Update(c =>
        {
            c.Messages.Add(reply);
            return c;
        });

    private void Update(Func<ChatConversation, ChatConversation> change) => store.Save(change(store.Load(Repo, IdeaChat.Conversation)));

    private void Record(string outcome, string actor, string? error = null, PiOutput? pi = null, TimeSpan? duration = null) =>
        events.Append(new StageEvent
        {
            Ts = _clock.GetUtcNow(),
            Repo = Repo,
            Issue = IdeaChat.Conversation,
            Stage = IdeaChat.Role,
            Actor = actor,
            Family = actor == IdeaChat.Role ? role.Provider.Provider : null,
            Model = actor == IdeaChat.Role ? role.Model : null,
            Outcome = outcome,
            TokensIn = pi?.InputTokens,
            TokensOut = pi?.OutputTokens,
            Load = pi?.Load,
            CostUsd = pi?.CostUsd,
            DurationMs = duration is { } d ? (long)d.TotalMilliseconds : null,
            Error = error is null ? null : ChatTurn.Cut(SecretMasker.Mask(error)),
        });
}

/// <summary>
/// What Daniel does with a draft (ADR-064). Accept opens it in status:planned with source:human and its
/// type, so the scheduler takes it to the refiner within the WIP limit, past the idea planner; Plan it opens
/// it in status:idea for ADR-061's planner and critic. Both act on the conversation's current draft only,
/// chosen by its id, and open the server's text, never the page's.
/// </summary>
public static class IdeaDraftDecision
{
    /// <summary>The conversation's current draft, if it is the one with this id and this action fits it; otherwise why not.</summary>
    public static (IdeaDraft? Draft, string? Refusal) Find(ChatConversation chat, string id, bool accept)
    {
        ArgumentNullException.ThrowIfNull(chat);
        if (chat.CurrentDraft is not { } draft || draft.Id != id)
        {
            return (null, chat.Messages.Any(m => m.Draft?.Id == id && m.Applied is not null)
                ? "this draft was already opened"
                : "this isn't the conversation's current draft: a newer answer replaced it, or there is none");
        }

        return accept && !draft.OneTicket
            ? (null, "the agent sized this draft as several tickets: plan it, or talk it down to one ticket first")
            : (draft, null);
    }

    /// <summary>Opens the accepted draft as one ticket in status:planned; returns the issue's URL.</summary>
    public static Task<string> AcceptAsync(IGh gh, EventLog events, ProductRegistration product, IdeaDraft draft, TimeProvider? clock = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return IdeaPlan.OpenIssueAsync(gh, events, product, draft.Title, draft.AcceptedBody(), IdeaChat.AcceptedStatus, ["type:" + draft.Type],
            "drafted in the panel's idea chat and accepted", clock, cancellationToken);
    }

    /// <summary>Opens the draft as an idea for the planner (ADR-061); returns the issue's URL.</summary>
    public static Task<string> PlanAsync(IGh gh, EventLog events, ProductRegistration product, IdeaDraft draft, TimeProvider? clock = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return IdeaPlan.OpenAsync(gh, events, product, draft.Title, draft.Description(), "drafted in the panel's idea chat", clock, cancellationToken);
    }

    /// <summary>Records on the draft's message what Daniel did with it.</summary>
    public static ChatConversation Mark(ChatConversation chat, string id, ChatApplied applied)
    {
        ArgumentNullException.ThrowIfNull(chat);
        var i = chat.Messages.FindLastIndex(m => m.Draft?.Id == id);
        if (i < 0)
        {
            throw new InvalidOperationException("no message carries that draft");
        }

        chat.Messages[i] = chat.Messages[i] with { Applied = applied };
        return chat;
    }
}

/// <summary>
/// The idea chat's world on the VPS (ADR-064): the product's issues read from GitHub as the factory, Jev's gate,
/// and the chat's read-only worktree at main in the product's sandbox, <c>~/work/&lt;repo&gt;-idea-chat</c>,
/// rebuilt for every turn, never a stage's.
/// </summary>
public sealed class GitHubIdeaChatWorld(ProductRegistration product, IGh gh, InjectionGate gate, ISandbox sandbox) : IIdeaChatWorld
{
    public async Task<IdeaChatSetup> ReadAsync(CancellationToken cancellationToken)
    {
        var repo = product.MainRepo;
        var open = await ListAsync("open", IdeaChatContext.OpenShown, cancellationToken);
        var closed = await ListAsync("closed", IdeaChatContext.ClosedShown, cancellationToken);
        return IdeaChatContext.Setup(repo, open, closed);
    }

    public Task<GateVerdict> GateAsync(IReadOnlyList<StageInput> inputs, CancellationToken cancellationToken) => gate.CheckAsync(inputs, cancellationToken);

    public async Task<(string Worktree, string Sha, string Of)> CheckoutAsync(CancellationToken cancellationToken)
    {
        var w = Workspace.For(product, IdeaChat.Conversation, "idea chat") with { Worktree = IdeaChat.Worktree(product) };
        var main = await new MainCheckoutWorkspace(sandbox).PrepareAsync(product, w, cancellationToken);
        return (w.Worktree, main, $"main {main[..12]}");
    }

    private async Task<string> ListAsync(string state, int limit, CancellationToken cancellationToken)
    {
        var repo = product.MainRepo;
        var result = await gh.RunAsync(repo,
            ["issue", "list", "--repo", repo, "--state", state, "--limit", limit.ToString(CultureInfo.InvariantCulture), "--json", "number,title,labels"], null, cancellationToken);
        return result.ExitCode == 0
            ? result.Stdout
            : throw new InvalidOperationException($"gh issue list failed: {SecretMasker.Mask(result.Stderr.Trim())}");
    }
}
