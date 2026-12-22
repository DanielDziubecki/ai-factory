using Factory.Core.Notify;
using Factory.Core.Stages;


namespace Factory.Core.Tests;

// `factory watch`: Pi's events as they happen, readable and safe for a terminal.
public sealed class WatchTests : IDisposable
{
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-watch-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // ---------- the view (lines shaped like a real Pi 1.8 run with read and bash, 2026-12-10) ----------

    [Fact]
    public void A_tool_call_shows_what_it_acts_on_and_how_it_ended()
    {
        Assert.Equal(["  → bash: ls | wc -l"], RunView.Render(
            """{"type":"tool_execution_start","toolCallId":"c1","toolName":"bash","args":{"command":"ls | wc -l","timeout":null}}"""));
        Assert.Equal(["  → read: README.md"], RunView.Render(
            """{"type":"tool_execution_start","toolCallId":"c2","toolName":"read","args":{"path":"README.md"}}"""));
        Assert.Equal(["    ✓ 14ms, 3 line(s)"], RunView.Render(
            """{"type":"tool_execution_end","toolCallId":"c1","toolName":"bash","result":{"content":[{"type":"text","text":"a\nb\nc\n"}]},"isError":false,"durationMs":14}"""));
        Assert.Equal(["    ✗ 2.5s: make: *** [test] Error 1"], RunView.Render(
            """{"type":"tool_execution_end","toolName":"bash","result":{"content":[{"type":"text","text":"\nmake: *** [test] Error 1\nmore"}]},"isError":true,"durationMs":2500}"""));
    }

    [Fact]
    public void The_models_words_and_tokens_show_but_not_the_system_prompt_or_streaming()
    {
        var said = RunView.Render(
            """{"type":"message_end","message":{"role":"assistant","content":[{"type":"text","text":"There are 11 entries."},{"type":"toolCall","name":"bash"}],"usage":{"input":800,"output":49,"cacheRead":100,"cacheWrite":0,"cost":{"total":0.0021}},"stopReason":"stop"}}""");
        Assert.Equal(["  “ There are 11 entries.", "    · tokens in 900, out 49, $0.0021"], said);

        Assert.Empty(RunView.Render("""{"type":"message_end","message":{"role":"system","content":"SYSTEM PROMPT"}}"""));
        Assert.Empty(RunView.Render("""{"type":"message_end","message":{"role":"user","content":[{"type":"text","text":"THE PROMPT"}]}}"""));
        Assert.Empty(RunView.Render("""{"type":"message_update","assistantMessageEvent":{"type":"text_delta","delta":"x"}}"""));
        Assert.Empty(RunView.Render("not json"));
        Assert.Equal(["  ■ the model is done"], RunView.Render("""{"type":"agent_end","messages":[]}"""));
    }

    [Fact]
    public void A_long_answer_shows_its_first_lines_and_a_provider_error_its_cause()
    {
        var text = string.Join("\\n", Enumerable.Range(1, 9).Select(i => $"line {i}"));
        var lines = RunView.Render($$$"""{"type":"message_end","message":{"role":"assistant","content":[{"type":"text","text":"{{{text}}}"}]}}""");
        Assert.Equal(RunView.TextLines + 1, lines.Count);
        Assert.Equal("    … 3 more line(s)", lines[^1]);

        var failed = RunView.Render("""{"type":"message_end","message":{"role":"assistant","content":[],"usage":{"input":0,"output":0},"stopReason":"error","errorMessage":"429 rate limit"}}""");
        Assert.Equal(["    · tokens in 0, out 0, error: 429 rate limit"], failed);
    }

