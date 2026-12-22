using System.Text.Json;
using Factory.Core.Attention;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Factory.Core.Ui;

namespace Factory.Core.Chat;

/// <summary>Everything an inbox chat turn reads, assembled by the executor (ADR-080): the waits as GitHub has them now, and their inputs.</summary>
public sealed record InboxSetup(IReadOnlyList<InboxWait> Waits, IReadOnlyList<StageInput> Inputs);

/// <summary>What an inbox chat turn needs from the world outside it: GitHub and the event log, and Jev.</summary>
public interface IInboxWorld
{
    /// <summary>Every wait on the page now, each issue read again from GitHub, with its inputs and the commands it takes.</summary>
    Task<InboxSetup> ReadAsync(CancellationToken cancellationToken);

    /// <summary>The injection gate on the inputs (ADR-024).</summary>
    Task<GateVerdict> GateAsync(IReadOnlyList<StageInput> inputs, CancellationToken cancellationToken);
}

/// <summary>
/// The inbox chat's world on the VPS (ADR-080): the page's waits, each issue read again from GitHub as the factory
/// with who of its authors has write access (ADR-027), the commands it takes from its status now, its escalation's
/// origin and its plan record (as the issue chat decides them, <see cref="ChatCommands"/>), and Jev's gate.
/// </summary>
public sealed class GitHubInboxWorld(IReadOnlyList<ProductRegistration> products, IGh gh, string factoryLogin, TransitionRules rules, EventLog events, PlanStore plans,
    InjectionGate gate, Func<IReadOnlyList<InboxWait>> waits) : IInboxWorld
{
    public async Task<InboxSetup> ReadAsync(CancellationToken cancellationToken)
    {
        var reader = new EventReader(events.Path);
        var stage = new IssueStage(rules, new LoopsConfig(), gh, events, factoryLogin: factoryLogin);
        var now = new List<InboxWait>();
        var inputs = new List<StageInput>();
        foreach (var w in waits())
        {
            if (!products.Any(p => p.MainRepo == w.Repo))
            {
                continue;
            }

            var snapshot = await stage.ReadAsync(w.Repo, w.Issue, cancellationToken);
            var writers = await RepoWriters.AmongAsync(gh, w.Repo, [snapshot.Author, .. snapshot.Comments.Select(c => c.Author)], cancellationToken);
            var allowed = w.Kind is "plan" or "escalation"
                ? ChatCommands.Allowed(rules, snapshot.Open ? snapshot.Statuses : [], reader.OriginOf(w.Repo, w.Issue), plans.Load(w.Repo, w.Issue))
                : [];
            var fresh = w with { Allowed = allowed };
            now.Add(fresh);
            inputs.AddRange(InboxWaits.ChatInputs(fresh, snapshot, writers));
        }

        return new InboxSetup(now, inputs);
    }

    public Task<GateVerdict> GateAsync(IReadOnlyList<StageInput> inputs, CancellationToken cancellationToken) => gate.CheckAsync(inputs, cancellationToken);
}

