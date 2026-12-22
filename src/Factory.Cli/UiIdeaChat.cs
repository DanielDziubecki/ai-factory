using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Factory.Core.Attention;
using Factory.Core.Chat;
using Factory.Core.GitHub;
using Factory.Core.Stages;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Factory.Cli;

/// <summary>
/// `factory ui`'s Draft with AI (ADR-064): shape a new idea with an agent that knows the product, then open
/// the agreed draft as one ticket in status:planned (Accept), as an idea for the planner (Plan it), or
/// nothing (Discard). One conversation per product, in a file under the state dir, so a reload or a phone
/// continues it. The routes sit behind the page's guards (Host, Origin, the page's token on every POST;
/// ADR-043, ADR-049). A turn runs in the background (<see cref="ChatSessions"/>, one per product) and the
/// page follows it over server-sent events, as the issue chat's (<see cref="UiChat"/>).
/// </summary>
internal sealed class UiIdeaChat
{
    private const int MessageMax = 4000;
    private const int Key = IdeaChat.Conversation;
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
    private readonly ModelsConfig _models;
    private readonly BudgetsConfig _budgets;
    private readonly SchemaValidator _schemas;
    private readonly ChatStore _store = new(FactoryState.DraftsPath());
    private readonly ChatSessions _sessions;
    private readonly HttpClient _http;
    private readonly Action _refresh;
    private readonly CancellationToken _stopping;

    public UiIdeaChat(FactoryPaths paths, ProductRegistration product, IGitHubTokenSource tokens, HttpClient http, Action refresh, CancellationToken stopping)
    {
        _paths = paths;
        _product = product;
        _gh = new GhCli(tokens);
        _models = ModelsConfig.Load(Path.Combine(paths.Config, "models.yml"));
        _budgets = BudgetsConfig.Load(Path.Combine(paths.Config, "budgets.yml"));
        _schemas = new SchemaValidator(paths.Schemas);
        _sessions = new ChatSessions(FactoryState.DraftLocksPath(), product.MainRepo, IdeaChat.Marker);
        _http = http;
        _refresh = refresh;
        _stopping = stopping;
        _ = _models.Resolve(IdeaChat.Role);   // a config without the role fails at start, not at the first message
    }

    private string Prefix => UiCommand.ProductPrefix(_product.Name) + "/draft";