    // model and tool output is untrusted for a terminal
    [Fact]
    public void Escape_sequences_are_removed_secrets_masked_and_lines_cut()
    {
        var token = "ghp_" + new string('a', 36);
        var shown = RunView.Render($$$"""{"type":"tool_execution_start","toolName":"bash","args":{"command":"\u001b]0;pwned\u0007echo {{{token}}} {{{new string('x', 400)}}}"}}""").Single();

        Assert.DoesNotContain('\u001b', shown);
        Assert.DoesNotContain('\u0007', shown);
        Assert.DoesNotContain(token, shown, StringComparison.Ordinal);
        Assert.True(shown.Length <= RunView.Width + "  → bash: ".Length);
        Assert.EndsWith("…", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void The_header_names_the_run()
    {
        var line = RunView.Render("""{"type":"factory_run","ts":"2026-12-10T15:00:00+00:00","product":"shop","issue":9,"role":"developer","model":"claude-code/claude-opus-5-5","attempt":2,"trace_id":"t1"}""").Single();

        Assert.Contains("shop #9 developer, claude-code/claude-opus-5-5, attempt 2, trace t1", line, StringComparison.Ordinal);
    }

    [Fact]
    public void The_header_says_who_started_the_run_and_its_revision()   // ADR-041
    {
        var rev = new string('c', 64);
        var line = RunView.Render($$"""{"type":"factory_run","ts":"2026-12-10T15:00:00+00:00","product":"shop","issue":9,"role":"developer","model":"m","attempt":1,"started_by":"command","revision":"{{rev}}"}""").Single();

        Assert.Contains("attempt 1, started by command, revision cccccccccccc", line, StringComparison.Ordinal);
    }

    // ---------- the files ----------

    [Fact]
    public void Each_run_gets_a_file_with_its_header_and_only_the_newest_stay()
    {
        var clock = new Clock { Now = DateTimeOffset.Parse("2026-12-10T15:00:00Z", System.Globalization.CultureInfo.InvariantCulture) };
        var files = new RunFiles(Path.Combine(_tmp, "runs"), clock);

        var first = files.Start("shop", 9, "developer", "m", 1, "t1");
        for (var i = 0; i < RunFiles.Keep + 2; i++)
        {
            clock.Now += TimeSpan.FromSeconds(1);
            files.Start("shop", 9, "developer", "m", 2, null);
        }

        Assert.Equal(RunFiles.Keep, files.Runs().Count);
        Assert.False(File.Exists(first));
        Assert.Equal(files.Runs()[^1], files.Newest());
        Assert.Contains("\"type\":\"factory_run\"", File.ReadAllText(files.Newest()!), StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(files.Newest()!));   // prompts and tool output
        }
    }

    [Fact]
    public void The_last_run_of_an_issue_at_work_is_read_however_many_runs_started_after_it()
    {
        // on 2026-12-22 the panel said "reviewer runs" on job-radar #246 while its developer ran: eight newer runs hid that run's file
        var clock = new Clock { Now = DateTimeOffset.Parse("2026-12-22T20:00:00Z", System.Globalization.CultureInfo.InvariantCulture) };
        var files = new RunFiles(Path.Combine(_tmp, "runs"), clock);
        string Start(string product, int issue, string role)
        {
            clock.Now += TimeSpan.FromSeconds(1);
            return files.Start(product, issue, role, "m", 1, null);
        }

        Start("job-radar", 246, "reviewer");
        var developer = Start("job-radar", 246, "developer");
        Start("job-radar", 2460, "refiner");
        Start("factory-self", 246, "refiner");
        Start("job-radar-246", 7, "refiner");
        var newest = new[] { Start("job-radar", 283, "plan_critic"), Start("job-radar", 291, "developer") };

        Assert.Equal([developer, .. newest], files.Newest(2, [("job-radar", 246), ("job-radar", 291), ("job-radar", 999)]));
        Assert.Equal(newest, files.Newest(2, []));
    }

    [Fact]
    public async Task Pis_output_reaches_the_file_line_by_line_and_the_run_still_gets_all_of_it()
    {
        var files = new RunFiles(Path.Combine(_tmp, "runs"));
        var path = files.Start("shop", 9, "developer", "m", 1, null);

        var all = await IncusAgentRunner.Tee(new StringReader("{\"type\":\"agent_start\"}\n{\"type\":\"agent_end\"}\n"), path, CancellationToken.None);

        Assert.Equal("{\"type\":\"agent_start\"}\n{\"type\":\"agent_end\"}\n", all);
        var lines = File.ReadAllLines(path);
        Assert.Equal(3, lines.Length);
        Assert.Equal("{\"type\":\"agent_end\"}", lines[2]);
    }

    [Fact]
    public async Task A_run_file_that_cant_be_written_never_fails_the_run()
    {
        var all = await IncusAgentRunner.Tee(new StringReader("a\nb\n"), Path.Combine(_tmp, "no", "such", "dir", "run.jsonl"), CancellationToken.None);

        Assert.Equal("a\nb\n", all);
    }
}
