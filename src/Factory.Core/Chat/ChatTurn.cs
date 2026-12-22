using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Factory.Core.Attention;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Core.Chat;

/// <summary>What a chat turn needs from the world outside it: GitHub and the event log, Jev, and the sandbox's git.</summary>
public interface IChatWorld
{
    /// <summary>The issue now, with its inputs (<see cref="ChatContext.Inputs"/>) and the commands it takes.</summary>
    Task<ChatSetup> ReadAsync(int issue, CancellationToken cancellationToken);

    /// <summary>The injection gate on the inputs (ADR-024).</summary>
    Task<GateVerdict> GateAsync(IReadOnlyList<StageInput> inputs, CancellationToken cancellationToken);

    /// <summary>The chat's read-only worktree in the sandbox, at the PR's head when there is one, else at main: its path, commit and what it is.</summary>
    Task<(string Worktree, string Sha, string Of)> CheckoutAsync(int issue, string title, PullRequestSnapshot? pr, CancellationToken cancellationToken);
}

/// <summary>The issue_chat role, resolved from models.yml and budgets.yml, and its prompt and schema texts.</summary>
public sealed record ChatRole(string Sandbox, HarnessConfig Harness, ProviderConfig Provider, string Model, IReadOnlyList<string> Tools, TimeSpan Timeout,
    string Prompt, string Schema, BudgetsConfig Budgets, string? Thinking = null);

/// <summary>
/// A turn as it runs, for the page: what the agent has said so far (without the proposal block), the tool it
/// uses now, and the turn's phase; then the message it ended with. Fed by Pi's JSON lines as they come.
/// </summary>
public sealed class ChatLive(string marker = ChatReply.Marker)
{
    private readonly Lock _lock = new();
    private readonly StringBuilder _text = new();
    private string? _tool;
    private string _phase = "reading the issue";
    private ChatMessage? _result;
    private bool _afterTool;

    public bool Done { get { lock (_lock) { return _result is not null; } } }

    public ChatMessage? Result { get { lock (_lock) { return _result; } } }

    public (string Text, string? Tool, string Phase, bool Done) Snapshot()
    {
        lock (_lock)
        {
            return (ChatReply.Visible(_text.ToString(), marker), _tool, _phase, _result is not null);
        }
    }

    public void Phase(string phase)
    {
        lock (_lock)
        {
            _phase = phase;
        }
    }

    public void Finish(ChatMessage message)
    {
        lock (_lock)
        {
            _result = message;
            _tool = null;
            _phase = "done";
        }
    }

    /// <summary>One line of Pi's JSON output: text deltas add to the reply, a tool call says what it reads.</summary>
    public void Line(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return;
        }

        using (doc)
        {
            var e = doc.RootElement;
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("type", out var type))
            {
                return;
            }

            lock (_lock)
            {
                switch (type.GetString())
                {
                    case "message_update" when e.TryGetProperty("assistantMessageEvent", out var m) && m.ValueKind == JsonValueKind.Object
                        && m.TryGetProperty("type", out var t) && t.GetString() == "text_delta"
                        && m.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.String:
                        if (_afterTool && _text.Length > 0)
                        {
                            _text.Append("\n\n");
                        }

                        _afterTool = false;
                        _text.Append(d.GetString());
                        _phase = "answering";
                        break;
                    case "tool_execution_start":
                        _tool = Clean(Tool(e));
                        _afterTool = true;
                        _phase = "reading the code";
                        break;
                    default:
                        break;
                }
            }
        }
    }

    private static string Tool(JsonElement e)
    {
        var name = e.TryGetProperty("toolName", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : "tool";
        if (e.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "path", "file_path", "pattern" })
            {
                if (args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                {
                    return $"{name} {v.GetString()}";
                }
            }
        }

        return name ?? "tool";
    }

    private static string Clean(string text) => Ui.Dashboard.Clean(text, 160);
}

