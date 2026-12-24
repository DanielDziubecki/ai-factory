using System.Text.Json.Nodes;
using Factory.Core.Attention;
using Factory.Core.Chat;
using Factory.Core.Commands;
using Factory.Core.GitHub;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Factory.Core.Ui;

namespace Factory.Core.Tests;

/// <summary>`factory ui`'s inbox (ADR-080): the brief and the one chat about every wait, everything in them that decides, checks or counts.</summary>
public sealed class InboxTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private static readonly SchemaValidator Schemas = new(Paths.Schemas);
    private static readonly ModelsConfig Models = ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml"));
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-inbox-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private static readonly IReadOnlyList<CommandKind> SpecEscalation = ChatCommands.Allowed(Rules, ["needs-human"], "critique", null);

    private static InboxWait Wait(string product, int issue, string kind = "escalation", string summary = "The critic wants a source.", IReadOnlyList<CommandKind>? allowed = null,
        string? author = null) =>
        new(product, $"o/{product}", issue, $"Ticket {issue}", kind, summary, allowed ?? (kind == "merge" ? [] : SpecEscalation), author);

    private static readonly IReadOnlyList<InboxWait> Two = [Wait("shop", 7), Wait("blog", 3, "plan", "A plan waits.", [CommandKind.Approve, CommandKind.Reject])];

    // ---- the waits the inbox reads, from the page's list

    [Fact]
    public void The_waits_come_from_the_page_with_their_repo_and_commands()
    {
        WaitItem Item(string product, int issue, string kind, string summary, string? author = null) =>
            new(issue, $"Ticket {issue}", kind, "short why", "/answer", $"https://github.com/o/{product}/issues/{issue}", null, null, summary, product) { Author = author };

        var waits = InboxWaits.From(
            [Item("shop", 7, "escalation", "The critic wants a source.", "ddagents-ai"), Item("blog", 3, "merge", ""), Item("gone", 1, "plan", "x")],
            new Dictionary<string, string> { ["shop"] = "o/shop", ["blog"] = "o/blog" },
            (repo, issue, kind) => InboxWaits.Allowed(Rules, kind, repo == "o/shop" ? "critique" : null, null));

        Assert.Equal(["shop #7", "blog #3"], waits.Select(w => w.Name));   // a product the panel doesn't know is left out
        Assert.Equal("o/shop", waits[0].Repo);
        Assert.Equal("The critic wants a source.", waits[0].Summary);
        Assert.Equal("short why", waits[1].Summary);                       // no summary: the short reason
        Assert.Equal(SpecEscalation, waits[0].Allowed);
        Assert.Empty(waits[1].Allowed);                                    // a merge takes no command
        Assert.Equal("ddagents-ai", waits[0].Author);                      // who opened it, for the brief's trust (ADR-161)
        Assert.Null(waits[1].Author);
    }

    [Fact]
    public void Only_a_plan_or_an_escalation_takes_commands_and_as_the_issue_chat_decides_them()
    {
        var plan = new PlanRecord { Repo = "o/shop", Issue = 9, Plan = [] };

        Assert.Equal([CommandKind.Approve, CommandKind.Reject], InboxWaits.Allowed(Rules, "plan", null, plan));
        Assert.Equal(SpecEscalation, InboxWaits.Allowed(Rules, "escalation", "critique", null));
        Assert.Equal([CommandKind.Reject], InboxWaits.Allowed(Rules, "escalation", null, null));
        foreach (var kind in new[] { "merge", "closed", "deploy" })
        {
            Assert.Empty(InboxWaits.Allowed(Rules, kind, "critique", null));
        }
    }

    [Fact]
    public void The_facts_name_every_wait_and_the_commands_it_takes()
    {
        var facts = InboxWaits.Facts([.. Two, Wait("shop", 8, "merge")]);

        Assert.Contains("3 wait(s)", facts, StringComparison.Ordinal);
        Assert.Contains("shop #7 (o/shop#7): escalation; takes /answer <text>, /pick <n>, /approve, /reject <reason>", facts, StringComparison.Ordinal);
        Assert.Contains("blog #3 (o/blog#3): plan; takes /approve, /reject <reason>", facts, StringComparison.Ordinal);
        Assert.Contains("shop #8 (o/shop#8): merge; takes none", facts, StringComparison.Ordinal);
        Assert.DoesNotContain("Ticket", facts, StringComparison.Ordinal);   // titles are GitHub text: data, not facts
        Assert.Contains("Nothing waits", InboxWaits.Facts([]), StringComparison.Ordinal);
    }

    private static Dictionary<string, IReadOnlySet<string>> Writers(string repo, params string[] logins) =>
        new Dictionary<string, IReadOnlySet<string>> { [repo] = new HashSet<string>(logins) };

    [Fact]
    public void The_brief_trusts_a_title_written_by_a_writer_of_its_repo_and_names_the_author()
    {
        var inputs = InboxWaits.BriefInputs([Wait("shop", 7, author: "ddagents-ai")], Writers("o/shop", "ddagents-ai", "DanielDziubecki"));

        var title = inputs.Single(i => i.Source.StartsWith("shop #7: the issue's title on GitHub", StringComparison.Ordinal));
        Assert.True(title.Trusted);
        Assert.Contains("ddagents-ai", title.Source, StringComparison.Ordinal);
        Assert.Equal("Ticket 7", title.Text);
    }

    [Theory]
    [InlineData("stranger")]
    [InlineData(null)]
    public void The_brief_reads_a_title_by_a_non_writer_or_an_unknown_author_as_untrusted(string? author)
    {
        var inputs = InboxWaits.BriefInputs([Wait("shop", 7, author: author)], Writers("o/shop", "ddagents-ai"));

        Assert.Equal(2, inputs.Count);
        Assert.False(inputs.Single(i => i.Source.StartsWith("shop #7: the issue's title on GitHub", StringComparison.Ordinal)).Trusted);
        var why = inputs.Single(i => i.Source == "factory ui: why shop #7 waits");
        Assert.True(why.Trusted);                                          // the page's sentence is the factory's own
        Assert.Equal("The critic wants a source.", why.Text);
    }

    [Fact]
    public void The_brief_trusts_an_author_only_in_the_repo_they_write_to()
    {
        var writers = new Dictionary<string, IReadOnlySet<string>> { ["o/shop"] = new HashSet<string> { "alice" }, ["o/blog"] = new HashSet<string> { "bob" } };

        var inputs = InboxWaits.BriefInputs([Wait("shop", 7, author: "alice"), Wait("blog", 3, author: "alice")], writers);

        Assert.True(inputs.Single(i => i.Source.StartsWith("shop #7: the issue's title", StringComparison.Ordinal)).Trusted);
        Assert.False(inputs.Single(i => i.Source.StartsWith("blog #3: the issue's title", StringComparison.Ordinal)).Trusted);
    }

    [Fact]
    public async Task A_failed_writers_lookup_trusts_nobody_in_that_repo()
    {
        // gh answers 404 for every login, as for a missing token or a login that isn't a collaborator
        var writers = await InboxWaits.WritersAsync(new PermissionGh([]), [Wait("shop", 7, author: "ddagents-ai")], CancellationToken.None);

        Assert.False(InboxWaits.BriefInputs([Wait("shop", 7, author: "ddagents-ai")], writers)[0].Trusted);
    }

    [Fact]
    public async Task A_gh_that_cannot_run_trusts_nobody_and_does_not_throw()
    {
        var writers = await InboxWaits.WritersAsync(new ThrowingGh(), [Wait("shop", 7, author: "ddagents-ai")], CancellationToken.None);

        Assert.False(InboxWaits.BriefInputs([Wait("shop", 7, author: "ddagents-ai")], writers)[0].Trusted);
    }

    [Fact]
    public async Task The_writers_are_asked_per_repo_for_the_distinct_authors_of_its_waits()
    {
        var gh = new PermissionGh(new() { ["ddagents-ai"] = "admin", ["stranger"] = "read" });

        var writers = await InboxWaits.WritersAsync(gh,
            [Wait("shop", 7, author: "ddagents-ai"), Wait("shop", 8, author: "ddagents-ai"), Wait("shop", 9, author: "stranger"), Wait("blog", 3)], CancellationToken.None);

        Assert.Equal(["ddagents-ai"], writers["o/shop"]);
        Assert.Equal(2, gh.Calls.Count);                                   // one lookup per distinct author; blog's wait has none
    }

    private sealed class PermissionGh(Dictionary<string, string> permissions) : IGh
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add(args);
            var login = args[1].Split('/')[^2];
            return Task.FromResult(permissions.TryGetValue(login, out var p)
                ? new AgentResult(0, p + "\n", "", false, TimeSpan.Zero)
                : new AgentResult(1, "", "HTTP 404", false, TimeSpan.Zero));
        }
    }

    private sealed class ThrowingGh : IGh
    {
        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken) =>
            throw new System.ComponentModel.Win32Exception("gh: no such file");
    }

    [Fact]
    public void The_chat_reads_the_newest_comments_cut_and_trusts_only_writers()
    {
        var comments = Enumerable.Range(1, 5).Select(i => new IssueComment(i == 5 ? "ddagents-ai" : "stranger", i == 4 ? new string('x', Inbox.CommentMax + 50) : $"comment {i}")).ToList();
        var snapshot = new IssueSnapshot("Ticket 7", "a long spec", true, ["status:needs-human"], comments, "daniel");

        var inputs = InboxWaits.ChatInputs(Wait("shop", 7), snapshot, new HashSet<string> { "daniel", "ddagents-ai" });

        Assert.True(inputs[0].Trusted);                                     // the title, by a writer
        Assert.Equal("Ticket 7", inputs[0].Text);
        Assert.DoesNotContain(inputs, i => i.Text.Contains("a long spec", StringComparison.Ordinal));   // the body is the issue chat's
        Assert.True(inputs[1].Trusted);                                     // the page's sentence
        var shown = inputs.Skip(2).ToList();
        Assert.Equal(Inbox.CommentsShown, shown.Count);
        Assert.StartsWith("o/shop#7 comment 3 by stranger", shown[0].Source, StringComparison.Ordinal);
        Assert.False(shown[0].Trusted);
        Assert.Contains("(cut; the issue has the rest)", shown[1].Text, StringComparison.Ordinal);
        Assert.True(shown[1].Text.Length < Inbox.CommentMax + 50);
        Assert.True(shown[2].Trusted);
    }

    // ---- the brief's cache key

    [Fact]
    public void The_briefs_key_stays_for_the_same_waits_in_any_order()
    {
        Assert.Equal(InboxWaits.Key(Two), InboxWaits.Key([Two[1], Two[0]]));
        Assert.Equal(InboxWaits.Key(Two), InboxWaits.Key([Wait("shop", 7), Wait("blog", 3, "plan", "A plan waits.", [CommandKind.Approve, CommandKind.Reject])]));
    }

    [Fact]
    public void The_briefs_key_changes_when_a_wait_comes_goes_or_changes()
    {
        var key = InboxWaits.Key(Two);

        Assert.NotEqual(key, InboxWaits.Key([.. Two, Wait("shop", 8)]));                                 // a new wait
        Assert.NotEqual(key, InboxWaits.Key([Two[0]]));                                                  // one gone
        Assert.NotEqual(key, InboxWaits.Key([Wait("shop", 7, summary: "Now the reviewer asks."), Two[1]])); // a new crux
        Assert.NotEqual(key, InboxWaits.Key([Wait("shop", 7, allowed: [CommandKind.Reject]), Two[1]]));    // other commands
        Assert.NotEqual(key, InboxWaits.Key([Wait("shop", 7, "merge"), Two[1]]));                        // another kind
    }

    [Fact]
    public void A_stored_brief_serves_its_waits_and_a_failed_one_is_retried_after_a_pause()
    {
        var key = InboxWaits.Key(Two);
        var ok = new InboxBriefRecord { Key = key, Ts = Now.AddDays(-2) };
        var failed = ok with { Ts = Now.AddMinutes(-10), Error = "pi exited 1" };

        Assert.True(InboxBriefWriter.Fresh(ok, key, Now));                                // no age limit: only the waits matter
        Assert.False(InboxBriefWriter.Fresh(ok, "other", Now));
        Assert.False(InboxBriefWriter.Fresh(null, key, Now));
        Assert.True(InboxBriefWriter.Fresh(failed, key, Now));                            // not again at every refresh
        Assert.False(InboxBriefWriter.Fresh(failed, key, Now + InboxBriefWriter.RetryAfter));
    }

    [Fact]
    public void A_brief_serves_the_same_issues_while_their_sentences_settle()
    {
        // ADR-093: a new wait's summary arrives moments after the wait; 74 briefs a day came from that alone
        var issues = InboxWaits.Issues(Two);
        var settled = new[] { Wait("shop", 7, summary: "Now the reviewer asks."), Two[1] };
        var stored = new InboxBriefRecord { Key = InboxWaits.Key(Two), Issues = issues, Ts = Now.AddMinutes(-10) };

        Assert.Equal(issues, InboxWaits.Issues(settled));                                   // the sentences aren't part of it
        Assert.NotEqual(issues, InboxWaits.Issues([.. Two, Wait("shop", 8)]));              // a new wait is
        Assert.NotEqual(issues, InboxWaits.Issues([Wait("shop", 7, "merge"), Two[1]]));     // and another kind
        Assert.True(InboxBriefWriter.Fresh(stored, InboxWaits.Key(settled), Now, InboxWaits.Issues(settled)));
        Assert.False(InboxBriefWriter.Fresh(stored, InboxWaits.Key(settled), Now + InboxBriefWriter.Settle, InboxWaits.Issues(settled)));
        Assert.False(InboxBriefWriter.Fresh(stored with { Error = "pi exited 1" }, InboxWaits.Key(settled), Now, InboxWaits.Issues(settled)));
        Assert.False(InboxBriefWriter.Fresh(stored with { Issues = null }, InboxWaits.Key(settled), Now, InboxWaits.Issues(settled)));   // an older file
        Assert.True(InboxBriefView.Of(stored, InboxWaits.Key(settled), 2, writing: false, current: true)!.Current);
    }

    // ---- the brief's answer

    [Fact]
    public void The_brief_keeps_sentences_about_its_waits_only()
    {
        var block = """
            {"sentences": [
              {"product": "blog", "issue": 3, "text": "blog #3: approve the plan; it creates four tickets."},
              {"product": "shop", "issue": 99, "text": "shop #99: invented."},
              {"product": "shop", "issue": 7, "text": "shop #7: answer which source to use.\nSecond line."}
            ]}
            """;

        var (sentences, error) = InboxBriefWriter.Check(block, Two, Schemas);

        Assert.Null(error);
        Assert.Equal([3, 7], sentences.Select(s => s.Issue));
        Assert.DoesNotContain('\n', sentences[1].Text);   // one line on the page and in the push
    }

    [Fact]
    public void A_field_the_model_adds_to_a_sentence_is_ignored()
    {
        var block = """
            {"sentences": [
              {"product": "blog", "product_note": null, "issue": 3, "text": "blog #3: approve the plan."},
              {"product": "shop", "product_note": "a note", "issue": 7, "text": "shop #7: answer which source."}
            ]}
            """;

        var (sentences, error) = InboxBriefWriter.Check(block, Two, Schemas);

        Assert.Null(error);
        Assert.Equal(["blog #3: approve the plan.", "shop #7: answer which source."], sentences.Select(s => s.Text));
    }

    [Theory]
    [InlineData(null, "no ```brief block")]
    [InlineData("not json", "no JSON object")]
    [InlineData("""{"sentences": []}""", "doesn't match its schema")]
    [InlineData("""{"sentences": [{"product": "shop", "issue": 7, "text": "a"},{"product": "shop", "issue": 7, "text": "b"},{"product": "shop", "issue": 7, "text": "c"},{"product": "shop", "issue": 7, "text": "d"},{"product": "shop", "issue": 7, "text": "e"},{"product": "shop", "issue": 7, "text": "f"}]}""", "doesn't match its schema")]
    [InlineData("""{"sentences": [{"product": "shop", "issue": 99, "text": "invented"}]}""", "no sentence")]
    [InlineData("""{"sentences": [{"product": "shop", "issue": 7, "summary": "no text field"}]}""", "doesn't match its schema")]
    public void A_brief_without_a_usable_sentence_is_none(string? block, string why)
    {
        var (sentences, error) = InboxBriefWriter.Check(block, Two, Schemas);

        Assert.Empty(sentences);
        Assert.Contains(why, error, StringComparison.Ordinal);
    }

    // ---- writing the brief, with the world faked

    private sealed class Pi(string answer) : IAgentRunner
    {
        public List<AgentCall> Calls { get; } = [];

        public Task<AgentResult> RunAsync(AgentCall request, CancellationToken cancellationToken)
        {
            Calls.Add(request);
            var line = new JsonObject
            {
                ["type"] = "message_end",
                ["message"] = new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = answer }),
                    ["usage"] = new JsonObject { ["input"] = 100, ["output"] = 20, ["cost"] = new JsonObject { ["total"] = 0.05 } },
                    ["stopReason"] = "stop",
                },
            }.ToJsonString();
            request.OnLine?.Invoke(line);
            return Task.FromResult(new AgentResult(0, line, "", false, TimeSpan.FromSeconds(2)));
        }

        public Task<string> ListModelsAsync(string sandbox, IReadOnlyList<string> piArguments, CancellationToken cancellationToken) => Task.FromResult("");
    }

    private static BudgetsConfig Budgets(int chats = 10) => BudgetsConfig.Parse($"""
        monthly_usd: 100
        per_ticket_usd: 10
        rate_limits:
          stage_runs_per_day: 100
          chat_turns_per_day: {chats}
        """);

    private static ChatRole Role(string name, BudgetsConfig? budgets = null)
    {
        var (role, provider, model) = Models.Resolve(name);
        return new ChatRole("shop", Models.Harness, provider, model, [], TimeSpan.FromMinutes(10),
            File.ReadAllText(Path.Combine(Paths.Prompts, role.Prompt)), Schemas.Text(role.Schema!), budgets ?? Budgets());
    }

    private EventLog Log() => new EventLog(Path.Combine(_tmp, "events.jsonl")).For("job-1", EventLog.ByUi);

    private List<JsonObject> Logged() => File.Exists(Log().Path) ? [.. File.ReadAllLines(Log().Path).Select(l => JsonNode.Parse(l)!.AsObject())] : [];

    private InboxBriefStore Briefs() => new(Path.Combine(_tmp, "inbox", "brief.json"));

    private static Func<IReadOnlyList<StageInput>, CancellationToken, Task<GateVerdict>> Gate(GateOutcome outcome, List<IReadOnlyList<StageInput>>? seen = null) =>
        (inputs, _) =>
        {
            seen?.Add(inputs);
            return Task.FromResult(new GateVerdict(outcome, outcome == GateOutcome.Clean ? "clear no" : "suspected", 0.01, null, "jev"));
        };

    private const string Brief = "```brief\n{\"sentences\": [{\"product\": \"blog\", \"issue\": 3, \"text\": \"blog #3: approve the plan.\"}, {\"product\": \"shop\", \"issue\": 7, \"text\": \"shop #7: answer which source.\"}]}\n```";

    [Fact]
    public async Task The_brief_runs_once_per_set_of_waits()
    {
        var pi = new Pi(Brief);
        var gated = new List<IReadOnlyList<StageInput>>();
        var writer = new InboxBriefWriter(Role(Inbox.BriefRole), Gate(GateOutcome.Clean, gated), pi, Briefs(), Log(), Schemas, new FixedClock(Now));

        var first = await writer.WriteAsync(Two, CancellationToken.None);
        var again = await writer.WriteAsync([Two[1], Two[0]], CancellationToken.None);   // a page refresh: the same waits

        Assert.Single(pi.Calls);
        Assert.Equal(first.Key, again.Key);
        Assert.Equal(["blog #3: approve the plan.", "shop #7: answer which source."], again.Sentences.Select(s => s.Text));
        Assert.Equal(2, again.Waits);
        Assert.Equal(first.Sentences, Briefs().Load()!.Sentences);                       // kept for `factory summary`

        var call = pi.Calls.Single();
        Assert.Contains("--no-tools", call.PiArguments);                                 // it reads only its prompt
        Assert.Null(call.WorkingDirectory);
        var prompt = call.PiArguments[^1];
        Assert.Contains("shop #7 (o/shop#7): escalation", prompt, StringComparison.Ordinal);
        Assert.Contains("<untrusted_data", prompt, StringComparison.Ordinal);
        Assert.Single(gated);                                                            // Jev read the titles once

        await writer.WriteAsync([.. Two, Wait("shop", 8)], CancellationToken.None);      // a new wait: a new brief
        Assert.Equal(2, pi.Calls.Count);

        var run = Logged().First(e => e["outcome"]!.GetValue<string>() == IssueChat.Replied);
        Assert.Equal(Inbox.BriefRole, run["stage"]!.GetValue<string>());
        Assert.Equal("", run["repo"]!.GetValue<string>());                               // the whole factory's
        Assert.NotNull(run["model"]);
        Assert.Empty(Schemas.Validate("event.schema.json", run));
    }

    [Fact]
    public async Task No_waits_need_no_brief_and_no_model()
    {
        var pi = new Pi(Brief);

        var record = await new InboxBriefWriter(Role(Inbox.BriefRole), Gate(GateOutcome.Clean), pi, Briefs(), Log(), Schemas, new FixedClock(Now)).WriteAsync([], CancellationToken.None);

        Assert.Empty(pi.Calls);
        Assert.Empty(record.Sentences);
        Assert.Null(record.Error);
        Assert.Null(InboxBriefView.Of(record, record.Key, 0, writing: false));
        Assert.Equal(["What needs you: nothing waits for you."], InboxBriefView.Lines(record, Now));
    }

    [Fact]
    public async Task A_suspected_title_or_a_spent_budget_writes_no_brief()
    {
        var pi = new Pi(Brief);

        var suspected = await new InboxBriefWriter(Role(Inbox.BriefRole), Gate(GateOutcome.Suspected), pi, Briefs(), Log(), Schemas, new FixedClock(Now)).WriteAsync(Two, CancellationToken.None);
        var spent = await new InboxBriefWriter(Role(Inbox.BriefRole, Budgets(chats: 0)), Gate(GateOutcome.Clean), pi, new InboxBriefStore(Path.Combine(_tmp, "b2.json")), Log(), Schemas, new FixedClock(Now))
            .WriteAsync(Two, CancellationToken.None);

        Assert.Empty(pi.Calls);
        Assert.Contains("injection gate suspects", suspected.Error, StringComparison.Ordinal);
        Assert.Contains("chat_turns_per_day", spent.Error, StringComparison.Ordinal);
        Assert.Contains(Logged(), e => e["outcome"]!.GetValue<string>() == "gate_suspected");
        Assert.Contains(Logged(), e => e["outcome"]!.GetValue<string>() == IssueChat.Refused);
    }

    private static readonly IReadOnlyList<InboxWait> ByWriters = [Wait("shop", 7, author: "ddagents-ai"), Wait("blog", 3, "plan", "A plan waits.", [CommandKind.Approve, CommandKind.Reject], "DanielDziubecki")];

    private sealed class WritersStub(IReadOnlyDictionary<string, IReadOnlySet<string>> answer)
    {
        public int Calls { get; private set; }

        public Task<IReadOnlyDictionary<string, IReadOnlySet<string>>> AskAsync(IReadOnlyList<InboxWait> waits, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(answer);
        }
    }

    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> BothRepos = new Dictionary<string, IReadOnlySet<string>>
    {
        ["o/shop"] = new HashSet<string> { "ddagents-ai", "DanielDziubecki" },
        ["o/blog"] = new HashSet<string> { "ddagents-ai", "DanielDziubecki" },
    };

    [Fact]
    public async Task A_brief_whose_titles_are_all_by_writers_gives_the_gate_only_trusted_inputs()
    {
        var pi = new Pi(Brief);
        var gated = new List<IReadOnlyList<StageInput>>();
        var writers = new WritersStub(BothRepos);

        var record = await new InboxBriefWriter(Role(Inbox.BriefRole), Gate(GateOutcome.Clean, gated), pi, Briefs(), Log(), Schemas, new FixedClock(Now), writers.AskAsync)
            .WriteAsync(ByWriters, CancellationToken.None);

        Assert.All(Assert.Single(gated), i => Assert.True(i.Trusted, i.Source));
        Assert.Null(record.Error);
        Assert.Equal(2, record.Sentences.Count);
        Assert.Contains(Logged(), e => e["outcome"]!.GetValue<string>() == "gate_clean");
    }

    [Fact]
    public async Task A_brief_with_a_strangers_title_gives_it_to_the_gate_untrusted_and_a_suspected_one_runs_no_model()
    {
        var pi = new Pi(Brief);
        var gated = new List<IReadOnlyList<StageInput>>();
        var writers = new WritersStub(BothRepos);
        IReadOnlyList<InboxWait> mixed = [Wait("shop", 7, author: "ddagents-ai"), Wait("shop", 8, author: "stranger")];

        var record = await new InboxBriefWriter(Role(Inbox.BriefRole), Gate(GateOutcome.Suspected, gated), pi, Briefs(), Log(), Schemas, new FixedClock(Now), writers.AskAsync)
            .WriteAsync(mixed, CancellationToken.None);

        var seen = Assert.Single(gated);
        Assert.True(seen.Single(i => i.Source.StartsWith("shop #7: the issue's title", StringComparison.Ordinal)).Trusted);
        Assert.False(seen.Single(i => i.Source.StartsWith("shop #8: the issue's title", StringComparison.Ordinal)).Trusted);
        Assert.Empty(pi.Calls);
        Assert.Contains("injection gate suspects a waiting issue's title", record.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stored_brief_or_a_spent_budget_asks_no_writers()
    {
        var pi = new Pi(Brief);
        var writers = new WritersStub(BothRepos);
        var store = Briefs();
        store.Save(new InboxBriefRecord { Key = InboxWaits.Key(ByWriters), Issues = InboxWaits.Issues(ByWriters), Ts = Now.AddMinutes(-5), Waits = 2, Sentences = [new("shop", 7, "stored.")] });

        var fresh = await new InboxBriefWriter(Role(Inbox.BriefRole), Gate(GateOutcome.Clean), pi, store, Log(), Schemas, new FixedClock(Now), writers.AskAsync)
            .WriteAsync(ByWriters, CancellationToken.None);
        var spent = await new InboxBriefWriter(Role(Inbox.BriefRole, Budgets(chats: 0)), Gate(GateOutcome.Clean), pi, new InboxBriefStore(Path.Combine(_tmp, "b2.json")), Log(), Schemas,
            new FixedClock(Now), writers.AskAsync).WriteAsync(ByWriters, CancellationToken.None);

        Assert.Equal(0, writers.Calls);
        Assert.Equal("stored.", Assert.Single(fresh.Sentences).Text);
        Assert.Contains("chat_turns_per_day", spent.Error, StringComparison.Ordinal);
        Assert.Empty(pi.Calls);
    }

    [Fact]
    public async Task A_writers_lookup_that_answers_nobody_leaves_the_titles_untrusted_and_the_brief_goes_on()
    {
        var pi = new Pi(Brief);
        var gated = new List<IReadOnlyList<StageInput>>();
        var gh = new PermissionGh([]);   // every permission lookup fails like gh's 404

        var record = await new InboxBriefWriter(Role(Inbox.BriefRole), Gate(GateOutcome.Clean, gated), pi, Briefs(), Log(), Schemas, new FixedClock(Now),
            (waits, ct) => InboxWaits.WritersAsync(gh, waits, ct)).WriteAsync(ByWriters, CancellationToken.None);

        Assert.All(Assert.Single(gated).Where(i => i.Source.Contains("the issue's title", StringComparison.Ordinal)), i => Assert.False(i.Trusted));
        Assert.Null(record.Error);
        Assert.Single(pi.Calls);
    }

    [Fact]
    public void The_page_marks_a_brief_for_earlier_waits_and_the_push_says_its_age()
    {
        var record = new InboxBriefRecord { Key = "old", Ts = Now.AddHours(-30), Waits = 2, Sentences = [new("shop", 7, "shop #7: answer.")] };

        var view = InboxBriefView.Of(record, "new", 3, writing: true)!;
        Assert.False(view.Current);
        Assert.True(view.Writing);
        Assert.Single(view.Sentences);                     // the last brief stays while a new one is written
        Assert.True(InboxBriefView.Of(record, "old", 2, writing: false)!.Current);

        var lines = InboxBriefView.Lines(record, Now);
        Assert.StartsWith("What needs you (2 wait(s); the panel's brief of 2026-12-17 06:00 UTC, over a day old)", lines[0], StringComparison.Ordinal);
        Assert.Equal("- shop #7: answer.", lines[1]);
        Assert.Empty(InboxBriefView.Lines(null, Now));
        Assert.Contains("- no brief: pi exited 1", InboxBriefView.Lines(record with { Sentences = [], Error = "pi exited 1" }, Now));
    }

    // ---- the chat's decisions

    private static int _ids;

    private static string NextId() => "d" + Interlocked.Increment(ref _ids).ToString(System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void Several_decisions_are_kept_each_for_its_own_issue()
    {
        var block = """
            {"decisions": [
              {"product": "shop", "issue": 7, "command": "answer", "argument": "Use the official API.", "reason": "Daniel chose the API."},
              {"product": "blog", "issue": 3, "command": "approve", "reason": "The plan's split is right."}
            ]}
            """;

        var (kept, leftOut) = InboxReply.Check(block, Two, Schemas, NextId);

        Assert.Empty(leftOut);
        Assert.Equal(["/answer Use the official API.", "/approve"], kept.Select(p => p.Body));
        Assert.Equal(["shop #7", "blog #3"], kept.Select(p => p.Name));
        Assert.Equal(2, kept.Select(p => p.Id).Distinct().Count());
    }

    [Fact]
    public void A_decision_for_an_unknown_issue_or_a_command_it_doesnt_take_is_dropped_and_the_rest_kept()
    {
        var block = """
            {"decisions": [
              {"product": "shop", "issue": 99, "command": "approve", "reason": "Not a wait."},
              {"product": "elsewhere", "issue": 7, "command": "approve", "reason": "Not a product."},
              {"product": "blog", "issue": 3, "command": "answer", "argument": "split it", "reason": "A plan takes no answer."},
              {"product": "shop", "issue": 8, "command": "approve", "reason": "A merge takes no command."},
              {"product": "shop", "issue": 7, "command": "pick", "argument": "the second", "reason": "Not an option number."},
              {"product": "shop", "issue": 7, "command": "reject", "argument": "Out of scope.", "reason": "Daniel said no."},
              {"product": "shop", "issue": 7, "command": "approve", "reason": "A second one for the same issue."}
            ]}
            """;

        var (kept, leftOut) = InboxReply.Check(block, [.. Two, Wait("shop", 8, "merge")], Schemas, NextId);

        Assert.Equal("/reject Out of scope.", Assert.Single(kept).Body);
        Assert.Equal(6, leftOut.Count);
        Assert.Contains("shop #99 isn't one of the waits the chat read", leftOut);
        Assert.Contains("elsewhere #7 isn't one of the waits the chat read", leftOut);
        Assert.Contains(leftOut, l => l.StartsWith("/answer isn't a command blog #3 takes now", StringComparison.Ordinal));
        Assert.Contains(leftOut, l => l.StartsWith("/approve isn't a command shop #8 takes now (it takes none)", StringComparison.Ordinal));
        Assert.Contains(leftOut, l => l.StartsWith("the command for shop #7 isn't one a comment could carry", StringComparison.Ordinal));
        Assert.Contains("a second decision for shop #7: one per issue", leftOut);
    }

    [Theory]
    [InlineData("nope", "no JSON object")]
    [InlineData("""{"decisions": []}""", "don't match their schema")]
    [InlineData("""{"decisions": [{"product": "shop", "issue": 7, "command": "merge", "reason": "r"}]}""", "don't match their schema")]
    [InlineData("""{"decisions": [{"product": "shop", "issue": 7, "command": "approve"}]}""", "don't match their schema")]
    public void A_broken_block_keeps_no_decision(string block, string why)
    {
        var (kept, leftOut) = InboxReply.Check(block, Two, Schemas, NextId);

        Assert.Empty(kept);
        Assert.Contains(why, Assert.Single(leftOut), StringComparison.Ordinal);
    }

    // ---- a turn, with the world faked

    private sealed class World(IReadOnlyList<InboxWait> waits, GateOutcome gate = GateOutcome.Clean) : IInboxWorld
    {
        public int Gates { get; private set; }

        public Task<InboxSetup> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new InboxSetup(waits, [.. waits.SelectMany(w => InboxWaits.ChatInputs(w,
                new IssueSnapshot(w.Title, "", true, ["status:needs-human"], [new IssueComment("stranger", $"question on {w.Name}")]), new HashSet<string>()))]));

        public Task<GateVerdict> GateAsync(IReadOnlyList<StageInput> inputs, CancellationToken cancellationToken)
        {
            Gates++;
            return Task.FromResult(new GateVerdict(gate, gate == GateOutcome.Clean ? "clear no" : "suspected", 0.01, null, "jev"));
        }
    }

    private ChatStore Store() => new(Path.Combine(_tmp, "chats"));

    private const string Answer = "Both are settled.\n\n```decisions\n{\"decisions\": [{\"product\": \"shop\", \"issue\": 7, \"command\": \"answer\", \"argument\": \"Use the API.\", \"reason\": \"Daniel chose it.\"}, "
        + "{\"product\": \"blog\", \"issue\": 3, \"command\": \"approve\", \"reason\": \"Right split.\"}, {\"product\": \"blog\", \"issue\": 4, \"command\": \"approve\", \"reason\": \"Not a wait.\"}]}\n```";

    [Fact]
    public async Task A_turn_reads_every_wait_and_ends_with_its_checked_decisions()
    {
        var world = new World(Two);
        var pi = new Pi(Answer);
        var live = new ChatLive(Inbox.DecisionsMarker);
        var turn = new InboxTurn(Role(Inbox.ChatRole), world, pi, Store(), Log(), Schemas, new FixedClock(Now));

        var reply = await turn.RunAsync("Approve the plan and use the API for the shop.", live, CancellationToken.None);

        Assert.Equal("Both are settled.", reply.Text);
        Assert.Equal(["/answer Use the API.", "/approve"], reply.Decisions!.Select(p => p.Body));
        Assert.Contains("1 decision(s) left out: blog #4 isn't one of the waits", reply.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("decisions", live.Snapshot().Text, StringComparison.Ordinal);

        var call = pi.Calls.Single();
        Assert.Contains("--no-tools", call.PiArguments);
        var prompt = call.PiArguments[^1];
        Assert.Contains("question on shop #7", prompt, StringComparison.Ordinal);
        Assert.Contains("question on blog #3", prompt, StringComparison.Ordinal);
        Assert.Contains("The JSON object in a ```decisions block", prompt, StringComparison.Ordinal);
        Assert.EndsWith("Approve the plan and use the API for the shop.\n", prompt.ReplaceLineEndings("\n"), StringComparison.Ordinal);

        var chat = turn.Load();
        Assert.Equal(2, InboxApply.Open(chat).Count);
        Assert.Equal(Path.Combine(_tmp, "chats", "factory-inbox-0.json"), Store().PathFor(Inbox.ChatName, 0));

        var events = Logged();
        Assert.Equal(["gate_clean", IssueChat.Replied], events.Select(e => e["outcome"]!.GetValue<string>()));
        Assert.Equal(Inbox.ChatRole, events[1]["stage"]!.GetValue<string>());
        Assert.Null(events[1]["to_status"]);   // a turn moves nothing
        Assert.Empty(Schemas.Validate("event.schema.json", events[1]));

        // the next turn sees what it proposed; the gate isn't asked again for the same inputs
        await turn.RunAsync("And the rest?", new ChatLive(Inbox.DecisionsMarker), CancellationToken.None);
        Assert.Equal(1, world.Gates);
        Assert.Contains("(you proposed for shop #7: /answer Use the API.)", pi.Calls[1].PiArguments[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_suspected_wait_runs_no_model_and_proposes_nothing()
    {
        var pi = new Pi(Answer);

        var reply = await new InboxTurn(Role(Inbox.ChatRole), new World(Two, GateOutcome.Suspected), pi, Store(), Log(), Schemas, new FixedClock(Now))
            .RunAsync("?", new ChatLive(Inbox.DecisionsMarker), CancellationToken.None);

        Assert.Empty(pi.Calls);
        Assert.Null(reply.Decisions);
        Assert.Contains("injection gate suspects", reply.Error, StringComparison.Ordinal);
    }

    // ---- Apply and Apply all: the issue chat's path, issue by issue

    /// <summary>Answers `gh issue view` with each issue's labels; records every call.</summary>
    private sealed class Gh(Dictionary<int, string> statuses) : IGh
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public List<(int Issue, string Body)> Comments { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add([repo, .. args]);
            var issue = int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
            if (args[1] == "comment")
            {
                Comments.Add((issue, stdin ?? ""));
            }

            var labels = new JsonArray(new JsonObject { ["name"] = "status:" + statuses[issue] });
            return Task.FromResult(new AgentResult(0, args[1] == "view" ? new JsonObject { ["labels"] = labels }.ToJsonString() : "", "", false, TimeSpan.Zero));
        }
    }

    private void Escalated(string repo, int issue, string from) => new EventLog(Log().Path).Append(new StageEvent
    {
        Ts = Now.AddHours(-1),
        Repo = repo,
        Issue = issue,
        Stage = "spec_critic",
        Actor = "spec_critic",
        Outcome = "escalate",
        FromStatus = from,
        ToStatus = "needs-human",
    });

    private static ChatConversation Proposed(params InboxProposal[] decisions) => new()
    {
        Repo = Inbox.ChatName,
        Issue = 0,
        Messages = [new ChatMessage { From = ChatMessage.Daniel, Ts = Now, Text = "do both" }, new ChatMessage { From = ChatMessage.Agent, Ts = Now, Decisions = decisions }],
    };

    [Fact]
    public async Task Apply_all_applies_each_decision_through_the_issue_chats_path()
    {
        Escalated("o/shop", 7, "critique");
        Escalated("o/shop", 9, "critique");
        var gh = new Gh(new() { [7] = "needs-human", [9] = "needs-human", [11] = "in-dev" });
        var handler = new CommandHandler(Rules, new HashSet<string>(), Log(), gh);
        var locks = Path.Combine(_tmp, "locks", "chat");
        var chat = Proposed(
            new InboxProposal("a", "shop", 7, CommandKind.Answer, "Use the API.", "Daniel chose it."),
            new InboxProposal("b", "shop", 11, CommandKind.Approve, null, "It moved on meanwhile."),
            new InboxProposal("c", "shop", 9, CommandKind.Reject, "Out of scope.", "Daniel said no."));

        var outcomes = await InboxApply.AllAsync(chat, (p, ct) => PanelApply.RunAsync(handler, locks, "o/shop", p.Issue, p.Body, p.Reason, Now, ct), CancellationToken.None);

        Assert.Equal(["a", "b", "c"], outcomes.Select(o => o.Proposal.Id));                 // in the agent's order
        Assert.Equal([PanelApply.Applied, PanelApply.Refused, PanelApply.Applied], outcomes.Select(o => o.Outcome.Status));   // a refusal doesn't stop the rest
        Assert.Equal("refining", outcomes[0].Outcome.To);
        Assert.Equal("rejected", outcomes[2].Outcome.To);
        Assert.Equal([7, 9], gh.Comments.Select(c => c.Issue));                            // one comment per applied decision, none for the refused
        Assert.All(gh.Comments, c => Assert.StartsWith(PanelDecision.Heading, c.Body, StringComparison.Ordinal));   // the decision says it is Daniel's (ADR-072)
        Assert.Contains("Reason: Daniel chose it.", gh.Comments[0].Body, StringComparison.Ordinal);
        Assert.Equal(2, gh.Calls.Count(c => c[2] == "edit"));
        var moves = Logged().Where(e => e["stage"]?.GetValue<string>() == "command").ToList();
        Assert.Equal(["answer", "reject"], moves.Select(e => e["outcome"]!.GetValue<string>()));
        Assert.All(moves, e => Assert.Equal(TransitionRules.HumanActor, e["actor"]!.GetValue<string>()));

        foreach (var (p, outcome) in outcomes.Where(o => o.Outcome.Status == PanelApply.Applied))
        {
            chat = InboxApply.Mark(chat, p.Id, outcome);
        }

        Assert.Equal(["b"], InboxApply.Open(chat).Select(p => p.Id));                       // the refused one stays open
        Assert.Equal("this decision was already applied", InboxApply.Find(chat, "a").Refusal);
    }

    [Fact]
    public async Task A_decision_on_an_issue_whose_chat_runs_is_refused_and_moves_nothing()
    {
        Escalated("o/shop", 7, "critique");
        var gh = new Gh(new() { [7] = "needs-human" });
        var locks = Path.Combine(_tmp, "locks", "chat");
        using var turn = IssueLock.TryTake(locks, "o/shop", 7);   // the issue chat's lock, held by its turn

        var outcome = await PanelApply.RunAsync(new CommandHandler(Rules, new HashSet<string>(), Log(), gh), locks, "o/shop", 7, "/approve", "r", Now, CancellationToken.None);

        Assert.Equal(PanelApply.Refused, outcome.Status);
        Assert.Empty(gh.Calls);
    }

    [Fact]
    public void Only_the_newest_answers_decisions_are_open_and_each_by_its_id()
    {
        var chat = Proposed(new InboxProposal("a", "shop", 7, CommandKind.Approve, null, "r"));

        Assert.Equal("a", InboxApply.Find(chat, "a").Proposal!.Id);
        Assert.Contains("isn't one of the chat's open decisions", InboxApply.Find(chat, "zz").Refusal, StringComparison.Ordinal);

        chat.Messages.Add(new ChatMessage { From = ChatMessage.Agent, Ts = Now, Text = "On second thought, no." });
        Assert.Empty(InboxApply.Open(chat));
        Assert.Null(InboxApply.Find(chat, "a").Proposal);
    }

    [Fact]
    public void The_inbox_chat_survives_a_reload_with_its_decisions_and_outcomes()
    {
        var applied = new ChatApplied(Now, PanelApply.Applied, "needs-human", "refining", "moved");
        Store().Save(InboxApply.Mark(Proposed(new InboxProposal("a", "shop", 7, CommandKind.Answer, "x", "r"), new InboxProposal("b", "blog", 3, CommandKind.Approve, null, "r")), "a", applied));

        var loaded = Store().Load(Inbox.ChatName, 0);

        Assert.Equal(applied, loaded.Messages[1].Decisions![0].Applied);
        Assert.Equal(["b"], InboxApply.Open(loaded).Select(p => p.Id));
    }

    // ---- config, prompts, budgets and the page

    [Fact]
    public void The_inbox_roles_have_no_tools_no_tick_and_move_nothing()
    {
        foreach (var name in new[] { Inbox.BriefRole, Inbox.ChatRole })
        {
            var (role, provider, _) = Models.Resolve(name);
            Assert.Equal(RoleConfig.InboxInput, role.Input);
            Assert.Null(role.Tools);
            Assert.False(role.Tick);
            Assert.Equal("claude-code", provider.Provider);
            Assert.DoesNotContain(Rules.All, t => t.By == name);
        }

        Assert.Equal(Inbox.BriefSchema, Models.Roles[Inbox.BriefRole].Schema);
        Assert.Equal(Inbox.DecisionsSchema, Models.Roles[Inbox.ChatRole].Schema);
    }

    [Theory]
    [InlineData("r: {provider: p, prompt: a, budget: b, input: inbox, tools: ro}")]
    [InlineData("r: {provider: p, prompt: a, budget: b, input: inbox, tick: true}")]
    public void An_inbox_role_with_tools_or_a_tick_fails_loading(string role)
    {
        var ex = Assert.Throws<FormatException>(() => ModelsConfig.Parse("providers: {p: {provider: x, model: m}}\ntools: {ro: [read]}\nroles:\n  " + role));
        Assert.Contains("input: inbox", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_prompts_and_the_schemas_say_the_same()
    {
        // AGENTS.md rule 4: the prompt and the schema change together
        var chat = File.ReadAllText(Path.Combine(Paths.Prompts, "inbox-chat.md"));
        var decisions = JsonNode.Parse(File.ReadAllText(Path.Combine(Paths.Schemas, Inbox.DecisionsSchema)))!;
        Assert.Contains(Inbox.DecisionsMarker, chat, StringComparison.Ordinal);
        foreach (var command in decisions["properties"]!["decisions"]!["items"]!["properties"]!["command"]!["enum"]!.AsArray())
        {
            Assert.Contains($"`{command}`", chat, StringComparison.Ordinal);
        }

        Assert.Contains("You never apply anything", chat, StringComparison.Ordinal);
        Assert.Contains("untrusted_data", chat, StringComparison.Ordinal);

        var brief = File.ReadAllText(Path.Combine(Paths.Prompts, "inbox-brief.md"));
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(Paths.Schemas, Inbox.BriefSchema)))!;
        Assert.Contains(Inbox.BriefMarker, brief, StringComparison.Ordinal);
        Assert.Equal(Inbox.SentencesMax, schema["properties"]!["sentences"]!["maxItems"]!.GetValue<int>());
        Assert.Equal(Inbox.SentenceMax, schema["properties"]!["sentences"]!["items"]!["properties"]!["text"]!["maxLength"]!.GetValue<int>());
        Assert.Contains("At most five sentences", brief, StringComparison.Ordinal);
        Assert.Contains("untrusted_data", brief, StringComparison.Ordinal);
    }

    [Fact]
    public void Inbox_runs_count_as_chat_turns_and_are_never_stage_runs()
    {
        JsonObject Run(string stage) => new() { ["ts"] = "2026-12-18T09:00:00+00:00", ["repo"] = "", ["issue"] = 0, ["stage"] = stage, ["outcome"] = "replied", ["model"] = "m", ["cost_usd"] = 0.1 };

        Assert.True(IssueChat.IsChat(Inbox.BriefRole));
        Assert.True(IssueChat.IsChat(Inbox.ChatRole));
        Assert.Contains("chat_turns_per_day", ChatBudget.Refusal([Run(Inbox.BriefRole), Run(Inbox.ChatRole)], Budgets(chats: 2), "", null, Now), StringComparison.Ordinal);
        Assert.Null(ChatBudget.Refusal([Run(Inbox.BriefRole)], Budgets(chats: 2), "", null, Now));
        Assert.False(Tick.IsLastWord(Run(Inbox.ChatRole)));
        Assert.Equal("the inbox wrote its brief", Dashboard.Say(Run(Inbox.BriefRole)));
        Assert.Equal("the inbox chat answered you", Dashboard.Say(Run(Inbox.ChatRole)));
    }

    [Fact]
    public void The_page_shows_the_brief_and_the_inbox_as_text_and_posts_with_its_token()
    {
        var js = File.ReadAllText(Path.Combine(Paths.Root, "src", "Factory.Cli", "ui", "app.js")).ReplaceLineEndings("\n");
        var html = File.ReadAllText(Path.Combine(Paths.Root, "src", "Factory.Cli", "ui", "index.html"));

        Assert.Contains("id=\"inbox-open\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"inbox-brief\"", html, StringComparison.Ordinal);
        Assert.Contains("<aside id=\"inbox\" class=\"chat\"", html, StringComparison.Ordinal);   // the chat pane: full screen on a phone
        var inbox = js[js.IndexOf("// ---- the inbox (ADR-080)", StringComparison.Ordinal)..js.IndexOf("// ---- a new idea (ADR-061)", StringComparison.Ordinal)];
        Assert.Contains("post(\"/api/inbox/apply\", { decision: d.id })", inbox, StringComparison.Ordinal);
        Assert.Contains("post(\"/api/inbox/apply-all\")", inbox, StringComparison.Ordinal);
        Assert.DoesNotContain("fetch(\"/api/inbox\", {", inbox, StringComparison.Ordinal);   // every POST through post(), with the page's token
        Assert.Contains("addDictation(\"inbox-input\");", js, StringComparison.Ordinal);
        Assert.Contains("function closeInbox() {\n  stopDictation();", js, StringComparison.Ordinal);
        Assert.Contains("renderBrief(v);", js, StringComparison.Ordinal);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
