using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Factory.Core.Attention;
using Factory.Core.Friction;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Factory.Core.Ui;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Factory.Cli;

/// <summary>
/// factory ui [--product NAME] [--port 7700] [--tailnet-host NAME] [--root DIR]
///
/// One local page to see and steer the factory (ADR-043): what waits for Daniel, a row per open
/// issue with why it waits, the agents at work, the tick's log and the events, and the factory's
/// health; and actions, each an event with actor `ui`: pause and resume the tick, pause and resume
/// one product (ADR-060), run an issue's stage now (past ADR-038's pause or a failed run), and stop a
/// running stage. Without --product it shows every registered product, each row marked with its
/// product, and the page filters by product; --product shows one. The tick does the work; the page
/// only leaves it files in the control directory and events (src/Factory.Core/Ui/FactoryControl).
/// Listens on 127.0.0.1 only, for an SSH tunnel or `tailscale serve` (ADR-049); refuses a Host that
/// isn't localhost on its port or the `--tailnet-host` name; an action needs the token the page got at start.
/// Reads GitHub with the factory's token every 30 seconds. Runs until Ctrl+C.
/// </summary>
public static class UiCommand
{
    public const int DefaultPort = 7700;
    private static readonly TimeSpan GitHubEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PushEvery = TimeSpan.FromSeconds(2);

    // an unchanged view isn't sent again, but at least this often, so the page's "ago" times move on
    private static readonly TimeSpan PushAnyway = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LockEvery = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan BriefEvery = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan BacklogEvery = TimeSpan.FromMinutes(10);
    private const int RunsShown = 8;
    private const int LogBytes = 256 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    /// <summary>Where one product's routes live: its pause, its issues' run and stop, its chats (ADR-060). Product names are [a-z0-9-] only.</summary>
    public static string ProductPrefix(string product) =>
        ProductRegistration.IsValidName(product) ? "/api/p/" + product : throw new ArgumentException($"not a product name: {product}", nameof(product));

    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var paths = FactoryPaths.Discover(root);
        IReadOnlyList<ProductRegistration> products = o.TryGetValue("product", out var only)
            ? [ProductRegistration.Load(paths, only)]
            : ProductRegistration.All(paths, error => Console.Error.WriteLine("ui: " + error));
        if (products.Count == 0)
        {
            throw new ArgumentException("no product is registered (products/README.md)");
        }

        var port = o.TryGetValue("port", out var p) ? int.Parse(p, NumberStyles.None, CultureInfo.InvariantCulture) : DefaultPort;
        if (port is < 1024 or > 65535)
        {
            throw new ArgumentException("--port must be 1024–65535");
        }

        // ADR-049: `tailscale serve` proxies https://<this name> on the tailnet to the loopback port
        var tailnetHost = o.TryGetValue("tailnet-host", out var t) ? UiGuard.TailnetHost(t) : null;
        // ADR-067: pushes about an issue open its chat here; without a tailnet name the phone can't reach the panel
        PanelLinks.WriteHost(FactoryState.PanelHostPath(), tailnetHost);