/// <summary>
/// One turn of an issue's chat (ADR-054), run by `factory ui` and never by the model: the brakes
/// (<see cref="ChatBudget"/>), the issue read fresh with its inputs, the injection gate when the inputs
/// changed since it last let them through, the read-only worktree, then one `pi -p` run in the sandbox
/// with read-only tools, streamed to <see cref="ChatLive"/>. The reply and its proposal, checked, go into
/// the chat's file; the run is an event with its model and cost, like a stage's. A turn moves no label and
/// posts nothing: only Daniel's Apply does. The caller holds the issue's chat lock.
/// </summary>
public sealed class ChatTurn(ChatRole role, IChatWorld world, IAgentRunner runner, ChatStore store, EventLog events, SchemaValidator schemas, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<ChatMessage> RunAsync(string repo, int issue, string message, ChatLive live, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(live);
        var chat = store.Load(repo, issue);
        var history = chat.Messages.ToList();
        chat.Messages.Add(new ChatMessage { From = ChatMessage.Daniel, Ts = _clock.GetUtcNow(), Text = message.Trim() });
        store.Save(chat);

        ChatMessage reply;
        try
        {
            reply = await AnswerAsync(repo, issue, message, history, chat, live, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonException or FormatException or System.ComponentModel.Win32Exception)
        {
            reply = Error("the turn stopped: " + Cut(SecretMasker.Mask(ex.Message)));
        }
        catch (OperationCanceledException)
        {
            reply = Error("the turn was stopped before it answered");
            Save(repo, issue, reply);
            live.Finish(reply);
            throw;
        }

        Save(repo, issue, reply);
        live.Finish(reply);
        return reply;
    }

    private async Task<ChatMessage> AnswerAsync(string repo, int issue, string message, List<ChatMessage> history, ChatConversation chat, ChatLive live,
        CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        if (ChatBudget.Refusal(new EventReader(events.Path).All(), role.Budgets, repo, issue, now) is { } refused)
        {
            Record(repo, issue, IssueChat.Refused, TransitionRules.SystemActor, error: refused);
            return Error($"no model ran: {refused}");
        }

        live.Phase("reading the issue");
        var setup = await world.ReadAsync(issue, cancellationToken);

        // ADR-024: Jev reads what the model would read before it runs; asked again only when that changed
        var hash = ChatContext.Hash(setup.Inputs);
        if (chat.Gate is not { } gate || gate.InputsHash != hash || gate.Outcome != nameof(GateOutcome.Clean))
        {
            live.Phase("the injection gate reads the inputs");
            var verdict = await world.GateAsync(setup.Inputs, cancellationToken);
            Record(repo, issue, IssueChat.GatePrefix + verdict.Outcome.ToString().ToLowerInvariant(), TransitionRules.SystemActor,
                error: verdict.Model is null ? verdict.Reason : $"{verdict.Reason} [{verdict.Model}]");
            Update(repo, issue, c => c with { Gate = new ChatGate(hash, verdict.Outcome.ToString(), Cut(verdict.Reason)) });
            switch (verdict.Outcome)
            {
                case GateOutcome.Unavailable:
                    return Error($"the injection gate couldn't ask Jev ({Cut(verdict.Reason)}), so no model read the issue; try again");
                case GateOutcome.Suspected:
                    return Error($"the injection gate suspects text in the issue, its PR or the factory's records tries to instruct the agents ({Cut(verdict.Reason)}), "
                        + "so no model read it. Read the issue yourself; nothing moved.");
                default:
                    break;
            }
        }

        live.Phase("preparing a read-only checkout");
        var (worktree, sha, of) = await world.CheckoutAsync(issue, setup.Title, setup.Pr, cancellationToken);
        Update(repo, issue, c => c with { WorktreeSha = sha, WorktreeOf = of });

        var prompt = ChatPrompt.Build(role.Prompt, role.Schema, ChatContext.Facts(repo, issue, setup, worktree, of), setup.Inputs, history, message);
        var (pi, error, took) = await RunPiAsync(role, runner, prompt, worktree, live, cancellationToken);
        Record(repo, issue, error is null ? IssueChat.Replied : IssueChat.Failed, IssueChat.Role, error: error, pi: pi, duration: took);
        if (error is not null)
        {
            return Error(error, pi);
        }

        var (text, block) = ChatReply.Split(SecretMasker.Mask(pi!.Text));
        ChatProposal? proposal = null;
        string? proposalError = null;
        if (block is not null)
        {
            (proposal, proposalError) = ChatReply.Check(block, setup.Allowed, schemas, StageEvent.NewId());
        }

        return new ChatMessage
        {
            From = ChatMessage.Agent,
            Ts = _clock.GetUtcNow(),
            Text = text,
            Proposal = proposal,
            Error = proposalError is null ? null : "its proposal was left out: " + proposalError,
            CostUsd = pi.CostUsd,
            Model = role.Model,
        };
    }

    /// <summary>
    /// One `pi -p` run of a chat role in its read-only worktree, streamed to <see cref="ChatLive"/>: Pi's output, or why
    /// it gave no answer in the factory's words (secrets masked), and how long it took. Shared by the issue chat and
    /// the idea chat (ADR-054, ADR-064).
    /// </summary>
    public static async Task<(PiOutput? Pi, string? Error, TimeSpan Took)> RunPiAsync(ChatRole role, IAgentRunner runner, string prompt, string? worktree,
        ChatLive live, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(live);
        var call = new AgentCall(role.Sandbox, PiArguments.For(role.Harness, role.Provider, role.Model, role.Tools, prompt, thinking: role.Thinking), role.Timeout, worktree, OnLine: live.Line);
        live.Phase("thinking");
        var watch = Stopwatch.StartNew();
        var result = await runner.RunAsync(call, cancellationToken);
        PiOutput? pi = null;
        string? error = result.TimedOut ? $"timed out after {role.Timeout.TotalMinutes.ToString(CultureInfo.InvariantCulture)} min (budgets.yml timeouts_minutes.chat)"
            : result.ExitCode != 0 ? $"pi exited {result.ExitCode.ToString(CultureInfo.InvariantCulture)}: {Cut(SecretMasker.Mask(result.Stderr.Trim()))}"
            : null;
        if (error is null)
        {
            try
            {
                pi = PiOutput.Parse(result.Stdout);
                error = pi.ProviderFailed ? $"pi's provider stopped with {pi.StopReason}: {Cut(SecretMasker.Mask(pi.ErrorMessage ?? "no error message"))}"
                    : pi.Text.Trim().Length == 0 ? "the agent gave no answer"
                    : null;
            }
            catch (FormatException ex)
            {
                error = ex.Message;
            }
        }

        return (pi, error, watch.Elapsed);
    }

    private ChatMessage Error(string error, PiOutput? pi = null) => new()
    {
        From = ChatMessage.Agent,
        Ts = _clock.GetUtcNow(),
        Error = error,
        CostUsd = pi?.CostUsd,
    };

    private void Save(string repo, int issue, ChatMessage reply) =>
        Update(repo, issue, c =>
        {
            c.Messages.Add(reply);
            return c;
        });

    private void Update(string repo, int issue, Func<ChatConversation, ChatConversation> change) => store.Save(change(store.Load(repo, issue)));

    private void Record(string repo, int issue, string outcome, string actor, string? error = null, PiOutput? pi = null, TimeSpan? duration = null) =>
        events.Append(new StageEvent
        {
            Ts = _clock.GetUtcNow(),
            Repo = repo,
            Issue = issue,
            Stage = IssueChat.Role,
            Actor = actor,
            Family = actor == IssueChat.Role ? role.Provider.Provider : null,
            Model = actor == IssueChat.Role ? role.Model : null,
            Outcome = outcome,
            TokensIn = pi?.InputTokens,
            TokensOut = pi?.OutputTokens,
            Load = pi?.Load,
            CostUsd = pi?.CostUsd,
            DurationMs = duration is { } d ? (long)d.TotalMilliseconds : null,
            Error = error is null ? null : Cut(SecretMasker.Mask(error)),
        });

    internal static string Cut(string text) => text.Length <= 500 ? text.Trim() : text[..500].Trim() + "…";
}
