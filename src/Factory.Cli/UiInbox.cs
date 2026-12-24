using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Factory.Core.Attention;
using Factory.Core.Chat;
using Factory.Core.Commands;
using Factory.Core.GitHub;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Factory.Cli;

/// <summary>
/// `factory ui`'s inbox (ADR-080): the brief at the top of the page, and one chat about every wait across the
/// products that can propose several decisions, each applied on its own or all at once. The routes sit behind
/// the page's guards (Host, Origin, the page's token on every POST; ADR-043, ADR-049), like the issue chat's.
/// A turn runs in the background (<see cref="ChatSessions"/>, one for the whole inbox) and the page follows it
/// over server-sent events. Apply runs each decision through <see cref="PanelApply"/>, the issue chat's path:
/// <see cref="CommandHandler"/> by `human` from the panel under that issue's chat lock, then wakes the tick (ADR-041).
/// The models run in the first product's sandbox, without tools.
/// </summary>
internal sealed class UiInbox
{
    private const int MessageMax = 4000;
    private static readonly TimeSpan StreamEvery = TimeSpan.FromMilliseconds(300);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private readonly FactoryPaths _paths;
    private readonly IReadOnlyList<ProductRegistration> _products;
    private readonly GhCli _gh;
    private readonly string _login;
    private readonly TransitionRules _rules;
    private readonly ModelsConfig _models;
    private readonly BudgetsConfig _budgets;
    private readonly SchemaValidator _schemas;
    private readonly PlanStore _plans = new(FactoryState.PlansPath());
    private readonly ChatStore _store = new(FactoryState.ChatsPath());
    private readonly ChatSessions _sessions = new(FactoryState.ChatLocksPath(), Inbox.ChatName, Inbox.DecisionsMarker);
    private readonly InboxBriefStore _briefs = new(FactoryState.InboxBriefPath());
    private readonly HttpClient _http;
    private readonly Func<IReadOnlyList<InboxWait>> _waits;
    private readonly Action _refresh;
    private readonly CancellationToken _stopping;
    private readonly Lock _briefLock = new();
    private InboxBriefRecord? _brief;
    private Task? _writing;