    private string Repo => _product.MainRepo;

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapGet(Prefix, () => Results.Content(JsonSerializer.Serialize(View(), Json), "application/json"));
        app.MapGet(Prefix + "/stream", StreamAsync);
        // a second parameter keeps these route handlers, whose IResult is written (a lone HttpContext makes a RequestDelegate)
        app.MapPost(Prefix, (HttpContext context, CancellationToken _) => SendAsync(context));
        app.MapPost(Prefix + "/accept", (HttpContext context, CancellationToken _) => OpenAsync(context, accept: true));
        app.MapPost(Prefix + "/plan", (HttpContext context, CancellationToken _) => OpenAsync(context, accept: false));
        app.MapPost(Prefix + "/discard", () =>
        {
            using var held = _sessions.Hold(Key);
            if (held is null)
            {
                return Results.Conflict(new { error = "a draft turn runs for this product" });
            }

            _store.Archive(Repo, Key, DateTimeOffset.UtcNow);
            return Results.Ok(new { done = "discarded" });
        });
    }

    private object View()
    {
        var chat = _store.Load(Repo, Key);
        var draft = chat.CurrentDraft;
        return new
        {
            product = _product.Name,
            repo = Repo,
            running = _sessions.Running(Key),
            worktree = chat.WorktreeOf,
            messages = chat.Messages.Select(m => new
            {
                from = m.From,
                ts = m.Ts,
                text = m.Text,
                error = m.Error,
                cost_usd = m.CostUsd,
                drafted = m.Draft is not null,
            }),
            draft = draft is null ? null : new
            {
                id = draft.Id,
                title = draft.Title,
                type = draft.Type,
                size = draft.Size,
                size_reason = draft.SizeReason,
                one_ticket = draft.OneTicket,
                open_questions = draft.OpenQuestions.Count,
                body = draft.Description(),
            },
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
                var live = _sessions.Live(Key);
                var (text, tool, phase, done) = live?.Snapshot() ?? ("", null, "idle", true);
                var running = _sessions.Running(Key);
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
            // the page closed; the turn goes on and lands in the conversation's file
        }
    }

    private async Task<IResult> SendAsync(HttpContext context)
    {
        var message = (await UiChat.Body(context))?.GetValueOrDefault("message")?.Trim() ?? "";
        if (message.Length is 0 or > MessageMax)
        {
            return Results.BadRequest(new { error = $"a message is 1–{MessageMax.ToString(CultureInfo.InvariantCulture)} characters" });
        }

        if (FactoryState.OpenRouterKey() is not { } key)
        {
            return Results.Problem($"the chat needs the injection gate's OpenRouter key in {FactoryState.OpenRouterEnvPath()} (ADR-024)", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var refused = _sessions.TryStart(Key, live => TurnAsync(message, key, live));
        return refused is null ? Results.Accepted(value: new { started = true }) : Results.Conflict(new { error = refused.Replace("issue", "product's draft", StringComparison.Ordinal) });
    }

    private async Task TurnAsync(string message, string openRouterKey, ChatLive live)
    {
        var (role, provider, model) = _models.Resolve(IdeaChat.Role);
        var attention = AttentionConfig.Load(Path.Combine(_paths.Config, "attention.yml"));
        var events = new EventLog(FactoryState.EventsPath()).For(EventLog.NewJobId(), EventLog.ByUi);
        var world = new GitHubIdeaChatWorld(_product, _gh, new InjectionGate(new OpenRouterJev(_http, attention, openRouterKey), attention), new IncusSandbox());
        var chatRole = new ChatRole(_product.Sandbox, _models.Harness, provider, model, role.Tools is { } set ? _models.Tools[set] : [], _budgets.Timeout(role.Budget),
            await File.ReadAllTextAsync(Path.Combine(_paths.Prompts, role.Prompt), _stopping), _schemas.Text(role.Schema!), _budgets, role.Thinking);
        try
        {
            await new IdeaChatTurn(chatRole, _product, world, new IncusAgentRunner(), _store, events, _schemas).RunAsync(message, live, _stopping);
        }
        catch (OperationCanceledException)
        {
            // the server stops; the turn recorded that it was cut off
        }
    }

    /// <summary>Accept (status:planned) or Plan it (status:idea): the current draft, by its id, opened as the server keeps it.</summary>
    private async Task<IResult> OpenAsync(HttpContext context, bool accept)
    {
        var id = (await UiChat.Body(context))?.GetValueOrDefault("draft") ?? "";
        using var held = _sessions.Hold(Key);
        if (held is null)
        {
            return Results.Conflict(new { error = "a draft turn runs for this product; decide when it answered" });
        }

        var chat = _store.Load(Repo, Key);
        var (draft, refusal) = IdeaDraftDecision.Find(chat, id, accept);
        if (draft is null)
        {
            return Results.Conflict(new { error = refusal });
        }

        var events = new EventLog(FactoryState.EventsPath()).For(EventLog.NewJobId(), EventLog.ByUi);
        string url;
        try
        {
            url = accept
                ? await IdeaDraftDecision.AcceptAsync(_gh, events, _product, draft, cancellationToken: context.RequestAborted)
                : await IdeaDraftDecision.PlanAsync(_gh, events, _product, draft, cancellationToken: context.RequestAborted);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Json(new { error = "not opened: " + SecretMasker.Mask(ex.Message) }, statusCode: StatusCodes.Status502BadGateway);
        }

        var now = DateTimeOffset.UtcNow;
        var to = accept ? IdeaChat.AcceptedStatus : Factory.Core.Plans.IdeaPlan.IdeaStatus;
        _store.Save(IdeaDraftDecision.Mark(_store.Load(Repo, Key), draft.Id, new ChatApplied(now, accept ? IdeaChat.Accepted : IdeaChat.Planned, null, to, url)));
        _store.Archive(Repo, Key, now);
        _refresh();
        // the scheduler or the idea planner starts now, not at the next cron tick; the tick's lock keeps it to one
        var self = TickWaker.Self(Environment.ProcessPath ?? "dotnet", typeof(UiIdeaChat).Assembly.Location);
        TickWaker.Wake(TickWaker.Command(self, _paths.Root, FactoryState.TickLogPath()), Console.Error);
        return Results.Ok(new { done = accept ? IdeaChat.Accepted : IdeaChat.Planned, url, to });
    }
}
