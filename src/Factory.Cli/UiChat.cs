using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Factory.Core.Attention;
using Factory.Core.Chat;
using Factory.Core.Commands;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Factory.Core.Ui;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Factory.Cli;

/// <summary>
/// `factory ui`'s issue chat (ADR-054): talk an issue through with an agent, then apply the one command it
/// proposes. The routes sit behind the page's guards (Host, Origin, the page's token on every POST; ADR-043,
/// ADR-049). A turn runs in the background (<see cref="ChatSessions"/>, one per issue) and the page follows
/// it over server-sent events; the chat itself lives in a file, so a reload or another device continues it.
/// Apply runs the proposal through <see cref="CommandHandler"/> as a comment command would, by `human` from
/// the panel, then wakes the tick (ADR-041).
/// </summary>
internal sealed class UiChat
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
    private readonly ProductRegistration _product;
    private readonly GhCli _gh;
    private readonly string _login;
    private readonly TransitionRules _rules;
    private readonly ModelsConfig _models;
    private readonly BudgetsConfig _budgets;
    private readonly SchemaValidator _schemas;
    private readonly PlanStore _plans = new(FactoryState.PlansPath());
    private readonly ChatStore _store = new(FactoryState.ChatsPath());
    private readonly ChatSessions _sessions;
    private readonly HttpClient _http;
    private readonly Func<int, string?> _waitText;
    private readonly Action _refresh;
    private readonly CancellationToken _stopping;

    public UiChat(FactoryPaths paths, ProductRegistration product, IGitHubTokenSource tokens, HttpClient http, Func<int, string?> waitText, Action refresh, CancellationToken stopping)
    {
        _paths = paths;
        _product = product;
        _gh = new GhCli(tokens);
        _login = tokens.Login;
        _rules = TransitionRules.Load(paths);
        _models = ModelsConfig.Load(Path.Combine(paths.Config, "models.yml"));
        _budgets = BudgetsConfig.Load(Path.Combine(paths.Config, "budgets.yml"));
        _schemas = new SchemaValidator(paths.Schemas);
        _sessions = new ChatSessions(FactoryState.ChatLocksPath(), product.MainRepo);
        _http = http;
        _waitText = waitText;
        _refresh = refresh;
        _stopping = stopping;
        _ = _models.Resolve(IssueChat.Role);   // a config without the chat role fails at start, not at the first message
    }

    /// <summary>Where this product's chat routes live: one chat per product and issue (ADR-060).</summary>
    public string Prefix => UiCommand.ProductPrefix(_product.Name);

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapGet(Prefix + "/issues/{issue:int}/chat", (int issue) => Results.Content(JsonSerializer.Serialize(View(issue), Json), "application/json"));
        app.MapGet(Prefix + "/issues/{issue:int}/chat/stream", StreamAsync);
        app.MapPost(Prefix + "/issues/{issue:int}/chat", SendAsync);
        app.MapPost(Prefix + "/issues/{issue:int}/chat/apply", ApplyAsync);
        app.MapPost(Prefix + "/issues/{issue:int}/decide", DecideAsync);
        app.MapPost(Prefix + "/issues/{issue:int}/chat/new", (int issue) =>
        {
            using var held = _sessions.Hold(issue);
            if (held is null)
            {
                return Results.Conflict(new { error = "a chat turn runs on this issue" });
            }

            _store.Archive(_product.MainRepo, issue, DateTimeOffset.UtcNow);
            return Results.Ok(new { done = "new chat" });
        });
    }

    private object View(int issue)
    {
        var chat = _store.Load(_product.MainRepo, issue);
        var open = chat.OpenProposal;
        return new
        {
            issue,
            running = _sessions.Running(issue),
            worktree = chat.WorktreeOf,
            messages = chat.Messages.Select(m => new
            {
                from = m.From,
                ts = m.Ts,
                text = m.Text,
                error = m.Error,
                cost_usd = m.CostUsd,
                proposal = m.Proposal is { } p ? new { id = p.Id, command = p.Body, reason = p.Reason, open = open?.Id == p.Id } : null,
                applied = m.Applied,
            }),
        };
    }

    /// <summary>The running turn as server-sent events: what the agent said so far, the tool it uses, its phase; the last one says done.</summary>
    private async Task StreamAsync(int issue, HttpContext context)
    {
        context.Response.Headers.ContentType = "text/event-stream";
        var ct = context.RequestAborted;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var live = _sessions.Live(issue);
                var (text, tool, phase, done) = live?.Snapshot() ?? ("", null, "idle", true);
                var running = _sessions.Running(issue);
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
            // the page closed; the turn goes on and lands in the chat's file
        }
    }

    private async Task<IResult> SendAsync(int issue, HttpContext context)
    {
        var message = (await Body(context))?.GetValueOrDefault("message")?.Trim() ?? "";
        if (message.Length is 0 or > MessageMax)
        {
            return Results.BadRequest(new { error = $"a message is 1–{MessageMax.ToString(CultureInfo.InvariantCulture)} characters" });
        }

        if (FactoryState.OpenRouterKey() is not { } key)
        {
            return Results.Problem($"the chat needs the injection gate's OpenRouter key in {FactoryState.OpenRouterEnvPath()} (ADR-024)", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var refused = _sessions.TryStart(issue, live => TurnAsync(issue, message, key, live));
        return refused is null ? Results.Accepted(value: new { started = true }) : Results.Conflict(new { error = refused });
    }

    private async Task TurnAsync(int issue, string message, string openRouterKey, ChatLive live)
    {
        var (role, provider, model) = _models.Resolve(IssueChat.Role);
        var attention = AttentionConfig.Load(Path.Combine(_paths.Config, "attention.yml"));
        var events = new EventLog(FactoryState.EventsPath()).For(EventLog.NewJobId(), EventLog.ByUi);
        var world = new GitHubChatWorld(_product, _gh, _login, _rules, events, _plans,
            new InjectionGate(new OpenRouterJev(_http, attention, openRouterKey), attention), new IncusSandbox(), _waitText);
        var chatRole = new ChatRole(_product.Sandbox, _models.Harness, provider, model, role.Tools is { } set ? _models.Tools[set] : [], _budgets.Timeout(role.Budget),
            await File.ReadAllTextAsync(Path.Combine(_paths.Prompts, role.Prompt), _stopping), _schemas.Text(role.Schema!), _budgets, role.Thinking);
        try
        {
            await new ChatTurn(chatRole, world, new IncusAgentRunner(), _store, events, _schemas).RunAsync(_product.MainRepo, issue, message, live, _stopping);
        }
        catch (OperationCanceledException)
        {
            // the server stops; the turn recorded that it was cut off
        }
    }

    private async Task<IResult> ApplyAsync(int issue, HttpContext context)
    {
        var id = (await Body(context))?.GetValueOrDefault("proposal") ?? "";
        using var held = _sessions.Hold(issue);
        if (held is null)
        {
            return Results.Conflict(new { error = "a chat turn runs on this issue; apply when it answered" });
        }

        var chat = _store.Load(_product.MainRepo, issue);
        var (proposal, refusal) = ChatApply.Find(chat, id);
        if (proposal is null)
        {
            return Results.Conflict(new { error = refusal });
        }

        var (d, error) = await CommandAsync(issue, proposal.Body, proposal.Reason, context.RequestAborted);
        if (d is null)
        {
            return error!;
        }

        _store.Save(ChatApply.Mark(_store.Load(_product.MainRepo, issue), proposal.Id,
            new ChatApplied(DateTimeOffset.UtcNow, "applied", d.From, d.To, d.Reason)));
        return Moved(d);
    }

    /// <summary>
    /// A button on the wait itself (ADR-174): no chat and no model. The choice is looked up again in the events as they
    /// are now, under the issue's chat lock, so the command and its reason are the server's, never the page's.
    /// </summary>
    private async Task<IResult> DecideAsync(int issue, HttpContext context)
    {
        var body = await Body(context);
        using var held = _sessions.Hold(issue);
        if (held is null)
        {
            return Results.Conflict(new { error = "a chat turn runs on this issue; decide when it answered" });
        }

        var now = WaitDecision.Of(_rules, new EventReader(FactoryState.EventsPath()).All(), _product.MainRepo, issue, _plans.Load(_product.MainRepo, issue));
        var (choice, refusal) = WaitDecision.Find(now, body?.GetValueOrDefault("wait") ?? "", body?.GetValueOrDefault("command") ?? "");
        if (choice is null)
        {
            return Results.Conflict(new { error = refusal });
        }

        var (d, error) = await CommandAsync(issue, choice.Command, choice.Reason, context.RequestAborted);
        return d is null ? error! : Moved(d);
    }

    /// <summary>One command from the panel, applied; otherwise the refusal to send back, and nothing moved.</summary>
    private async Task<(CommandDecision? Decision, IResult? Error)> CommandAsync(int issue, string body, string reason, CancellationToken cancellationToken)
    {
        // the same code as a comment command (ADR-054): status, origin, transitions.yml, the event, then one comment
        var handler = new CommandHandler(_rules, new HashSet<string>(), new EventLog(FactoryState.EventsPath()).For(EventLog.NewJobId(), EventLog.ByUi), _gh, plans: _plans);
        try
        {
            var d = await PanelApply.DecideAsync(handler, _product.MainRepo, issue, body, reason, cancellationToken);
            return d.Status == CommandStatus.Applied ? (d, null) : (null, Results.Conflict(new { error = $"not applied: {d.Reason}" }));
        }
        catch (InvalidOperationException ex)
        {
            return (null, Results.Problem("not applied: " + SecretMasker.Mask(ex.Message), statusCode: StatusCodes.Status502BadGateway));
        }
    }

    /// <summary>After a command: the page reads GitHub again, and the tick wakes.</summary>
    private IResult Moved(CommandDecision d)
    {
        _refresh();
        // ADR-041: a moved label wakes the tick now; its lock keeps it to one
        if (TickWaker.ShouldWake(applied: true, apply: true, noWake: false))
        {
            var self = TickWaker.Self(Environment.ProcessPath ?? "dotnet", typeof(UiChat).Assembly.Location);
            TickWaker.Wake(TickWaker.Command(self, _paths.Root, FactoryState.TickLogPath()), Console.Error);
        }

        return Results.Ok(new { done = d.Command, from = d.From, to = d.To, reason = d.Reason });
    }

    internal static async Task<Dictionary<string, string>?> Body(HttpContext context)
    {
        try
        {
            return await context.Request.ReadFromJsonAsync<Dictionary<string, string>>(context.RequestAborted);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            return null;
        }
    }
}