/// <summary>
/// One turn of the inbox chat (ADR-080), run by `factory ui` and never by the model, like an issue chat's turn
/// (<see cref="ChatTurn"/>): the brakes (<see cref="ChatBudget"/>, the chats' daily limit included), the waits read
/// fresh with their inputs, the injection gate when the inputs changed since it last let them through, then one
/// `pi -p` run without tools, streamed to <see cref="ChatLive"/>. The reply and its decisions, each checked, go into
/// the inbox's file; the run is an event of the whole factory with its model and cost. A turn moves nothing.
/// The caller holds the inbox's lock.
/// </summary>
public sealed class InboxTurn(ChatRole role, IInboxWorld world, IAgentRunner runner, ChatStore store, EventLog events, SchemaValidator schemas, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<ChatMessage> RunAsync(string message, ChatLive live, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(live);
        var chat = Load();
        var history = chat.Messages.ToList();
        chat.Messages.Add(new ChatMessage { From = ChatMessage.Daniel, Ts = _clock.GetUtcNow(), Text = message.Trim() });
        store.Save(chat);

        ChatMessage reply;
        try
        {
            reply = await AnswerAsync(message, history, chat, live, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonException or FormatException or System.ComponentModel.Win32Exception)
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

    /// <summary>The inbox chat's file: one for the whole factory.</summary>
    public ChatConversation Load() => store.Load(Inbox.ChatName, 0);

    private async Task<ChatMessage> AnswerAsync(string message, List<ChatMessage> history, ChatConversation chat, ChatLive live, CancellationToken cancellationToken)
    {
        if (ChatBudget.Refusal(new EventReader(events.Path).All(), role.Budgets, Dashboard.FactoryWide, null, _clock.GetUtcNow()) is { } refused)
        {
            Record(IssueChat.Refused, TransitionRules.SystemActor, error: refused);
            return Error($"no model ran: {refused}");
        }

        live.Phase("reading the waits");
        var setup = await world.ReadAsync(cancellationToken);

        var hash = ChatContext.Hash(setup.Inputs);
        if (chat.Gate is not { } gate || gate.InputsHash != hash || gate.Outcome != nameof(GateOutcome.Clean))
        {
            live.Phase("the injection gate reads the inputs");
            var verdict = await world.GateAsync(setup.Inputs, cancellationToken);
            Record(IssueChat.GatePrefix + verdict.Outcome.ToString().ToLowerInvariant(), TransitionRules.SystemActor,
                error: verdict.Model is null ? verdict.Reason : $"{verdict.Reason} [{verdict.Model}]");
            store.Save(Load() with { Gate = new ChatGate(hash, verdict.Outcome.ToString(), ChatTurn.Cut(verdict.Reason)) });
            switch (verdict.Outcome)
            {
                case GateOutcome.Unavailable:
                    return Error($"the injection gate couldn't ask Jev ({ChatTurn.Cut(verdict.Reason)}), so no model read the waits; try again");
                case GateOutcome.Suspected:
                    return Error($"the injection gate suspects text in a waiting issue tries to instruct the agents ({ChatTurn.Cut(verdict.Reason)}), "
                        + "so no model read them. Open the issues one by one (Talk it through); nothing moved.");
                default:
                    break;
            }
        }

        var prompt = ChatPrompt.Build(role.Prompt, role.Schema, InboxWaits.Facts(setup.Waits), setup.Inputs, history, message, block: "decisions");
        var (pi, error, took) = await ChatTurn.RunPiAsync(role, runner, prompt, null, live, cancellationToken);
        Record(error is null ? IssueChat.Replied : IssueChat.Failed, Inbox.ChatRole, error: error, pi: pi, duration: took);
        if (error is not null)
        {
            return Error(error, pi);
        }

        var (text, block) = ChatReply.Split(SecretMasker.Mask(pi!.Text), Inbox.DecisionsMarker);
        IReadOnlyList<InboxProposal>? decisions = null;
        string? leftOut = null;
        if (block is not null)
        {
            var (kept, dropped) = InboxReply.Check(block, setup.Waits, schemas, StageEvent.NewId);
            decisions = kept.Count == 0 ? null : kept;
            leftOut = dropped.Count == 0 ? null : $"{dropped.Count} decision(s) left out: " + string.Join("; ", dropped);
        }

        return new ChatMessage
        {
            From = ChatMessage.Agent,
            Ts = _clock.GetUtcNow(),
            Text = text,
            Decisions = decisions,
            Error = leftOut is null ? null : ChatTurn.Cut(leftOut),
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

    private void Save(ChatMessage reply)
    {
        var chat = Load();
        chat.Messages.Add(reply);
        store.Save(chat);
    }

    private void Record(string outcome, string actor, string? error = null, PiOutput? pi = null, TimeSpan? duration = null) =>
        events.Append(new StageEvent
        {
            Ts = _clock.GetUtcNow(),
            Repo = Dashboard.FactoryWide,
            Issue = 0,
            Stage = Inbox.ChatRole,
            Actor = actor,
            Family = actor == Inbox.ChatRole ? role.Provider.Provider : null,
            Model = actor == Inbox.ChatRole ? role.Model : null,
            Outcome = outcome,
            TokensIn = pi?.InputTokens,
            TokensOut = pi?.OutputTokens,
            Load = pi?.Load,
            CostUsd = pi?.CostUsd,
            DurationMs = duration is { } d ? (long)d.TotalMilliseconds : null,
            Error = error is null ? null : ChatTurn.Cut(SecretMasker.Mask(error)),
        });
}