    public UiInbox(FactoryPaths paths, IReadOnlyList<ProductRegistration> products, IGitHubTokenSource tokens, HttpClient http, Func<IReadOnlyList<InboxWait>> waits,
        Action refresh, CancellationToken stopping)
    {
        _paths = paths;
        _products = products;
        _gh = new GhCli(tokens);
        _login = tokens.Login;
        _rules = TransitionRules.Load(paths);
        _models = ModelsConfig.Load(Path.Combine(paths.Config, "models.yml"));
        _budgets = BudgetsConfig.Load(Path.Combine(paths.Config, "budgets.yml"));
        _schemas = new SchemaValidator(paths.Schemas);
        _http = http;
        _waits = waits;
        _refresh = refresh;
        _stopping = stopping;
        _brief = _briefs.Load();
        // a config without the inbox's roles fails at start, not at the first view
        _ = _models.Resolve(Inbox.BriefRole);
        _ = _models.Resolve(Inbox.ChatRole);
    }

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/inbox", () => Results.Content(JsonSerializer.Serialize(View(), Json), "application/json"));
        app.MapGet("/api/inbox/stream", StreamAsync);
        app.MapPost("/api/inbox", SendAsync);
        app.MapPost("/api/inbox/apply", ApplyAsync);
        app.MapPost("/api/inbox/apply-all", ApplyAllAsync);
        app.MapPost("/api/inbox/new", () =>
        {
            using var held = _sessions.Hold(0);
            if (held is null)
            {
                return Results.Conflict(new { error = "an inbox turn runs" });
            }

            _store.Archive(Inbox.ChatName, 0, DateTimeOffset.UtcNow);
            return Results.Ok(new { done = "new chat" });
        });
    }

    /// <summary>
    /// The brief for the page's waits now (ADR-080): the stored one when it was written for these waits, else the
    /// last one marked old while a new one is written in the background. Never waits for a model; one write at a time.
    /// </summary>
    public InboxBriefView? Brief(IReadOnlyList<InboxWait> waits)
    {
        var key = InboxWaits.Key(waits);
        var issues = InboxWaits.Issues(waits);
        lock (_briefLock)
        {
            var writing = _writing is { IsCompleted: false };
            var fresh = InboxBriefWriter.Fresh(_brief, key, DateTimeOffset.UtcNow, issues);
            if (!writing && !fresh)
            {
                _writing = Task.Run(() => WriteBriefAsync(waits));
                writing = true;
            }

            return InboxBriefView.Of(_brief, key, waits.Count, writing, current: fresh && _brief?.Error is null);
        }
    }

    private async Task WriteBriefAsync(IReadOnlyList<InboxWait> waits)
    {
        try
        {
            var events = new EventLog(FactoryState.EventsPath()).For(EventLog.NewJobId(), EventLog.ByUi);
            var key = FactoryState.OpenRouterKey();
            var attention = AttentionConfig.Load(Path.Combine(_paths.Config, "attention.yml"));
            Func<IReadOnlyList<StageInput>, CancellationToken, Task<GateVerdict>> gate = key is null
                ? (_, _) => Task.FromResult(new GateVerdict(GateOutcome.Unavailable, $"no OpenRouter key in {FactoryState.OpenRouterEnvPath()} (ADR-024)", null, null, null))
                : (inputs, ct) => new InjectionGate(new OpenRouterJev(_http, attention, key), attention).CheckAsync(inputs, ct);
            var record = await new InboxBriefWriter(await RoleAsync(Inbox.BriefRole), gate, new IncusAgentRunner(), _briefs, events, _schemas,
                    writers: (w, ct) => InboxWaits.WritersAsync(_gh, w, ct))
                .WriteAsync(waits, _stopping);
            lock (_briefLock)
            {
                _brief = record;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonException or FormatException or OperationCanceledException
            or System.ComponentModel.Win32Exception or HttpRequestException)
        {
            // the page keeps the last brief; the next view tries again after the retry pause
            lock (_briefLock)
            {
                _brief = new InboxBriefRecord { Key = InboxWaits.Key(waits), Issues = InboxWaits.Issues(waits), Ts = DateTimeOffset.UtcNow, Waits = waits.Count, Error = "the brief stopped: " + ChatTurnCut(ex.Message) };
            }
        }
    }

    private static string ChatTurnCut(string text) => Factory.Core.Ui.Dashboard.Clean(text, 300);

    private async Task<ChatRole> RoleAsync(string name)
    {
        var (role, provider, model) = _models.Resolve(name);
        return new ChatRole(_products[0].Sandbox, _models.Harness, provider, model, [], _budgets.Timeout(role.Budget),
            await File.ReadAllTextAsync(Path.Combine(_paths.Prompts, role.Prompt), _stopping), _schemas.Text(role.Schema!), _budgets, role.Thinking);
    }

    private object View()
    {
        var chat = _store.Load(Inbox.ChatName, 0);
        var open = InboxApply.Open(chat).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        return new
        {
            running = _sessions.Running(0),
            open = open.Count,
            messages = chat.Messages.Select(m => new
            {
                from = m.From,
                ts = m.Ts,
                text = m.Text,
                error = m.Error,
                cost_usd = m.CostUsd,
                decisions = m.Decisions?.Select(p => new
                {
                    id = p.Id,
                    product = p.Product,
                    issue = p.Issue,
                    command = p.Body,
                    reason = p.Reason,
                    open = open.Contains(p.Id),
                    applied = p.Applied,
                }),
            }),
        };
    }

    private async Task StreamAsync(HttpContext context)
    {
        context.Response.Headers.ContentType = "text/event-stream";
        var ct = context.RequestAborted;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var live = _sessions.Live(0);
                var (text, tool, phase, done) = live?.Snapshot() ?? ("", null, "idle", true);
                var running = _sessions.Running(0);
                await context.Response.WriteAsync("data: " + JsonSerializer.Serialize(new { text, tool, phase, done = done || !running }, Json) + "\n\n", ct);
                await context.Response.Body.FlushAsync(ct);
                if (done || !running)
                {
                    return;
                }

                await Task.Delay(StreamEvery, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // the page closed; the turn goes on and lands in the inbox's file
        }
    }

    private async Task<IResult> SendAsync(HttpContext context, CancellationToken _)
    {
        var message = (await UiChat.Body(context))?.GetValueOrDefault("message")?.Trim() ?? "";
        if (message.Length is 0 or > MessageMax)
        {
            return Results.BadRequest(new { error = $"a message is 1–{MessageMax.ToString(CultureInfo.InvariantCulture)} characters" });
        }

        if (FactoryState.OpenRouterKey() is not { } key)
        {
            return Results.Problem($"the inbox needs the injection gate's OpenRouter key in {FactoryState.OpenRouterEnvPath()} (ADR-024)", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var refused = _sessions.TryStart(0, live => TurnAsync(message, key, live));
        return refused is null ? Results.Accepted(value: new { started = true }) : Results.Conflict(new { error = refused });
    }

    private async Task TurnAsync(string message, string openRouterKey, ChatLive live)
    {
        var attention = AttentionConfig.Load(Path.Combine(_paths.Config, "attention.yml"));
        var events = new EventLog(FactoryState.EventsPath()).For(EventLog.NewJobId(), EventLog.ByUi);
        var world = new GitHubInboxWorld(_products, _gh, _login, _rules, events, _plans,
            new InjectionGate(new OpenRouterJev(_http, attention, openRouterKey), attention), _waits);
        try
        {
            await new InboxTurn(await RoleAsync(Inbox.ChatRole), world, new IncusAgentRunner(), _store, events, _schemas).RunAsync(message, live, _stopping);
        }
        catch (OperationCanceledException)
        {
            // the server stops; the turn recorded that it was cut off
        }
    }

    /// <summary>One decision through the issue chat's path (ADR-054): the handler as `human` from the panel, under the issue's chat lock.</summary>
    private Task<ChatApplied> ApplyOneAsync(InboxProposal p, CancellationToken cancellationToken)
    {
        if (_products.FirstOrDefault(x => x.Name == p.Product) is not { } product)
        {
            return Task.FromResult(new ChatApplied(DateTimeOffset.UtcNow, PanelApply.Refused, null, null, $"{p.Product} isn't a product this panel shows"));
        }

        var handler = new CommandHandler(_rules, new HashSet<string>(), new EventLog(FactoryState.EventsPath()).For(EventLog.NewJobId(), EventLog.ByUi), _gh, plans: _plans);
        return PanelApply.RunAsync(handler, FactoryState.ChatLocksPath(), product.MainRepo, p.Issue, p.Body, p.Reason, DateTimeOffset.UtcNow, cancellationToken);
    }

    private async Task<IResult> ApplyAsync(HttpContext context, CancellationToken _)
    {
        var id = (await UiChat.Body(context))?.GetValueOrDefault("decision") ?? "";
        using var held = _sessions.Hold(0);
        if (held is null)
        {
            return Results.Conflict(new { error = "an inbox turn runs; apply when it answered" });
        }

        var (proposal, refusal) = InboxApply.Find(_store.Load(Inbox.ChatName, 0), id);
        if (proposal is null)
        {
            return Results.Conflict(new { error = refusal });
        }

        var outcome = await ApplyOneAsync(proposal, context.RequestAborted);
        if (outcome.Status != PanelApply.Applied)
        {
            return Results.Conflict(new { error = outcome.Reason });
        }

        _store.Save(InboxApply.Mark(_store.Load(Inbox.ChatName, 0), proposal.Id, outcome));
        Applied();
        return Results.Ok(new { done = proposal.Body.Split(' ')[0], issue = proposal.Name, from = outcome.From, to = outcome.To, reason = outcome.Reason });
    }

    private async Task<IResult> ApplyAllAsync(HttpContext context, CancellationToken _)
    {
        using var held = _sessions.Hold(0);
        if (held is null)
        {
            return Results.Conflict(new { error = "an inbox turn runs; apply when it answered" });
        }

        var outcomes = await InboxApply.AllAsync(_store.Load(Inbox.ChatName, 0), ApplyOneAsync, context.RequestAborted);
        if (outcomes.Count == 0)
        {
            return Results.Conflict(new { error = "the chat has no open decisions" });
        }

        var chat = _store.Load(Inbox.ChatName, 0);
        foreach (var (p, outcome) in outcomes.Where(o => o.Outcome.Status == PanelApply.Applied))
        {
            chat = InboxApply.Mark(chat, p.Id, outcome);
        }

        _store.Save(chat);
        if (outcomes.Any(o => o.Outcome.Status == PanelApply.Applied))
        {
            Applied();
        }

        return Results.Ok(new
        {
            results = outcomes.Select(o => new { issue = o.Proposal.Name, command = o.Proposal.Body.Split(' ')[0], status = o.Outcome.Status, from = o.Outcome.From, to = o.Outcome.To, reason = o.Outcome.Reason }),
        });
    }

    /// <summary>After a moved label: the page reads GitHub again, and the tick wakes now (ADR-041); its lock keeps it to one.</summary>
    private void Applied()
    {
        _refresh();
        if (TickWaker.ShouldWake(applied: true, apply: true, noWake: false))
        {
            var self = TickWaker.Self(Environment.ProcessPath ?? "dotnet", typeof(UiInbox).Assembly.Location);
            TickWaker.Wake(TickWaker.Command(self, _paths.Root, FactoryState.TickLogPath()), Console.Error);
        }
    }
}
