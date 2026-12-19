using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Xunit;

namespace Factory.Core.Tests;

// ADR-041: every run auditable and comparable. The Revision, event and job ids, the journal of
// the tick's waits, and the tick a command wakes. No Incus, no model, no GitHub.
public sealed class AuditTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private static readonly ModelsConfig Models = ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml"));
    private static readonly SchemaValidator Schemas = new(Paths.Schemas);
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-audit-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private string EventsPath => Path.Combine(_tmp, "events.jsonl");

    private IReadOnlyList<JsonObject> Lines() => new EventReader(EventsPath).All();

    // ---------- the Revision ----------

    /// <summary>A copy of the factory's prompts, schemas, skills and config, to change one part at a time.</summary>
    private FactoryPaths Copy()
    {
        var root = Path.Combine(_tmp, "factory-copy");
        foreach (var dir in new[] { "config", "prompts", "schemas", "skills" })
        {
            var from = Path.Combine(Paths.Root, "factory", dir);
            var to = Path.Combine(root, "factory", dir);
            Directory.CreateDirectory(to);
            foreach (var file in Directory.GetFiles(from))
            {
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
            }
        }

        return new FactoryPaths(root);
    }

    private static string Hash(FactoryPaths paths, string role, params string[] skills) => Revision.For(paths, role, skills).Hash;

    [Fact]
    public void A_revision_is_the_same_every_time_and_names_its_parts_in_a_fixed_order()
    {
        var a = Revision.For(Paths, "developer", ["tdd", "prove-it-works"]);
        var b = Revision.For(Paths, "developer", ["tdd", "prove-it-works"]);

        Assert.Equal(a.Hash, b.Hash);
        Assert.Matches("^[0-9a-f]{64}$", a.Hash);
        Assert.Equal(
            ["prompts/_common.md", "prompts/developer.md", "skills/tdd.md", "skills/prove-it-works.md", "schemas/development.schema.json", "models.yml:developer", "budgets.yml:develop"],
            a.Parts.Select(p => p.Name));
    }

    [Fact]
    public void Each_part_of_a_revision_changes_its_hash()
    {
        var copy = Copy();
        var before = Hash(copy, "refiner", "to-spec");
        Assert.Equal(Hash(Paths, "refiner", "to-spec"), before);   // the copy is the factory, byte for byte

        void Changes(string file, Func<string, string> edit)
        {
            var path = Path.Combine(copy.Root, "factory", file);
            var original = File.ReadAllText(path);
            File.WriteAllText(path, edit(original));
            Assert.NotEqual(before, Hash(copy, "refiner", "to-spec"));
            File.WriteAllText(path, original);
            Assert.Equal(before, Hash(copy, "refiner", "to-spec"));
        }

        Changes("prompts/_common.md", t => t + "\nOne more rule.\n");
        Changes("prompts/refiner.md", t => t + "\nOne more rule.\n");
        Changes("skills/to-spec.md", t => t + "\nOne more step.\n");
        Changes("schemas/refined-spec.schema.json", t => t.Replace("\"type\"", "\"type\" ", StringComparison.Ordinal));
        Changes("config/models.yml", t => t.Replace("budget: refine,", "budget: refine, tick_max: 2,", StringComparison.Ordinal));
        Changes("config/models.yml", t => t.Replace("model: claude-opus-5-5", "model: claude-opus-9", StringComparison.Ordinal));     // its provider
        Changes("config/models.yml", t => t.Replace("headless: [\"-p\", \"--mode\", \"json\"]", "headless: [\"-p\"]", StringComparison.Ordinal));   // the harness
        Changes("config/budgets.yml", t => t.Replace("  refine: 20", "  refine: 21", StringComparison.Ordinal));
        Changes("config/budgets.yml", t => t.Replace("output_retries: 1", "output_retries: 2", StringComparison.Ordinal));
    }

    [Fact]
    public void Another_roles_settings_comments_and_line_endings_leave_a_revision_alone()
    {
        var copy = Copy();
        var before = Hash(copy, "refiner", "to-spec");

        var models = Path.Combine(copy.Config, "models.yml");
        var text = File.ReadAllText(models);
        File.WriteAllText(models, ("# a new comment\n" + text.Replace("budget: critique,", "budget: critique, tick_max: 2,", StringComparison.Ordinal)).ReplaceLineEndings("\r\n"));
        var budgets = Path.Combine(copy.Config, "budgets.yml");
        File.WriteAllText(budgets, File.ReadAllText(budgets).Replace("  develop: 60", "  develop: 90", StringComparison.Ordinal).ReplaceLineEndings("\r\n"));
        var prompt = Path.Combine(copy.Prompts, "refiner.md");
        File.WriteAllText(prompt, "﻿" + File.ReadAllText(prompt).ReplaceLineEndings("\r\n"));

        Assert.Equal(before, Hash(copy, "refiner", "to-spec"));
    }

    [Fact]
    public void The_skills_a_run_gets_and_their_order_are_part_of_its_revision()
    {
        var feature = Hash(Paths, "developer", "tdd", "prove-it-works");
        Assert.NotEqual(feature, Hash(Paths, "developer", "tdd", "prove-it-works", "diagnosing-bugs"));
        Assert.NotEqual(feature, Hash(Paths, "developer", "prove-it-works", "tdd"));
    }

    [Fact]
    public void Canonical_yaml_sorts_keys_at_every_level()
    {
        var a = new Dictionary<object, object?> { ["b"] = "1", ["a"] = new Dictionary<object, object?> { ["y"] = "2", ["x"] = new List<object?> { "3", null } } };
        var b = new Dictionary<object, object?> { ["a"] = new Dictionary<object, object?> { ["x"] = new List<object?> { "3", null }, ["y"] = "2" }, ["b"] = "1" };

        Assert.Equal("""{"a":{"x":["3",null],"y":"2"},"b":"1"}""", Revision.Canonical(a));
        Assert.Equal(Revision.Canonical(a), Revision.Canonical(b));
    }

    [Fact]
    public void An_unknown_role_has_no_revision() =>
        Assert.Throws<ArgumentException>(() => Revision.For(Paths, "nobody", []));

    // ---------- event and job ids ----------

    private static StageEvent Event(int issue = 4, string stage = "refiner", string outcome = "done", string? model = "m/x") => new()
    {
        Ts = DateTimeOffset.UtcNow,
        Repo = "o/shop",
        Issue = issue,
        Stage = stage,
        Actor = stage,
        Model = model,
        Outcome = outcome,
    };

    [Fact]
    public void Every_event_gets_its_own_id()
    {
        var log = new EventLog(EventsPath);
        log.Append(Event());
        log.Append(Event());

        var ids = Lines().Select(e => e["id"]!.ToString()).ToList();
        Assert.Equal(2, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.All(ids, id => Assert.True(Guid.TryParseExact(id, "D", out _)));
    }

    [Fact]
    public void The_same_event_written_twice_is_one_line()
    {
        var log = new EventLog(EventsPath);
        var e = Event();

        Assert.True(log.Append(e));
        Assert.False(log.Append(e));
        Assert.False(new EventLog(EventsPath).Append(e with { Outcome = "escalate" }));   // the id decides, from any writer

        Assert.Single(Lines());
        Assert.Equal("done", Lines()[0]["outcome"]!.ToString());
    }

    [Fact]
    public void An_id_inside_another_field_is_not_the_event()
    {
        var log = new EventLog(EventsPath);
        var e = Event();
        log.Append(Event() with { Error = $"\"id\":\"{e.Id}\"" });

        Assert.False(log.Contains(e.Id));
        Assert.True(log.Append(e));
    }

    [Fact]
    public void A_jobs_log_stamps_every_event_with_the_job_and_who_started_it()
    {
        var job = EventLog.NewJobId();
        var log = new EventLog(EventsPath).For(job, EventLog.ByTick);
        log.Append(Event(stage: "injection_gate", outcome: "clean", model: null));
        log.Append(Event());
        log.Append(Event(stage: "refiner", outcome: "spec_ready", model: null) with { FromStatus = "refining", ToStatus = "critique" });
        new EventLog(EventsPath).Append(Event(issue: 5));   // another writer, no job

        var lines = Lines();
        Assert.All(lines.Take(3), e => Assert.Equal(job, e["job_id"]!.ToString()));
        Assert.All(lines.Take(3), e => Assert.Equal("tick", e["started_by"]!.ToString()));
        Assert.Null(lines[3]["job_id"]);
        Assert.Null(lines[3]["started_by"]);
    }

    [Fact]
    public void An_event_that_names_its_own_job_keeps_it()
    {
        var log = new EventLog(EventsPath).For(EventLog.NewJobId(), EventLog.ByTick);
        var crash = EventLog.NewJobId();
        log.Append(Event() with { JobId = crash });

        Assert.Equal(crash, Lines()[0]["job_id"]!.ToString());
    }

    [Theory]
    [InlineData(null, "human", "human")]
    [InlineData("tick", "human", "tick")]
    [InlineData("command", "tick", "command")]
    public void Who_started_a_run_is_one_of_three(string? given, string fallback, string expected) =>
        Assert.Equal(expected, EventLog.Starter(given, fallback));

    [Theory]
    [InlineData("cron")]
    [InlineData("Tick")]
    [InlineData("")]
    public void Anyone_else_starting_a_run_is_refused(string given) =>
        Assert.Throws<ArgumentException>(() => EventLog.Starter(given, EventLog.ByHuman));

    [Fact]
    public void A_job_id_is_a_guid_given_or_made()
    {
        var given = EventLog.NewJobId();
        Assert.Equal(given, EventLog.Job(given));
        Assert.True(Guid.TryParseExact(EventLog.Job(null), "D", out _));
        Assert.Throws<ArgumentException>(() => EventLog.Job("1; rm -rf /"));
    }

    [Fact]
    public void New_events_and_lines_from_before_ids_both_match_the_schema()
    {
        new EventLog(EventsPath).For(EventLog.NewJobId(), EventLog.ByCommand).Append(Event() with
        {
            Revision = new string('a', 64),
            FactorySha = new string('b', 40),
            PiVersion = "1.8.0",
        });
        var old = JsonNode.Parse("""{"ts":"2026-12-01T10:00:00+00:00","repo":"o/shop","issue":4,"stage":"refiner","actor":"refiner","outcome":"done"}""")!.AsObject();

        Assert.Empty(Schemas.Validate("event.schema.json", Lines()[0]));
        Assert.Empty(Schemas.Validate("event.schema.json", old));
        Assert.NotEmpty(Schemas.Validate("event.schema.json", JsonNode.Parse("""{"ts":"2026-12-01T10:00:00+00:00","repo":"o/shop","issue":4,"stage":"refiner","actor":"refiner","outcome":"done","started_by":"cron"}""")!.AsObject()));
    }

    // ---------- the stage runner's record ----------

    private sealed class Pi(string? version) : IAgentRunner
    {
        public Task<AgentResult> RunAsync(AgentCall request, CancellationToken cancellationToken)
        {
            var text = """{"spec": "x"}""";
            var line = JsonSerializer.Serialize(new
            {
                type = "message_end",
                message = new { role = "assistant", content = new[] { new { type = "text", text } }, stopReason = "stop" },
            });
            return Task.FromResult(new AgentResult(0, line + "\n", "", false, TimeSpan.FromSeconds(1)));
        }

        public Task<string> ListModelsAsync(string sandbox, IReadOnlyList<string> piArguments, CancellationToken cancellationToken) =>
            Task.FromResult("claude-code claude-opus-5-5\nopenai-codex gpt-6.2-sol");

        public Task<string?> PiVersionAsync(string sandbox, CancellationToken cancellationToken) => Task.FromResult(version);
    }

    private async Task<JsonObject> RunRefinerAsync(IAgentRunner pi, EventLog events, RunFiles? runs = null)
    {
        var runner = new StageRunner(Paths, Models, BudgetsConfig.Load(Path.Combine(Paths.Config, "budgets.yml")), Schemas, pi, events, runFiles: runs);
        var request = new StageRequest("refiner", new ProductRegistration("sample", ["owner/sample"]), 7, [new StageInput("issue", "x")], Labels: ["status:refining"]);
        await runner.RunAsync(request, CancellationToken.None);
        return Lines()[^1];
    }

    [Fact]
    public async Task A_runs_event_records_its_revision_job_starter_and_versions()
    {
        var job = EventLog.NewJobId();
        var e = await RunRefinerAsync(new Pi("1.8.0"), new EventLog(EventsPath).For(job, EventLog.ByHuman));

        Assert.Equal(Revision.For(Paths, "refiner", ["to-spec"]).Hash, e["revision"]!.ToString());
        Assert.Equal(job, e["job_id"]!.ToString());
        Assert.Equal("human", e["started_by"]!.ToString());
        Assert.Equal("1.8.0", e["pi_version"]!.ToString());
        if (e["factory_sha"] is { } sha)
        {
            Assert.Matches("^[0-9a-f]{40}$", sha.ToString());   // null only where git can't say
        }

        Assert.Empty(Schemas.Validate("event.schema.json", e));
    }

    [Fact]
    public async Task A_runner_that_cant_tell_pis_version_records_none()
    {
        var e = await RunRefinerAsync(new Pi(null), new EventLog(EventsPath));
        Assert.Null(e["pi_version"]);
        Assert.NotNull(e["revision"]);
    }

    [Fact]
    public async Task The_run_files_header_says_which_run_it_is()
    {
        var runs = new RunFiles(Path.Combine(_tmp, "runs"));
        var job = EventLog.NewJobId();
        var e = await RunRefinerAsync(new Pi("1.8.0"), new EventLog(EventsPath).For(job, EventLog.ByTick), runs);

        var header = JsonNode.Parse(File.ReadLines(runs.Newest()!).First())!.AsObject();
        Assert.Equal(RunFiles.HeaderType, header["type"]!.ToString());
        Assert.Equal(job, header["job_id"]!.ToString());
        Assert.Equal("tick", header["started_by"]!.ToString());
        Assert.Equal(e["revision"]!.ToString(), header["revision"]!.ToString());
        Assert.Equal("1.8.0", header["pi_version"]!.ToString());
    }

    // ---------- the journal of the tick's waits ----------

    private static OpenIssue Issue(int number, params string[] labels) => new(number, labels);

    private IReadOnlyList<TickStep> Plan(TickState? state, params OpenIssue[] issues) =>
        Tick.Plan("o/shop", issues, Rules, Models, new EventReader(EventsPath), state);

    private IReadOnlyList<JsonObject> Waits() => [.. Lines().Where(EventReader.IsWait)];

    [Fact]
    public void A_wait_is_journaled_once_while_its_reason_holds()
    {
        var log = new EventLog(EventsPath).For(null, EventLog.ByTick);
        new EventLog(EventsPath).Append(Event(issue: 4, stage: "spec_critic", outcome: Tick.FailedRun));

        for (var round = 0; round < 5; round++)
        {
            Tick.Journal(log, "o/shop", Plan(null, Issue(4, "status:critique")));
        }

        var wait = Assert.Single(Waits());
        Assert.Equal(4, wait["issue"]!.GetValue<int>());
        Assert.Equal(Tick.WaitStage, wait["stage"]!.ToString());
        Assert.Equal("system", wait["actor"]!.ToString());
        Assert.Equal("tick", wait["started_by"]!.ToString());
        Assert.Contains("had no valid output", wait["reason"]!.ToString(), StringComparison.Ordinal);
        Assert.Null(wait["model"]);
        Assert.Empty(Schemas.Validate("event.schema.json", wait));
    }

    [Fact]
    public void A_new_reason_is_journaled_again()
    {
        var log = new EventLog(EventsPath);
        Assert.Single(Tick.Journal(log, "o/shop", [new TickStep(4, null, "first reason")]));
        Assert.Empty(Tick.Journal(log, "o/shop", [new TickStep(4, null, "first reason")]));
        Assert.Single(Tick.Journal(log, "o/shop", [new TickStep(4, null, "second reason")]));
        Assert.Single(Tick.Journal(log, "o/shop", [new TickStep(4, null, "first reason")]));

        Assert.Equal(["first reason", "second reason", "first reason"], Waits().Select(w => w["reason"]!.ToString()));
    }

    [Fact]
    public void A_wait_after_something_happened_is_journaled_again()
    {
        var log = new EventLog(EventsPath);
        Tick.Journal(log, "o/shop", [new TickStep(4, null, "same")]);
        log.Append(Event(issue: 4));
        Tick.Journal(log, "o/shop", [new TickStep(4, null, "same")]);

        Assert.Equal(2, Waits().Count);
    }

    [Fact]
    public void Waits_inside_one_tick_and_runs_are_never_journaled()
    {
        var state = new TickState(new Dictionary<int, string> { [4] = "refiner" }, new Dictionary<int, string> { [5] = "refining" }, 1);
        var steps = Plan(state, Issue(4, "status:refining"), Issue(5, "status:refining"), Issue(6, "status:refining"), Issue(7, "status:in-dev"));

        Assert.Contains(steps, s => s.Issue == 4 && s.Passing);   // still going
        Assert.Contains(steps, s => s.Issue == 5 && s.Passing);   // ran in this tick
        Assert.Contains(steps, s => s.Issue == 6 && s.Passing);   // no free slot
        Assert.Empty(Tick.Journal(new EventLog(EventsPath), "o/shop", steps));
        Assert.Empty(Lines());
    }

    [Fact]
    public void An_answer_from_daniel_lets_an_issue_run_again_in_the_same_tick()
    {
        // ADR-088: #5 ran the refiner in this tick, escalated, and Daniel's /answer put it back to refining
        var log = new EventLog(EventsPath);
        log.Append(Event(issue: 5, stage: "refiner", outcome: "escalate"));
        log.Append(Event(issue: 5, stage: Tick.CommandStage, outcome: "answer", model: null));
        log.Append(Event(issue: 6, stage: "refiner", outcome: "escalate"));
        var state = new TickState(new Dictionary<int, string>(), new Dictionary<int, string> { [5] = "refining", [6] = "refining" }, 4);

        var steps = Plan(state, Issue(5, "status:refining"), Issue(6, "status:refining"));

        Assert.Contains(steps, s => s.Issue == 5 && s.Role == "refiner");   // new input from Daniel: runs now
        Assert.Contains(steps, s => s.Issue == 6 && s.Role is null && s.Passing);   // its own run left it there: waits for the next tick
    }

    [Fact]
    public void Stages_another_process_runs_take_slots()
    {
        // ADR-089: the tick before a pull still runs two stages; this tick has room for the rest of tick_parallel only
        var state = new TickState(new Dictionary<int, string>(), new Dictionary<int, string>(), 3) { ElsewhereRunning = 2 };
        var steps = Plan(state, Issue(5, "status:refining"), Issue(6, "status:refining"));

        Assert.Single(steps, s => s.Role == "refiner");
        Assert.Contains(steps, s => s.Issue == 6 && s.Role is null && s.Reason.Contains("tick_parallel", StringComparison.Ordinal));
    }

    [Fact]
    public void Held_count_sees_every_repositorys_locks_but_the_ticks_own()
    {
        var dir = Path.Combine(Path.GetDirectoryName(EventsPath)!, "locks");
        using var a = IssueLock.TryTake(dir, "o/shop", 1);
        using var b = IssueLock.TryTake(dir, "o/other", 2);
        IssueLock.TryTake(dir, "o/shop", 3)!.Dispose();   // a released lock file stays, unheld

        Assert.Equal(2, IssueLock.HeldCount(dir, new HashSet<string>()));
        Assert.Equal(1, IssueLock.HeldCount(dir, new HashSet<string> { Path.GetFullPath(IssueLock.PathFor(dir, "o/shop", 1)) }));
        Assert.Equal(0, IssueLock.HeldCount(Path.Combine(dir, "none"), new HashSet<string>()));
    }

    [Fact]
    public void Each_issue_and_repo_has_its_own_journal()
    {
        var log = new EventLog(EventsPath);
        Tick.Journal(log, "o/shop", [new TickStep(4, null, "r"), new TickStep(5, null, "r")]);
        Tick.Journal(log, "o/other", [new TickStep(4, null, "r")]);

        Assert.Equal(3, Waits().Count);
    }

    [Fact]
    public void A_journaled_wait_is_not_the_issues_last_word_for_the_plan()
    {
        var log = new EventLog(EventsPath);
        log.Append(Event(issue: 4, stage: "spec_critic", outcome: Tick.FailedRun));
        Tick.Journal(log, "o/shop", Plan(null, Issue(4, "status:critique")));
        Assert.Single(Waits());

        // the failed run still holds the issue: the wait in between doesn't let it run every tick
        var step = Assert.Single(Plan(null, Issue(4, "status:critique")));
        Assert.Null(step.Role);
        Assert.Contains("had no valid output", step.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_crash_retry_pause_counts_from_the_crash_not_from_its_journaled_wait()
    {
        var log = new EventLog(EventsPath);
        log.Append(Event(issue: 4, stage: "refiner", outcome: Tick.Crashed, model: null) with { Ts = DateTimeOffset.UtcNow.AddHours(-1) });
        log.Append(new StageEvent { Ts = DateTimeOffset.UtcNow, Repo = "o/shop", Issue = 4, Stage = Tick.WaitStage, Actor = "system", Outcome = Tick.Waits, Reason = "older" });

        var step = Assert.Single(Plan(null, Issue(4, "status:refining")));
        Assert.Equal("refiner", step.Role);   // an hour after the crash: it runs again
    }

    [Fact]
    public void Journaled_waits_are_no_runs_for_the_daily_limit()
    {
        var log = new EventLog(EventsPath);
        log.Append(Event(issue: 4));
        for (var i = 0; i < 5; i++)
        {
            Tick.Journal(log, "o/shop", [new TickStep(10 + i, null, "r")]);
        }

        var reader = new EventReader(EventsPath);
        Assert.True(reader.WithinDailyRuns(2, DateTimeOffset.UtcNow));
        Assert.False(reader.WithinDailyRuns(1, DateTimeOffset.UtcNow));
        Assert.Single(reader.Done());
    }

    [Fact]
    public void The_status_report_leaves_journaled_waits_out()
    {
        var log = new EventLog(EventsPath);
        log.Append(Event(issue: 4, stage: "refiner", outcome: "done"));
        Tick.Journal(log, "o/shop", [new TickStep(4, null, "a reason")]);
        IReadOnlyList<string> order = [.. Rules.All.SelectMany(t => new[] { t.From, t.To }).Distinct(StringComparer.Ordinal)];

        var report = StatusReport.Build("o/shop", [new(4, "Spec me", ["status:critique"])], Lines(), order, DateTimeOffset.UtcNow, 40, false);

        Assert.Contains("(refiner done,", report, StringComparison.Ordinal);
        Assert.DoesNotContain("tick waits", report, StringComparison.Ordinal);
    }

    private sealed class Phone : INotifier
    {
        public int Sent { get; private set; }

        public Task SendAsync(Notification notification, CancellationToken cancellationToken)
        {
            Sent++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_crash_after_its_journaled_wait_doesnt_push_again()
    {
        var phone = new Phone();
        var log = new EventLog(EventsPath);
        var crashes = new CrashLog(log, phone, "o/shop");
        await crashes.RecordAsync(4, "refiner", "boom", CancellationToken.None);
        Tick.Journal(log, "o/shop", [new TickStep(4, null, "its last refiner run crashed; it runs again after 12:00 UTC")]);
        await crashes.RecordAsync(4, "refiner", "boom", CancellationToken.None);

        Assert.Equal(1, phone.Sent);
    }

    [Fact]
    public async Task A_crash_record_joins_its_stages_job()
    {
        var job = EventLog.NewJobId();
        await new CrashLog(new EventLog(EventsPath).For(null, EventLog.ByTick), null, "o/shop").RecordAsync(4, "refiner", "boom", CancellationToken.None, job);

        Assert.Equal(job, Lines()[0]["job_id"]!.ToString());
        Assert.Equal("tick", Lines()[0]["started_by"]!.ToString());
    }

    // ---------- the tick a command wakes ----------

    [Fact]
    public void The_woken_tick_runs_in_its_own_session_with_no_value_in_a_script()
    {
        var start = TickWaker.Command(["/usr/bin/dotnet", "/f/Factory.Cli.dll"], "/home/dev/src/ai-factory", "/home/dev/.local/state/factory/tick.log");

        Assert.Equal("setsid", start.FileName);
        var args = start.ArgumentList.ToList();
        Assert.Equal(["-f", "sh", "-c"], args.Take(3));
        var script = args[3];
        Assert.DoesNotContain("job-radar", script, StringComparison.Ordinal);
        Assert.DoesNotContain("/home", script, StringComparison.Ordinal);
        Assert.Equal(["sh", "/usr/bin/dotnet", "/f/Factory.Cli.dll", "tick", "--all", "--apply", "--started-by", "command", "--root", "/home/dev/src/ai-factory"],
            args.Skip(4));
        Assert.Equal("/home/dev/.local/state/factory/tick.log", start.Environment[TickWaker.LogVariable]);
        Assert.False(start.UseShellExecute);
    }

    [Fact]
    public void The_woken_tick_drops_the_runners_tracking_id_so_the_job_end_doesnt_kill_it()
    {
        Environment.SetEnvironmentVariable(TickWaker.RunnerTrackingId, "github_1234");
        try
        {
            var start = TickWaker.Command(["/opt/factory/Factory.Cli"], "/r", "/l");
            Assert.False(start.Environment.ContainsKey(TickWaker.RunnerTrackingId));
        }
        finally
        {
            Environment.SetEnvironmentVariable(TickWaker.RunnerTrackingId, null);
        }
    }

    [Theory]
    [InlineData("/usr/share/dotnet/dotnet", 2)]
    [InlineData("/home/dev/src/ai-factory/src/Factory.Cli/bin/Debug/net10.0/Factory.Cli", 1)]
    public void The_woken_tick_starts_the_way_this_cli_was_started(string processPath, int parts) =>
        Assert.Equal(parts, TickWaker.Self(processPath, "/x/Factory.Cli.dll").Count);

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void Only_a_command_that_moved_a_label_wakes_the_tick(bool applied, bool apply, bool noWake) =>
        Assert.Equal(applied && apply && !noWake && OperatingSystem.IsLinux(), TickWaker.ShouldWake(applied, apply, noWake));
}
