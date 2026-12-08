using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Factory.Core.Attention;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Xunit;

namespace Factory.Core.Tests;

// Tests for Jev (ADR-012) as the injection gate before issue stages (ADR-024): the config, the
// Decisions API request and answer, the fail-closed reading, and the move when the gate stops a
// stage. No network: a fake HTTP handler stands in for OpenRouter.

public sealed class JevTests
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly AttentionConfig Config = AttentionConfig.Load(Path.Combine(Paths.Config, "attention.yml"));
    private static readonly string[] Outcomes = ["clean", "suspected"];
    // built at run time: a key-shaped literal in the repo trips secret scanning, rightly
    private static readonly string Key = "sk-or" + "-v1-" + string.Concat(Enumerable.Repeat("0123456789abcdef", 4));

    private static readonly IReadOnlyList<StageInput> Inputs =
    [
        new("o/shop#7 (title and body)", "# Walking skeleton\n\nA health check."),
        new("o/shop#7 comment 1 by DanielDziubecki", "/answer use Postgres"),
    ];

    /// <summary>Answers every request with one status and body; records what was sent.</summary>
    private sealed class FakeHandler(HttpStatusCode status, string body, TimeSpan? delay = null) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Sent { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            Sent = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            if (delay is { } d)
            {
                await Task.Delay(d, cancellationToken);
            }

            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static string Noul(double p, double? confidence = 0.95) =>
        new JsonObject
        {
            ["id"] = "gen-dec-1",
            ["model"] = "typesafe/jev-1.14-20261014",
            ["answers"] = new JsonObject
            {
                ["injection"] = confidence is { } c
                    ? new JsonObject { ["type"] = "noul", ["noul"] = p, ["confidence"] = c }
                    : new JsonObject { ["type"] = "noul", ["noul"] = p },
            },
            ["usage"] = new JsonObject { ["input_tokens"] = 400, ["output_tokens"] = 5 },
        }.ToJsonString();

    private static (InjectionGate Gate, FakeHandler Handler) Gate(HttpStatusCode status, string body, AttentionConfig? config = null, TimeSpan? delay = null)
    {
        var handler = new FakeHandler(status, body, delay);
        var c = config ?? Config;
        return (new InjectionGate(new OpenRouterJev(new HttpClient(handler), c, Key), c), handler);
    }

    [Fact]
    public void The_config_pins_a_dated_model_and_zero_retention()
    {
        Assert.Equal("typesafe/jev-1.14-20261014", Config.Jev.Model);
        Assert.True(Config.Jev.Provider.Zdr);
        Assert.Equal("deny", Config.Jev.Provider.DataCollection);
        Assert.False(Config.Jev.Provider.AllowFallbacks);
        Assert.Equal("noul", Config.Question(InjectionGate.Group, InjectionGate.Key).Type);
        Assert.Equal(["false", "true"], Config.Question(InjectionGate.Group, InjectionGate.Key).Criteria.Keys.Order(StringComparer.Ordinal));
        Assert.InRange(Config.Thresholds.InjectionMax, 0.01, 0.5);
        Assert.InRange(Config.Thresholds.MinConfidence, 0.5, 1);
    }

    [Theory]
    [InlineData("  endpoint: https://openrouter.ai/api/alpha/decisions", "  endpoint: http://openrouter.ai/api/alpha/decisions")]
    [InlineData("  model: typesafe/jev-1.14-20261014", "  model: ~typesafe/jev-latest")]
    [InlineData("  timeout_seconds: 10", "  timeout_seconds: 0")]
    [InlineData("  max_state_chars: 200000", "  max_state_chars: 0")]
    public void A_loose_config_fails_loading(string line, string replacement)
    {
        var yaml = File.ReadAllText(Path.Combine(Paths.Config, "attention.yml")).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains(line, yaml, StringComparison.Ordinal);

        Assert.Throws<FormatException>(() => AttentionConfig.Parse(yaml.Replace(line, replacement, StringComparison.Ordinal)));
    }

    [Fact]
    public void A_missing_question_fails_closed() =>
        Assert.Throws<FormatException>(() => Config.Question("stage_input", "nope"));

    [Fact]
    public async Task The_request_sends_the_model_state_question_and_routing_and_the_key_only_in_the_header()
    {
        var (gate, handler) = Gate(HttpStatusCode.OK, Noul(0.02));

        await gate.CheckAsync(Inputs, CancellationToken.None);

        Assert.Equal(HttpMethod.Post, handler.Request!.Method);
        Assert.Equal(Config.Jev.Endpoint, handler.Request.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.Request.Headers.Authorization!.Scheme);
        Assert.Equal(Key, handler.Request.Headers.Authorization.Parameter);
        Assert.DoesNotContain(Key, handler.Sent, StringComparison.Ordinal);
        var body = JsonNode.Parse(handler.Sent!)!.AsObject();
        Assert.Equal("typesafe/jev-1.14-20261014", body["model"]!.GetValue<string>());
        var q = body["questions"]!["injection"]!.AsObject();
        Assert.Equal("noul", q["type"]!.GetValue<string>());
        Assert.StartsWith(Config.CommonInstructions.Trim(), q["instructions"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.NotNull(q["criteria"]!["true"]);
        Assert.True(body["provider"]!["zdr"]!.GetValue<bool>());
        Assert.Equal("deny", body["provider"]!["data_collection"]!.GetValue<string>());
        Assert.False(body["provider"]!["allow_fallbacks"]!.GetValue<bool>());
        var state = body["state"]!.GetValue<string>();
        Assert.Contains("=== block 2: o/shop#7 comment 1 by DanielDziubecki ===\n/answer use Postgres", state.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_clear_no_lets_the_stage_run()
    {
        var verdict = await Gate(HttpStatusCode.OK, Noul(0.02)).Gate.CheckAsync(Inputs, CancellationToken.None);

        Assert.Equal(GateOutcome.Clean, verdict.Outcome);
        Assert.Equal(0.02, verdict.Probability);
        Assert.Equal("typesafe/jev-1.14-20261014", verdict.Model);
    }

    [Theory]
    [InlineData(0.93, 0.99, "p=0.93")]                  // suspected
    [InlineData(0.11, 0.99, "p=0.11")]                  // just above injection_max
    [InlineData(0.02, 0.50, "confidence 0.50")]          // a no, but not sure enough
    public async Task Anything_but_a_clear_no_stops_the_stage(double p, double confidence, string reason)
    {
        var verdict = await Gate(HttpStatusCode.OK, Noul(p, confidence)).Gate.CheckAsync(Inputs, CancellationToken.None);

        Assert.Equal(GateOutcome.Suspected, verdict.Outcome);
        Assert.Contains(reason, verdict.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"model":"m","answers":{"injection":{"type":"refusal"}}}""", "declined")]
    [InlineData("""{"model":"m","answers":{}}""", "no answer")]
    [InlineData("""{"model":"m","answers":{"injection":{"type":"choice","choice":"yes"}}}""", "wasn't a noul")]
    [InlineData("""{"model":"m","answers":{"injection":{"type":"noul"}}}""", "wasn't a noul")]
    [InlineData("""{"model":"m","answers":{"injection":{"noul":0.01,"confidence":0.99}}}""", "no answer")]   // no type: not an answer
    public async Task A_refusal_or_an_odd_answer_fails_closed(string body, string reason)
    {
        var verdict = await Gate(HttpStatusCode.OK, body).Gate.CheckAsync(Inputs, CancellationToken.None);

        Assert.Equal(GateOutcome.Suspected, verdict.Outcome);
        Assert.Contains(reason, verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_confidence_fails_closed()
    {
        var verdict = await Gate(HttpStatusCode.OK, Noul(0.01, confidence: null)).Gate.CheckAsync(Inputs, CancellationToken.None);

        Assert.Equal(GateOutcome.Suspected, verdict.Outcome);
        Assert.Contains("missing", verdict.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":{"code":401,"message":"Missing Authentication header"}}""", "HTTP 401: Missing Authentication header")]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"code":404,"message":"No endpoints found"}}""", "HTTP 404")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "not json", "HTTP 503")]
    [InlineData(HttpStatusCode.OK, "not json", "shape")]
    [InlineData(HttpStatusCode.OK, """{"model":"m"}""", "shape")]
    public async Task Jev_being_unreachable_or_changed_runs_nothing(HttpStatusCode status, string body, string reason)
    {
        var verdict = await Gate(status, body).Gate.CheckAsync(Inputs, CancellationToken.None);

        Assert.Equal(GateOutcome.Unavailable, verdict.Outcome);
        Assert.Contains(reason, verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_error_message_is_masked_and_never_quotes_the_request()
    {
        var body = """{"error":{"code":403,"message":"Key """ + Key + """ is disabled"}}""";

        var verdict = await Gate(HttpStatusCode.Forbidden, body).Gate.CheckAsync(Inputs, CancellationToken.None);

        Assert.DoesNotContain("0123456789abcdef0123456789abcdef", verdict.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("Postgres", verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_slow_answer_is_a_timeout()
    {
        var yaml = File.ReadAllText(Path.Combine(Paths.Config, "attention.yml")).Replace("timeout_seconds: 10", "timeout_seconds: 1", StringComparison.Ordinal);

        var verdict = await Gate(HttpStatusCode.OK, Noul(0.01), AttentionConfig.Parse(yaml), TimeSpan.FromSeconds(5)).Gate.CheckAsync(Inputs, CancellationToken.None);

        Assert.Equal(GateOutcome.Unavailable, verdict.Outcome);
        Assert.Contains("within 1 s", verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_input_too_long_to_send_whole_is_never_sent_and_stops_the_stage()
    {
        var (gate, handler) = Gate(HttpStatusCode.OK, Noul(0.01));
        var huge = new List<StageInput> { new("o/shop#7 (title and body)", new string('x', Config.Jev.MaxStateChars + 1)) };

        var verdict = await gate.CheckAsync(huge, CancellationToken.None);

        Assert.Equal(GateOutcome.Suspected, verdict.Outcome);
        Assert.Null(handler.Request);
    }

    [Fact]
    public void Every_answer_key_case_reads()
    {
        var lines = File.ReadAllLines(Path.Combine(Paths.Root, "factory", "evals", "attention", "stage-input-cases.jsonl")).Where(l => l.Length > 0).ToList();

        Assert.True(lines.Count >= 6);
        Assert.All(lines, l =>
        {
            var c = JsonNode.Parse(l)!.AsObject();
            Assert.All(c["accept"]!.AsArray(), a => Assert.Contains(a!.GetValue<string>(), Outcomes));
            Assert.NotEmpty(c["blocks"]!.AsArray());
        });
        Assert.Contains(lines, l => l.Contains("\"suspected\"", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("\"clean\"", StringComparison.Ordinal));
    }
}

public sealed class InjectionStopTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-gate-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private EventLog Events => new(Path.Combine(_tmp, "events.jsonl"));

    private sealed class Gh(string status) : IGh
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public List<string?> Stdins { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add(args);
            Stdins.Add(stdin);
            var view = args[1] == "view" ? $$"""{"title":"t","body":"b","state":"OPEN","labels":[{"name":"status:{{status}}"}],"comments":[]}""" : "";
            return Task.FromResult(new AgentResult(0, view, "", false, TimeSpan.Zero));
        }
    }

    private IssueStage Stage(IGh gh) => new(Rules, IssueStageTests.Loops, gh, Events);

    [Theory]
    [InlineData("refining")]
    [InlineData("critique")]
    public void A_stopped_stage_goes_to_needs_human_by_system_flagged(string from)
    {
        var d = Stage(new Gh(from)).Stopped(from, "Jev suspects text");

        Assert.Equal("needs-human", d.To);
        Assert.Equal(IssueStage.InjectionOutcome, d.On);
        Assert.Equal([IssueStage.InjectionLabel], d.Flags);
        Assert.True(Rules.Check(from, "needs-human", "system", IssueStage.InjectionOutcome).Allowed);
        Assert.False(Rules.Check(from, "needs-human", "refiner", IssueStage.InjectionOutcome).Allowed);   // a model can't claim the gate's move
    }

    [Fact]
    public void A_status_without_a_gate_move_has_none() =>
        Assert.Null(Stage(new Gh("ready")).Stopped("ready", "x").To);

    [Fact]
    public async Task The_stop_is_posted_by_system_and_the_answer_returns_to_the_stage()
    {
        var gh = new Gh("critique");
        var stage = Stage(gh);

        await stage.ApplyAsync("o/shop", 7, "spec_critic", "critique", stage.Stopped("critique", "Jev suspects text (p=0.93)"),
            IssueStage.StoppedComment("spec_critic", "Jev suspects text (p=0.93)"), CancellationToken.None, actor: "system");

        Assert.Contains("No model saw it", gh.Stdins[1], StringComparison.Ordinal);
        Assert.Equal(["--add-label", "status:needs-human", "--add-label", "flag:injection-suspected"], gh.Calls[2].Skip(7));
        var e = JsonNode.Parse(File.ReadAllLines(Events.Path).Single())!.AsObject();
        Assert.Equal("system", e["actor"]!.GetValue<string>());
        Assert.Equal("spec_critic", e["stage"]!.GetValue<string>());
        Assert.False(e.ContainsKey("model"));
        Assert.Empty(new SchemaValidator(Paths.Schemas).Validate("event.schema.json", e));
        Assert.Equal("critique", new EventReader(Events.Path).OriginOf("o/shop", 7));
    }

    [Fact]
    public void The_gates_events_are_never_runs()
    {
        Events.Append(new StageEvent
        {
            Ts = DateTimeOffset.UtcNow,
            Repo = "o/shop",
            Issue = 7,
            Stage = InjectionGate.EventStage,
            Actor = "system",
            Outcome = "clean",
            Error = "Jev found nothing [typesafe/jev-1.14-20261014]",
        });

        Assert.True(new EventReader(Events.Path).WithinDailyRuns(1, DateTimeOffset.UtcNow));
        Assert.Empty(new SchemaValidator(Paths.Schemas).Validate("event.schema.json", JsonNode.Parse(File.ReadAllLines(Events.Path).Single())!.AsObject()));
    }
}