        var tokens = FactoryState.GitHub()
            ?? throw new InvalidOperationException($"the UI reads the issues with the factory's GitHub token in {FactoryState.GitHubEnvPath()} (bash scripts/setup-github.sh)");
        using var source = new Source(paths, products, new GhCli(tokens), tokens.Login);
        var csrf = UiGuard.NewToken();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));
        await using var app = builder.Build();

        app.Use(async (context, next) =>
        {
            // DNS rebinding: a page on another name that resolves to 127.0.0.1 sends its own Host
            if (!UiGuard.HostAllowed(context.Request.Host.Value, port, tailnetHost))
            {
                context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
                return;
            }

            var h = context.Response.Headers;
            h.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            h.XContentTypeOptions = "nosniff";
            h.XFrameOptions = "DENY";
            h["Referrer-Policy"] = "no-referrer";
            h.CacheControl = "no-store";
            if (HttpMethods.IsPost(context.Request.Method)
                && (!UiGuard.TokenMatches(csrf, context.Request.Headers[UiGuard.TokenHeader].ToString())
                    || !UiGuard.OriginAllowed(context.Request.Headers.Origin.ToString(), port, tailnetHost)))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await next(context);
        });

        app.MapGet("/", () => Results.Content(Asset("index.html").Replace("{{TOKEN}}", csrf, StringComparison.Ordinal), "text/html; charset=utf-8"));
        app.MapGet("/app.js", () => Results.Content(Asset("app.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/app.css", () => Results.Content(Asset("app.css"), "text/css; charset=utf-8"));
        app.MapGet("/api/state", async (CancellationToken ct) => Results.Content(Serialize(await source.ViewAsync(ct)), "application/json"));
        // ADR-083: how well the factory works, per product and for all of them, from the event log
        app.MapGet("/api/metrics", async (CancellationToken ct) => Results.Content(JsonSerializer.Serialize(await source.MetricsAsync(ct), Json), "application/json"));
        // ADR-115: the models the factory runs on, their use, and budgets.yml's limits against what is used
        app.MapGet("/api/models", () => Results.Content(JsonSerializer.Serialize(source.ModelsLimits(), Json), "application/json"));
        app.MapGet("/api/stream", async (HttpContext context) =>
        {
            context.Response.Headers.ContentType = "text/event-stream";
            var ct = context.RequestAborted;
            try
            {
                var push = new StreamPush(PushAnyway);
                while (!ct.IsCancellationRequested)
                {
                    var view = await source.ViewAsync(ct);
                    if (push.Due(Serialize(view with { Now = default }), DateTimeOffset.UtcNow))
                    {
                        await context.Response.WriteAsync("data: " + Serialize(view) + "\n\n", ct);
                        await context.Response.Body.FlushAsync(ct);
                    }

                    await Task.Delay(PushEvery, ct);
                }
            }
            catch (OperationCanceledException)
            {
                // the page closed
            }
        });

        // the whole factory (ADR-043): its event names no product
        app.MapPost("/api/pause", () => source.Act(Dashboard.FactoryWide, 0, "paused", c => c.Pause()));
        app.MapPost("/api/resume", () => source.Act(Dashboard.FactoryWide, 0, "resumed", c => c.Resume()));
        // ADR-082: Daniel resets the failure-rate breaker; it counts the runs after this event only
        app.MapPost("/api/breaker-reset", () => source.Act(Dashboard.FactoryWide, 0, Spend.BreakerReset, _ => { }));

        // ADR-054: talk an issue through with an agent, and apply the command it proposes
        using var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ai-factory-ui");
        foreach (var product in products)
        {
            var name = product.Name;
            var repo = product.MainRepo;
            var prefix = ProductPrefix(name);
            // one product (ADR-060): its pause, and its issues' run and stop
            app.MapPost(prefix + "/pause", () => source.Act(repo, 0, "product_paused", c => c.Pause(name)));
            app.MapPost(prefix + "/resume", () => source.Act(repo, 0, "product_resumed", c => c.Resume(name)));
            app.MapPost(prefix + "/issues/{issue:int}/run", async (int issue, CancellationToken ct) =>
                (await source.ViewAsync(ct)).Pipeline.Any(r => r.Product == name && r.Issue == issue && r.CanRun)
                    ? source.Act(repo, issue, Tick.RunRequested, _ => { })
                    : Results.Conflict(new { error = "no stage the tick runs leaves this issue's status, or one runs now" }));
            app.MapPost(prefix + "/issues/{issue:int}/stop", async (int issue, CancellationToken ct) =>
                (await source.ViewAsync(ct)).Pipeline.Any(r => r.Product == name && r.Issue == issue && r.CanStop)
                    ? source.Act(repo, issue, "stop_requested", c => c.RequestStop(name, issue))
                    : Results.Conflict(new { error = "no stage runs on this issue now" }));
            // ADR-061: a new idea Daniel typed, opened as an issue in the product's repo for the idea planner
            // a second parameter keeps it a route handler, whose IResult is written (a lone HttpContext makes it a RequestDelegate)
            app.MapPost(prefix + "/ideas", (HttpContext context, CancellationToken _) => source.IdeaAsync(product, context));
            new UiChat(paths, product, tokens, http, issue => source.WaitText(name, issue), source.Refresh, app.Lifetime.ApplicationStopping).Map(app);
            // ADR-064: draft a new idea with an agent, then open it for the refiner (Accept) or the planner (Plan it)
            new UiIdeaChat(paths, product, tokens, http, source.Refresh, app.Lifetime.ApplicationStopping).Map(app);
        }

        // ADR-080: the brief on what needs Daniel across the products, and one chat about every wait
        var inbox = new UiInbox(paths, products, tokens, http, source.InboxWaits, source.Refresh, app.Lifetime.ApplicationStopping);
        inbox.Map(app);
        source.Brief = inbox.Brief;

        Console.WriteLine($"factory ui for {string.Join(", ", products.Select(x => x.MainRepo))} on http://localhost:{port.ToString(CultureInfo.InvariantCulture)} (127.0.0.1 only; Ctrl+C stops it)");
        await app.StartAsync(cancellationToken);
        // the brief follows the waits with no page open too, so the daily summary sends a current one (ADR-080)
        _ = KeepReadingAsync(source, app.Lifetime.ApplicationStopping);
        await app.WaitForShutdownAsync(cancellationToken);
        return 0;
    }

    /// <summary>Builds the view every few minutes while no page asks for it: GitHub at most every 30 seconds, as for a page.</summary>
    private static async Task KeepReadingAsync(Source source, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await source.ViewAsync(stopping);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonException)
            {
                Console.Error.WriteLine("ui: " + SecretMasker.Mask(ex.Message));
            }

            try
            {
                await Task.Delay(BriefEvery, stopping);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static string Serialize(DashboardView view) => JsonSerializer.Serialize(view, Json);

    private static string Asset(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("ui/" + name)
            ?? throw new InvalidOperationException($"the UI's {name} is missing from the build");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>One product's GitHub, as last read: its open and recently closed issues, its open PRs.</summary>
    private sealed class ProductSource(ProductRegistration product)
    {
        public ProductRegistration Product { get; } = product;
        public IReadOnlyList<StatusIssue> Issues { get; set; } = [];
        public IReadOnlyList<OpenPr> Prs { get; set; } = [];
        public IReadOnlyList<StatusIssue> Closed { get; set; } = [];
        public DateTimeOffset? Read { get; set; }
        public string? Error { get; set; }

        /// <summary>Every issue, open and closed, with status and milestone, for the backlog's progress (ADR-111); read at most every 10 minutes.</summary>
        public IReadOnlyList<BacklogIssue>? Backlog { get; set; }
        public DateTimeOffset? BacklogRead { get; set; }
    }

    /// <summary>What the page shows, gathered: each product's GitHub at most every 30 seconds, the local files at every view.</summary>
    private sealed class Source(FactoryPaths paths, IReadOnlyList<ProductRegistration> products, GhCli gh, string factoryLogin) : IDisposable
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly SemaphoreSlim _backlogGate = new(1, 1);
        private readonly TransitionRules _rules = TransitionRules.Load(paths);
        private readonly ModelsConfig _models = ModelsConfig.Load(Path.Combine(paths.Config, "models.yml"));
        private readonly AutoMergeConfig _autoMerge = AttentionConfig.Load(Path.Combine(paths.Config, "attention.yml")).AutoMerge;
        private readonly DashboardLimits _limits = DashboardLimits.Parse(File.ReadAllText(Path.Combine(paths.Config, "budgets.yml")));
        private readonly string _frictionRepo = File.Exists(Path.Combine(paths.Config, "friction.yml")) ? FrictionConfig.Load(Path.Combine(paths.Config, "friction.yml")).Repo : "";
        private readonly FactoryControl _control = new(FactoryState.ControlPath());
        private readonly EventLog _events = new(FactoryState.EventsPath());
        private readonly Dictionary<string, (DateTime Written, long Length, LiveRun Run)> _runs = new(StringComparer.Ordinal);
        private readonly List<ProductSource> _products = [.. products.Select(p => new ProductSource(p))];
        private DateTimeOffset _lockAt = DateTimeOffset.MinValue;
        private bool _tickRunning;
        private Dictionary<string, IReadOnlySet<int>> _locked = [];
        private bool _refresh = true;
        private DashboardView? _last;
        private IReadOnlyList<Factory.Core.Chat.InboxWait> _inbox = [];
        private readonly PlanStore _plans = new(FactoryState.PlansPath());

        /// <summary>The brief for the inbox's waits (ADR-080), set by the inbox once it exists.</summary>
        public Func<IReadOnlyList<Factory.Core.Chat.InboxWait>, Factory.Core.Chat.InboxBriefView?>? Brief { get; set; }

        /// <summary>Every wait for Daniel across the products as the inbox reads them, from the last view (ADR-080).</summary>
        public IReadOnlyList<Factory.Core.Chat.InboxWait> InboxWaits() => _inbox;

        /// <summary>What the page says on why the issue waits: the wait's summary, else its row's reason (ADR-052), for the issue chat (ADR-054).</summary>
        public string? WaitText(string product, int issue) =>
            _last?.WaitsForYou.FirstOrDefault(w => w.Product == product && w.Issue == issue) is { } w ? (w.Summary.Length > 0 ? w.Summary : w.Why)
            : _last?.Pipeline.FirstOrDefault(r => r.Product == product && r.Issue == issue)?.Why;

        /// <summary>Reads GitHub again at the next view: after an Apply moved a label.</summary>
        public void Refresh() => _refresh = true;

        public void Dispose()
        {
            _gate.Dispose();
            _backlogGate.Dispose();
        }

        public async Task<DashboardView> ViewAsync(CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var p in _products.Where(p => _refresh || p.Read is null || now - p.Read > GitHubEvery))
                {
                    await ReadGitHubAsync(p, cancellationToken);
                    p.Read = now;
                }

                _refresh = false;
                if (now - _lockAt > LockEvery)
                {
                    // the lock is held while a tick runs; taking it for a moment is how to ask (as `factory status` does)
                    using (var probe = TickLock.TryAcquire(FactoryState.TickLockPath()))
                    {
                        _tickRunning = probe is null;
                    }

                    // ADR-119: the issues another process holds the lock of, as the tick counts busy slots
                    _locked = _products.ToDictionary(p => p.Product.Name,
                        p => (IReadOnlySet<int>)IssueLock.Held(FactoryState.IssueLocksPath(), p.Product.MainRepo, new HashSet<int>()).Intersect(p.Issues.Select(i => i.Number)).ToHashSet());

                    _lockAt = now;
                }

                var events = new EventReader(_events.Path).All();
                var running = _tickRunning ? _control.ReadRunning() : [];
                var runs = Runs();
                var log = FactoryState.TickLogPath();
                var logWritten = File.Exists(log) ? new DateTimeOffset(File.GetLastWriteTimeUtc(log), TimeSpan.Zero) : (DateTimeOffset?)null;
                var tail = Tail(log);
                var one = _products.Count == 1;
                var inputs = new List<DashboardInput>();
                foreach (var p in _products)
                {
                    var name = p.Product.Name;
                    var repo = p.Product.MainRepo;
                    // a stage the tick wrote without a product (before ADR-060) is the only product's
                    bool Mine(string of) => of == name || (of.Length == 0 && one);
                    var mine = running.Where(r => Mine(r.Product)).ToList();
                    var state = new TickState(mine.ToDictionary(r => r.Issue, r => r.Role), new Dictionary<int, string>(), _limits.TickParallel)
                    {
                        Now = now,
                        RetryAfter = _limits.RetryAfter,
                        Others = [.. running.Where(r => !Mine(r.Product)).Select(r => r.Role)],
                    };
                    // ADR-079, ADR-155: the panel's plan sees the same waits the tick's does
                    var plans = PlanDependencies.All(new PlanStore(FactoryState.PlansPath()), repo);
                    var open = p.Issues.Select(i => new OpenIssue(i.Number, i.Labels) { WaitsFor = i.WaitsFor, PlanDependsOn = plans.GetValueOrDefault(i.Number) ?? [] }).ToList();
                    var plan = Tick.Plan(repo, open, _rules, _models, new EventReader(_events.Path), state);
                    inputs.Add(new DashboardInput
                    {
                        Repo = repo,
                        Product = name,
                        ProductPaused = _control.ProductPaused(name),
                        MergeGate = _autoMerge.EnabledFor(name),
                        Now = now,
                        Issues = p.Issues,
                        Unclaimed = Scheduler.Unclaimed(repo, p.Issues, _plans.All(repo), events, factoryLogin),
                        // ADR-159: the ETA's dependencies are the same plan and text waits, read above: no new read
                        Dependencies = open.GroupBy(i => i.Number).ToDictionary(g => g.Key, g => (IReadOnlyList<int>)[.. g.SelectMany(i => i.PlanDependsOn.Concat(i.WaitsFor)).Distinct()]),
                        PlanDependencies = open.GroupBy(i => i.Number).ToDictionary(g => g.Key, g => g.First().PlanDependsOn),
                        Prs = p.Prs,
                        Closed = p.Closed,
                        Events = events,
                        Plan = plan,
                        Running = mine,
                        Runs = [.. runs.Where(r => Mine(r.Product))],
                        Locked = _locked.GetValueOrDefault(name) ?? new HashSet<int>(),
                        StatusOrder = StatusCommand.Order(_rules),
                        TickRunning = _tickRunning,
                        Paused = _control.Paused,
                        TickLogWritten = logWritten,
                        TickLog = tail,
                        Limits = _limits,
                        GitHubRead = p.Read,
                        GitHubError = p.Error,
                    });
                }

                // ADR-057: the factory's own friction, from the events the judge and factory-ops write; one list for every product
                var view = Dashboard.BuildAll(inputs) with { Friction = FrictionReport.Rows(events, _frictionRepo, now.AddDays(-7)) };
                // ADR-080: the waits with the commands each takes, as the issue chat decides them, and their brief
                var repos = _products.ToDictionary(p => p.Product.Name, p => p.Product.MainRepo, StringComparer.Ordinal);
                // ADR-174: the waits a button can decide, from the same events and plan records
                view = view with
                {
                    WaitsForYou = [.. view.WaitsForYou.Select(w => w.Kind is "plan" or "escalation" && repos.TryGetValue(w.Product, out var repo)
                        ? w with { Decision = WaitDecision.Of(_rules, events, repo, w.Issue, _plans.Load(repo, w.Issue)) } : w)],
                };
                _inbox = Factory.Core.Chat.InboxWaits.From(view.WaitsForYou, repos,
                    (repo, issue, kind) => Factory.Core.Chat.InboxWaits.Allowed(_rules, kind, EventReader.OriginOf(events, repo, issue), _plans.Load(repo, issue)));
                return _last = view with { Brief = Brief?.Invoke(_inbox) };
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// Opens Daniel's idea as an issue in the product's repo, through the factory's account, in
        /// status:idea (ADR-061). The text is his: it goes to gh as data, never through a shell.
        /// </summary>
        public async Task<IResult> IdeaAsync(ProductRegistration product, HttpContext context)
        {
            var body = await UiChat.Body(context);
            if (IdeaPlan.Check(body?.GetValueOrDefault("title"), body?.GetValueOrDefault("description"), out var error) is not { } idea)
            {
                return Results.BadRequest(new { error });
            }

            try
            {
                var url = await IdeaPlan.OpenAsync(gh, _events.For(EventLog.NewJobId(), EventLog.ByUi), product, idea.Title, idea.Description,
                    cancellationToken: context.RequestAborted);
                _refresh = true;
                // the idea planner starts now, not at the next cron tick; the tick's lock keeps it to one
                var self = TickWaker.Self(Environment.ProcessPath ?? "dotnet", typeof(UiCommand).Assembly.Location);
                TickWaker.Wake(TickWaker.Command(self, paths.Root, FactoryState.TickLogPath()), Console.Error);
                return Results.Ok(new { done = "idea", url });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
            }
        }

        /// <summary>One action from the page: the control file and an event with actor `ui` (issue 0 for a whole product, repo "" for the whole factory).</summary>
        public IResult Act(string repo, int issue, string outcome, Action<FactoryControl> apply)
        {
            apply(_control);
            _events.Append(new StageEvent
            {
                Ts = DateTimeOffset.UtcNow,
                Repo = repo,
                Issue = issue,
                Stage = Tick.Ui,
                Actor = Tick.Ui,
                Outcome = outcome,
            });
            return Results.Ok(new { done = outcome });
        }

        /// <summary>
        /// The last 7 days' numbers and the 7 before (ADR-083); follow-ups from the issues the page last read; the
        /// backlog's progress (ADR-111) from every issue, read again only when the last read is 10 minutes old.
        /// </summary>
        /// <summary>The providers, their use and the limits (ADR-115), from models.yml, budgets.yml and the event log.</summary>
        public Factory.Core.Ui.ModelsLimitsView ModelsLimits() =>
            Factory.Core.Ui.ModelsLimits.Build(_models, BudgetsConfig.Load(Path.Combine(paths.Config, "budgets.yml")), new EventReader(_events.Path).All(), DateTimeOffset.UtcNow);

        public async Task<IReadOnlyList<MetricsScope>> MetricsAsync(CancellationToken cancellationToken)
        {
            await ReadBacklogAsync(cancellationToken);
            var followUps = _products.SelectMany(p => p.Issues.Concat(p.Closed)
                .Select(i => (i.Number, Parents: OpenIssue.Dependencies(i.Title, null)))
                .Where(x => x.Parents.Count > 0)
                .Select(x => new FollowUp(p.Product.MainRepo, x.Number, x.Parents[0]))).ToList();
            var scopes = Factory.Core.Ui.Metrics.Build(new EventReader(_events.Path).All(), [.. _products.Select(p => (p.Product.Name, p.Product.MainRepo))],
                followUps, DateTimeOffset.UtcNow, 7);
            var backlog = _products.Where(p => p.Backlog is not null).ToDictionary(p => p.Product.MainRepo, p => p.Backlog!, StringComparer.Ordinal);
            return Factory.Core.Ui.Metrics.WithBacklog(scopes, backlog);
        }

        /// <summary>Every product's issues, open and closed, when its last read is old; a failed read keeps the last one.</summary>
        private async Task ReadBacklogAsync(CancellationToken cancellationToken)
        {
            await _backlogGate.WaitAsync(cancellationToken);
            try
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var p in _products.Where(p => p.BacklogRead is null || now - p.BacklogRead > BacklogEvery))
                {
                    var repo = p.Product.MainRepo;
                    p.BacklogRead = now;
                    try
                    {
                        var all = await gh.RunAsync(repo, ["issue", "list", "--repo", repo, "--state", "all", "--limit", "1000", "--json", "number,title,state,labels,milestone"], null, cancellationToken);
                        if (all.ExitCode == 0)
                        {
                            p.Backlog = Backlog.Parse(all.Stdout);
                        }
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
                    {
                        // the box shows the last backlog read, or none
                    }
                }
            }
            finally
            {
                _backlogGate.Release();
            }
        }

        private async Task ReadGitHubAsync(ProductSource p, CancellationToken cancellationToken)
        {
            var repo = p.Product.MainRepo;
            try
            {
                var issues = await gh.RunAsync(repo, ["issue", "list", "--repo", repo, "--state", "open", "--limit", "1000", "--json", "number,title,labels,author,body"], null, cancellationToken);
                var closed = await gh.RunAsync(repo, ["issue", "list", "--repo", repo, "--state", "closed", "--limit", "100", "--json", "number,title,labels,author"], null, cancellationToken);
                var prs = await gh.RunAsync(repo, ["pr", "list", "--repo", repo, "--state", "open", "--limit", "200", "--json", "number,headRefName"], null, cancellationToken);
                if (issues.ExitCode != 0 || prs.ExitCode != 0 || closed.ExitCode != 0)
                {
                    p.Error = "gh failed: " + SecretMasker.Mask((issues.ExitCode != 0 ? issues.Stderr : prs.ExitCode != 0 ? prs.Stderr : closed.Stderr).Trim());
                    return;
                }

                p.Issues = StatusCommand.Parse(issues.Stdout);
                p.Closed = StatusCommand.Parse(closed.Stdout);
                using var doc = JsonDocument.Parse(prs.Stdout);
                p.Prs = [.. doc.RootElement.EnumerateArray().Select(e => new OpenPr(e.GetProperty("number").GetInt32(), e.GetProperty("headRefName").GetString() ?? ""))];
                p.Error = null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or JsonException or KeyNotFoundException or IOException or System.ComponentModel.Win32Exception)
            {
                // the page keeps showing the last read, and says what failed
                p.Error = "GitHub not read: " + SecretMasker.Mask(ex.Message);
            }
        }

        /// <summary>The newest run files and those of the stages at work, each parsed again only when it grew.</summary>
        private List<LiveRun> Runs()
        {
            var files = new RunFiles(FactoryState.RunsPath()).Newest(RunsShown, _locked.SelectMany(p => p.Value.Select(issue => (p.Key, issue))));
            foreach (var gone in _runs.Keys.Except(files, StringComparer.Ordinal).ToList())
            {
                _runs.Remove(gone);
            }

            var result = new List<LiveRun>();
            foreach (var file in files)
            {
                var info = new FileInfo(file);
                if (!info.Exists)
                {
                    continue;
                }

                if (!_runs.TryGetValue(file, out var cached) || cached.Written != info.LastWriteTimeUtc || cached.Length != info.Length)
                {
                    if (LiveRun.Read(file) is not { } run)
                    {
                        continue;
                    }

                    cached = (info.LastWriteTimeUtc, info.Length, run);
                    _runs[file] = cached;
                }

                result.Add(cached.Run);
            }

            return result;
        }

        /// <summary>The end of the tick's log: whole lines from its last quarter megabyte.</summary>
        private static List<string> Tail(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var start = Math.Max(0, stream.Length - LogBytes);
                stream.Seek(start, SeekOrigin.Begin);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var lines = reader.ReadToEnd().Split('\n').ToList();
                if (start > 0 && lines.Count > 0)
                {
                    lines.RemoveAt(0);   // cut in the middle
                }

                return [.. lines.Where(l => l.Trim().Length > 0).TakeLast(Dashboard.LogLines)];
            }
            catch (IOException)
            {
                return [];
            }
        }
    }
}
