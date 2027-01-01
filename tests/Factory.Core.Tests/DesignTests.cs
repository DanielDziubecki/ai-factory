using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Xunit;

namespace Factory.Core.Tests;

// Tests for the UX designer stage (ADR-063): the config that gives one role an MCP server and every
// other role none, Pi's arguments, the tokens as files, what a designer may leave in its worktree,
// the comment Daniel approves, the moves (design → needs-human → ready, and back to design on
// /answer), the approved design in the event log, the scheduler's routing of area:ui tickets, and
// the developer's branch starting from the approved design. No sandbox, git or GitHub: fakes record
// every command.

public sealed class DesignTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);
    private static readonly ModelsConfig Models = ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml"));
    private static readonly SchemaValidator Schemas = new(Paths.Schemas);
    private static readonly ProductRegistration Product = new("shop", ["o/shop"]);
    private static readonly string Base = new('a', 40);
    private static readonly string Head = new('b', 40);
    private static readonly string Design = new('d', 40);

    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-design-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private string EventsPath => Path.Combine(_tmp, "events.jsonl");

    private static AgentResult Ok(string stdout = "") => new(0, stdout, "", false, TimeSpan.Zero);

    private static AgentResult Exit(int code, string stderr = "") => new(code, "", stderr, false, TimeSpan.Zero);

    /// <summary>A valid designer output for issue 7: one screen, its tokens, one reference.</summary>
    private static JsonObject Output(string screen = "digest.html", string referenceUrl = "https://www.awwwards.com/sites/quiet-letters") => new()
    {
        ["design_brief"] = string.Concat(Enumerable.Repeat("A calm editorial digest: a warm paper background, one ink-blue accent, generous rhythm. ", 4)),
        ["references"] = new JsonArray(new JsonObject
        {
            ["title"] = "Quiet [Letters]",
            ["url"] = referenceUrl,
            ["takeaway"] = "a serif display size against a small sans body",
        }),
        ["tokens"] = new JsonObject
        {
            ["color"] = new JsonObject { ["paper"] = "#f6f1e7", ["ink"] = "#1d1b18", ["accent"] = "#2346a0" },
            ["font"] = new JsonObject { ["display"] = "Georgia, 'Times New Roman', serif", ["body"] = "system-ui, sans-serif" },
            ["font_size"] = new JsonObject { ["sm"] = "0.875rem", ["xl"] = "2.5rem" },
            ["font_weight"] = new JsonObject { ["bold"] = "700" },
            ["line_height"] = new JsonObject { ["body"] = "1.5" },
            ["space"] = new JsonObject { ["sm"] = "8px", ["md"] = "16px", ["lg"] = "32px" },
            ["radius"] = new JsonObject { ["card"] = "12px" },
        },
        ["screens"] = new JsonArray(new JsonObject { ["file"] = screen, ["title"] = "Daily digest", ["purpose"] = "Five offers with reasons" }),
        ["brief"] = "An editorial digest with a warm paper look and one blue accent. Approve it, or say what to change.",
        ["injection_suspected"] = false,
    };

    // --- config ---

    [Fact]
    public void The_ux_designer_writes_files_runs_nothing_and_has_the_awwwards_lookup_tools_only()
    {
        var (role, _, _) = Models.Resolve("ux_designer");

        Assert.Equal(StageWorkspace.Design, Models.WorkspaceOf(role));
        Assert.Equal("design.schema.json", role.Schema);
        Assert.DoesNotContain("bash", Models.Tools[role.Tools!]);
        Assert.Equal(["awwwards"], role.Mcp);
        var tools = Models.McpToolsOf(role);
        Assert.Contains("mcp__awwwards__search_sites", tools);
        // the tools that open any URL or a browser are never offered (no private-network block by default)
        foreach (var never in new[] { "capture_live_site", "analyze_stack", "audit_url", "analyze_bundle", "build_project", "verify_build", "shortlist_references" })
        {
            Assert.DoesNotContain(McpServerConfig.ToolName("awwwards", never), tools);
        }
    }

    [Fact]
    public void Only_the_designer_has_an_mcp_server_or_the_design_workspace()
    {
        Assert.Single(Models.Roles, r => r.Value.Mcp.Count > 0);
        Assert.Single(Models.Roles, r => Models.WorkspaceOf(r.Value) == StageWorkspace.Design);
        Assert.Empty(Models.McpToolsOf(Models.Roles["developer"]));
    }

    private const string Base_ = """
        providers: {p: {provider: x, model: m}}
        tools: {designer: [read, write], dev: [read, bash], ro: [read]}
        mcp_servers:
          web: {command: /usr/bin/node, args: [/opt/s.js], tools: [look]}
        """;

    [Theory]
    [InlineData("r: {provider: p, prompt: a, budget: b, input: issue, tools: dev, mcp: [web]}", "only a role with `workspace: design`")]
    [InlineData("r: {provider: p, prompt: a, budget: b, input: issue, tools: designer, workspace: design, mcp: [nope]}", "isn't in `mcp_servers`")]
    [InlineData("r: {provider: p, prompt: a, budget: b, input: issue, tools: dev, workspace: design}", "may only read and write files")]
    [InlineData("r: {provider: p, prompt: a, budget: b, input: pr, tools: ro, workspace: design}", "the only one is `design`")]
    [InlineData("r: {provider: p, prompt: a, budget: b, input: issue, workspace: design}", "the only one is `design`")]
    [InlineData("r: {provider: p, prompt: a, budget: b, input: issue, tools: designer, workspace: studio}", "the only one is `design`")]
    public void A_role_that_misuses_mcp_or_the_design_workspace_fails_loading(string role, string message)
    {
        var ex = Assert.Throws<FormatException>(() => ModelsConfig.Parse(Base_ + "\nroles:\n  " + role));
        Assert.Contains(message, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("node", "[/opt/s.js]", "[look]", "absolute command")]
    [InlineData("/usr/bin/node", "[~/s.js]", "[look]", "absolute command")]
    [InlineData("/usr/bin/node", "[/opt/s.js]", "[]", "needs `tools`")]
    [InlineData("/usr/bin/node", "[/opt/s.js]", "[Look-Up]", "needs `tools`")]
    [InlineData("/usr/bin/node", "[/opt/s.js]", "[look], fresh: [/tmp/x]", "may empty only folders under")]
    [InlineData("/usr/bin/node", "[/opt/s.js]", "[look], fresh: [/home/agent/.cache/]", "may empty only folders under")]
    [InlineData("/usr/bin/node", "[/opt/s.js]", "[look], fresh: [/home/agent/.cache/../.ssh]", "may empty only folders under")]
    public void An_mcp_server_needs_an_absolute_command_and_named_tools(string command, string args, string tools, string message)
    {
        var yaml = $"providers: {{p: {{provider: x, model: m}}}}\nmcp_servers:\n  web: {{command: {command}, args: {args}, tools: {tools}}}\n";
        var ex = Assert.Throws<FormatException>(() => ModelsConfig.Parse(yaml));
        Assert.Contains(message, ex.Message, StringComparison.Ordinal);
    }


    [Fact]
    public void The_designer_gets_no_pictures_from_awwwards()
    {
        // the server labels every thumbnail image/jpeg, PNGs too, and the model's API refuses such a run
        var aw = Models.McpServers["awwwards"];
        Assert.Equal("1", aw.Env["AWWWARDS_MCP_IMAGE_MAX_BYTES"]);
        Assert.Equal(["/home/agent/.cache/awwwards-mcp/images"], aw.Fresh);
    }

    // --- Pi's arguments ---

    [Fact]
    public void The_designer_loads_pi_s_mcp_support_explicitly_ignores_project_files_and_lists_its_mcp_tools()
    {
        var (role, provider, model) = Models.Resolve("ux_designer");
        var args = PiArguments.For(Models.Harness, provider, model, Models.Tools[role.Tools!], "p", Models.McpToolsOf(role)).ToList();

        var mcp = args.IndexOf("builtin:mcp");
        Assert.True(mcp > 0);
        Assert.Equal("--extension", args[mcp - 1]);
        Assert.Contains("--no-approve", args);
        Assert.DoesNotContain("--no-mcp", args);
        Assert.Contains("--no-extensions", args);   // the isolation stays (ADR-018)
        var tools = args[args.IndexOf("--tools") + 1].Split(',');
        Assert.Equal(["read", "grep", "find", "ls", "write", "edit"], tools.Take(6));
        Assert.All(tools.Skip(6), t => Assert.StartsWith("mcp__awwwards__", t, StringComparison.Ordinal));
        Assert.Equal("p", args[^1]);
    }

    [Fact]
    public void Every_other_role_runs_with_mcp_off()
    {
        foreach (var (name, role) in Models.Roles.Where(r => r.Key != "ux_designer"))
        {
            var (_, provider, model) = Models.Resolve(name);
            var args = PiArguments.For(Models.Harness, provider, model, role.Tools is { } set ? Models.Tools[set] : null, "p", Models.McpToolsOf(role));

            Assert.Contains("--no-mcp", args);
            Assert.DoesNotContain("builtin:mcp", args);
            Assert.DoesNotContain(args, a => a.Contains("mcp__", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Mcp_tools_without_the_role_s_own_tool_list_are_refused()
    {
        var (_, provider, model) = Models.Resolve("ux_designer");
        Assert.Throws<ArgumentException>(() => PiArguments.For(Models.Harness, provider, model, null, "p", ["mcp__awwwards__search_sites"]));
    }

    [Fact]
    public void The_mcp_config_holds_only_the_role_s_servers_with_every_unlisted_tool_hidden()
    {
        var json = JsonNode.Parse(DesignTools.McpJson(Models, Models.Roles["ux_designer"]))!.AsObject();

        var servers = json["mcpServers"]!.AsObject();
        Assert.Equal(["awwwards"], servers.Select(s => s.Key));
        var aw = servers["awwwards"]!.AsObject();
        Assert.Equal("/usr/bin/node", aw["command"]!.GetValue<string>());
        Assert.Equal("hidden", aw["exposure"]!.GetValue<string>());
        Assert.Equal(Models.McpServers["awwwards"].Tools, aw["toolExposure"]!.AsObject().Select(t => t.Key));
        Assert.All(aw["toolExposure"]!.AsObject(), t => Assert.Equal("direct", t.Value!.GetValue<string>()));
        Assert.Null(aw["env"]!["AWWWARDS_AUTO_UPDATE"]);   // the server never updates itself (npm install -g)
    }

    [Fact]
    public void The_designer_s_revision_holds_its_mcp_config_and_pinned_tools_and_no_other_role_s_does()
    {
        var designer = Revision.For(Paths, "ux_designer", []).Parts.Select(p => p.Name).ToList();
        var developer = Revision.For(Paths, "developer", []).Parts.Select(p => p.Name).ToList();

        Assert.Contains("models.yml:mcp_servers", designer);
        Assert.Contains("design/package-lock.json", designer);
        Assert.Contains("design/screenshot.mjs", designer);
        Assert.DoesNotContain(developer, p => p.Contains("mcp", StringComparison.Ordinal) || p.StartsWith("design/", StringComparison.Ordinal));
    }

    // --- the screenshots ---

    [Fact]
    public void Screenshots_run_in_the_pinned_image_without_a_network_and_read_only()
    {
        var command = DesignTools.ShotsCommand("/home/agent/work/shop-7/design/issue-7", "/home/agent/work/shop-7/design/issue-7/screens");
        var script = command[2];

        Assert.Equal("sh", command[0]);
        Assert.Contains("--network none", script, StringComparison.Ordinal);
        Assert.Contains("\"$1:/design:ro\"", script, StringComparison.Ordinal);
        Assert.Contains("\"$3:/tools:ro\"", script, StringComparison.Ordinal);
        Assert.DoesNotContain("/home/agent", script, StringComparison.Ordinal);   // paths are arguments, never spliced in
        Assert.Equal(DesignTools.Image, command[^1]);
        Assert.Matches("^sha256:[0-9a-f]{64}$", DesignTools.Image);
    }

    [Fact]
    public void The_design_tools_are_pinned_exactly_with_a_lockfile()
    {
        var folder = Path.Combine(Paths.Root, "factory", "design");
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "package.json")))!;
        foreach (var (_, version) in package["dependencies"]!.AsObject())
        {
            Assert.Matches("^[0-9]+\\.[0-9]+\\.[0-9]+$", version!.GetValue<string>());
        }

        var lockfile = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "package-lock.json")))!["packages"]!.AsObject();
        Assert.All(lockfile.Where(p => p.Key.Length > 0), p => Assert.StartsWith("sha512-", p.Value!["integrity"]!.GetValue<string>(), StringComparison.Ordinal));
        Assert.Equal("1.66.0", lockfile["node_modules/playwright-core"]!["version"]!.GetValue<string>());   // matches the image's browsers
        Assert.All(DesignTools.Files, f => Assert.True(File.Exists(Path.Combine(folder, f)), f));
    }

    // --- tokens ---

    [Fact]
    public void Tokens_become_css_custom_properties_in_a_fixed_order()
    {
        var css = DesignTokens.Css(Output()["tokens"]!.AsObject(), 7);

        Assert.Contains(":root {", css, StringComparison.Ordinal);
        Assert.Contains("  --color-accent: #2346a0;", css, StringComparison.Ordinal);
        Assert.Contains("  --font-display: Georgia, 'Times New Roman', serif;", css, StringComparison.Ordinal);
        Assert.Contains("  --space-lg: 32px;", css, StringComparison.Ordinal);
        Assert.True(css.IndexOf("--color-", StringComparison.Ordinal) < css.IndexOf("--space-", StringComparison.Ordinal));
        Assert.EndsWith("}\n", css, StringComparison.Ordinal);
        Assert.Equal(["color", "font", "font_size", "font_weight", "line_height", "space", "radius"],
            JsonNode.Parse(DesignTokens.Json(Output()["tokens"]!.AsObject()))!.AsObject().Select(g => g.Key));
    }

    [Theory]
    [InlineData("accent", "#fff; } body { background: url(x)")]
    [InlineData("accent", "red\n}")]
    [InlineData("accent", "</style><script>")]
    [InlineData("Accent;", "#ffffff")]
    [InlineData("a b", "#ffffff")]
    public void A_token_that_could_break_out_of_its_declaration_is_refused(string name, string value)
    {
        var tokens = new JsonObject { ["color"] = new JsonObject { [name] = value } };

        Assert.Throws<FormatException>(() => DesignTokens.Css(tokens, 7));
    }

    // --- what the designer may leave in its worktree ---

    private static string Status(params string[] entries) => string.Join('\0', entries) + "\0";

    [Fact]
    public void New_flat_mockup_files_naming_every_screen_pass()
    {
        var status = Status("?? design/issue-7/mockup/digest.html", "?? design/issue-7/mockup/styles.css", "?? design/issue-7/mockup/logo.svg");

        Assert.Null(DesignCheck.Changes(status, "1200 digest.html\n300 styles.css\n", "design/issue-7", ["digest.html"]));
    }

    [Theory]
    [InlineData(" M src/Api/Program.cs", "may only add files under")]
    [InlineData("?? design/issue-8/mockup/x.html", "may only add files under")]
    [InlineData("?? .pi/mcp.json", "may only add files under")]
    [InlineData("?? design/issue-7/brief.md", "may only add files under")]
    [InlineData("?? design/issue-7/mockup/img/x.svg", "flat HTML, CSS and SVG")]
    [InlineData("?? design/issue-7/mockup/app.js", "flat HTML, CSS and SVG")]
    [InlineData("?? design/issue-7/mockup/photo.png", "flat HTML, CSS and SVG")]
    public void Anything_but_new_mockup_files_fails(string extra, string message)
    {
        var status = Status("?? design/issue-7/mockup/digest.html", extra);

        Assert.Contains(message, DesignCheck.Changes(status, "", "design/issue-7", ["digest.html"]), StringComparison.Ordinal);
    }

    [Fact]
    public void No_mockup_too_many_files_a_large_file_or_a_missing_screen_fail()
    {
        Assert.Contains("wrote no mockup", DesignCheck.Changes("", "", "design/issue-7", ["digest.html"]), StringComparison.Ordinal);
        var many = Status([.. Enumerable.Range(0, 13).Select(i => $"?? design/issue-7/mockup/p{i}.css")]);
        Assert.Contains("at most 12", DesignCheck.Changes(many, "", "design/issue-7", []), StringComparison.Ordinal);
        var one = Status("?? design/issue-7/mockup/digest.html");
        Assert.Contains("larger than 200 kB", DesignCheck.Changes(one, "250000 digest.html\n", "design/issue-7", ["digest.html"]), StringComparison.Ordinal);
        Assert.Contains("`empty.html`", DesignCheck.Changes(one, "", "design/issue-7", ["digest.html", "empty.html"]), StringComparison.Ordinal);
    }

    // --- the schema ---

    [Fact]
    public void A_good_design_output_matches_its_schema()
    {
        Assert.Empty(Schemas.Validate("design.schema.json", Output()));
    }

    [Fact]
    public void The_schema_refuses_a_reference_off_awwwards_a_raw_token_value_and_no_screen_without_an_escalation()
    {
        Assert.NotEmpty(Schemas.Validate("design.schema.json", Output(referenceUrl: "https://evil.example/awwwards.com")));

        var bad = Output();
        bad["tokens"]!["color"]!["accent"] = "red; } body {";
        Assert.NotEmpty(Schemas.Validate("design.schema.json", bad));

        var none = Output();
        none["screens"] = new JsonArray();
        Assert.NotEmpty(Schemas.Validate("design.schema.json", none));
    }

    // --- the comment Daniel approves ---

    [Fact]
    public void The_comment_shows_the_screenshots_at_the_design_s_commit_and_says_how_to_decide()
    {
        var comment = DesignMarkdown.ForReview(Output(), "o/shop", 7, Head, "trace-1");

        Assert.StartsWith("## Design for review", comment, StringComparison.Ordinal);
        Assert.Contains($"https://raw.githubusercontent.com/o/shop/{Head}/design/issue-7/screens/digest-desktop.png", comment, StringComparison.Ordinal);
        Assert.Contains($"https://raw.githubusercontent.com/o/shop/{Head}/design/issue-7/screens/digest-mobile.png", comment, StringComparison.Ordinal);
        Assert.Contains("`--color-accent`", comment, StringComparison.Ordinal);
        Assert.Contains("[Quiet (Letters)](https://www.awwwards.com/sites/quiet-letters)", comment, StringComparison.Ordinal);
        Assert.Contains("/approve", comment, StringComparison.Ordinal);
        Assert.Contains("/answer", comment, StringComparison.Ordinal);
        Assert.Contains("`factory/7-design`", comment, StringComparison.Ordinal);
        Assert.Contains(OutputMarkdown.FooterStart("ux_designer"), comment, StringComparison.Ordinal);
    }

    [Fact]
    public void A_reference_off_awwwards_is_shown_as_text_never_as_a_link()
    {
        var output = Output(referenceUrl: "https://evil.example/x");

        var comment = DesignMarkdown.ForReview(output, "o/shop", 7, Head, null);

        Assert.DoesNotContain("evil.example", comment, StringComparison.Ordinal);
        Assert.Contains("- Quiet (Letters): ", comment, StringComparison.Ordinal);
    }

    [Fact]
    public void The_brief_file_names_the_tokens_and_the_screenshots()
    {
        var brief = DesignMarkdown.BriefFile(Output(), 7);

        Assert.StartsWith("# Design brief for #7", brief, StringComparison.Ordinal);
        Assert.Contains("tokens.css", brief, StringComparison.Ordinal);
        Assert.Contains("screens/digest-desktop.png", brief, StringComparison.Ordinal);
    }

    // --- the moves ---

    [Fact]
    public void The_design_rows_let_the_scheduler_the_designer_and_daniel_move_it()
    {
        Assert.True(Rules.Check("ready", "design", TransitionRules.SystemActor, Scheduler.DesignOn).Allowed);
        Assert.Equal("needs-human", Rules.Resolve("design", "ux_designer", "done").To);
        Assert.Equal("needs-human", Rules.Resolve("design", "ux_designer", "escalate").To);
        foreach (var stop in new[] { "checks_failed", "injection_suspected", "no_output", "ticket_budget_exceeded" })
        {
            Assert.Equal("needs-human", Rules.Resolve("design", TransitionRules.SystemActor, stop).To);
        }

        // Daniel's decision on a design: /approve → ready (the scheduler then takes it to in-dev), /answer → design again
        Assert.Equal("ready", Rules.Resolve("needs-human", TransitionRules.HumanActor, "approve", "design").To);
        Assert.Equal("design", Rules.Resolve("needs-human", TransitionRules.HumanActor, "answer", "design").To);
        Assert.Equal("rejected", Rules.Resolve("needs-human", TransitionRules.HumanActor, "reject", "design").To);
    }

    [Theory]
    [InlineData("in-review", "approve", null)]   // a reviewer's escalation still takes /answer, not /approve
    [InlineData("in-review", "answer", "in-dev")]
    [InlineData("in-dev", "answer", "in-dev")]
    [InlineData("critique", "approve", "ready")]
    [InlineData("critique", "answer", "refining")]
    [InlineData("refining", "answer", "refining")]
    public void The_design_rows_change_no_other_escalation_s_exits(string origin, string on, string? to)
    {
        Assert.Equal(to, Rules.Resolve("needs-human", TransitionRules.HumanActor, on, origin).To);
    }

    // --- the approved design in the event log ---

    private void Move(string from, string to, string actor = "system", string? head = null) =>
        new EventLog(EventsPath).Append(new StageEvent
        {
            Ts = DateTimeOffset.UtcNow,
            Repo = "o/shop",
            Issue = 7,
            Stage = actor == "human" ? "command" : "x",
            Actor = actor,
            Outcome = "o",
            FromStatus = from,
            ToStatus = to,
            HeadSha = head,
        });

    [Fact]
    public void A_design_is_approved_by_the_move_from_its_escalation_to_ready_and_is_the_commit_daniel_saw()
    {
        var reader = new EventReader(EventsPath);
        Move("ready", "design");
        Move("design", "needs-human", "ux_designer", Design);
        Assert.Null(reader.DesignOf("o/shop", 7));

        Move("needs-human", "ready", "human");

        Assert.Equal(Design, reader.DesignOf("o/shop", 7)!.Commit);
        Assert.Null(reader.DesignOf("o/shop", 8));
        Assert.Null(reader.DesignOf("o/other", 7));
    }

    [Fact]
    public void Changes_asked_undo_the_approval_and_the_next_design_is_the_one_approved()
    {
        var reader = new EventReader(EventsPath);
        Move("ready", "design");
        Move("design", "needs-human", "ux_designer", Design);
        Move("needs-human", "design", "human");
        Assert.Null(reader.DesignOf("o/shop", 7));

        Move("design", "needs-human", "ux_designer", Head);
        Move("needs-human", "ready", "human");

        Assert.Equal(Head, reader.DesignOf("o/shop", 7)!.Commit);
    }

    [Fact]
    public void Approving_a_designer_s_question_goes_on_without_a_design_and_a_spec_approval_is_no_design()
    {
        var reader = new EventReader(EventsPath);
        Move("critique", "needs-human", "spec_critic");
        Move("needs-human", "ready", "human");
        Assert.Null(reader.DesignOf("o/shop", 7));

        Move("ready", "design");
        Move("design", "needs-human", "ux_designer");   // escalated: no commit
        Move("needs-human", "ready", "human");

        var decision = reader.DesignOf("o/shop", 7);
        Assert.NotNull(decision);
        Assert.Null(decision.Commit);
    }

    [Fact]
    public void A_trial_runs_a_role_as_if_in_one_of_its_statuses_and_never_posts()
    {
        var stage = new IssueStage(Rules, IssueStageTests.Loops, new PostedCommentTests.Gh(), new EventLog(EventsPath));

        Assert.Equal("design", stage.TrialStatus("ux_designer", "design", post: false));
        Assert.Contains("never posts", Assert.Throws<InvalidOperationException>(() => stage.TrialStatus("ux_designer", "design", post: true)).Message, StringComparison.Ordinal);
        Assert.Contains("status:design", Assert.Throws<InvalidOperationException>(() => stage.TrialStatus("ux_designer", "in-dev", post: false)).Message, StringComparison.Ordinal);
    }

    // --- triage takes proposals in the tick (ADR-073) ---

    [Fact]
    public void Triage_moves_a_proposal_by_its_decision_and_says_so_in_its_comment()
    {
        var stage = new IssueStage(Rules, IssueStageTests.Loops, new PostedCommentTests.Gh(), new EventLog(EventsPath));
        static JsonObject Triage(string decision, int? duplicateOf = null) => new()
        {
            ["decision"] = decision,
            ["reason"] = "the breaker should count one issue once",
            ["duplicate_of"] = duplicateOf,
            ["proposed_type"] = "bug",
            ["proposed_risk"] = "high",
            ["injection_suspected"] = false,
        };

        var accepted = stage.Decide("o/shop", 7, "proposed", "triage", new StageResult(StageOutcome.Done, Triage("accept"), 1, null, null, null));
        var duplicate = stage.Decide("o/shop", 7, "proposed", "triage", new StageResult(StageOutcome.Done, Triage("duplicate", 3), 1, null, null, null));

        Assert.Equal(("accept", "planned"), (accepted.On, accepted.To));
        Assert.Equal(("duplicate", "rejected"), (duplicate.On, duplicate.To));
        var comment = OutputMarkdown.Render("triage", Triage("accept"), null);
        Assert.Contains("## Triage: accepted", comment, StringComparison.Ordinal);
        Assert.Contains("**Proposed risk:** high", comment, StringComparison.Ordinal);
        Assert.Contains("## Triage: duplicate of #3", OutputMarkdown.Render("triage", Triage("duplicate", 3), null), StringComparison.Ordinal);
    }

    // --- the spec labels a UI ticket ---

    [Fact]
    public void A_spec_that_touches_the_ui_labels_the_ticket_area_ui()
    {
        var stage = new IssueStage(Rules, IssueStageTests.Loops, new PostedCommentTests.Gh(), new EventLog(EventsPath));
        var ui = new JsonObject { ["touches_ui"] = true, ["injection_suspected"] = false };
        var plain = new JsonObject { ["touches_ui"] = false, ["injection_suspected"] = false };

        var labelled = stage.Decide("o/shop", 7, "refining", "refiner", new StageResult(StageOutcome.Done, ui, 1, null, null, null));
        var unlabelled = stage.Decide("o/shop", 7, "refining", "refiner", new StageResult(StageOutcome.Done, plain, 1, null, null, null));

        Assert.Equal("critique", labelled.To);
        Assert.Equal([Scheduler.UiLabel], labelled.Flags);
        Assert.Empty(unlabelled.Flags);
        Assert.Contains("Touches the UI", OutputMarkdown.Render("refiner", RefinedSpec(touchesUi: true), null), StringComparison.Ordinal);
        Assert.DoesNotContain("Touches the UI", OutputMarkdown.Render("refiner", RefinedSpec(touchesUi: false), null), StringComparison.Ordinal);
    }

    private static JsonObject RefinedSpec(bool touchesUi) => new()
    {
        ["problem"] = "p",
        ["acceptance_criteria"] = new JsonArray(new JsonObject { ["id"] = "AC1", ["given"] = "g", ["when"] = "w", ["then"] = "t" }),
        ["test_plan"] = new JsonArray(new JsonObject { ["covers"] = new JsonArray("AC1"), ["kind"] = "unit", ["description"] = "d" }),
        ["affected_areas"] = new JsonArray(),
        ["proposed_risk"] = "low",
        ["touches_ui"] = touchesUi,
        ["open_questions"] = new JsonArray(),
        ["injection_suspected"] = false,
    };

    [Fact]
    public void The_refined_spec_schema_takes_touches_ui()
    {
        Assert.Empty(Schemas.Validate("refined-spec.schema.json", RefinedSpec(touchesUi: true)));
        var wrong = RefinedSpec(touchesUi: true);
        wrong["touches_ui"] = "yes";
        Assert.NotEmpty(Schemas.Validate("refined-spec.schema.json", wrong));
    }

    // --- non-critical questions don't stop the work (ADR-087) ---

    private static JsonObject Question(string text, bool nonCritical) => new()
    {
        ["question"] = text,
        ["options"] = new JsonArray("Configured prices", "Live prices"),
        ["recommended"] = 1,
        ["why_it_matters"] = "It decides where the cost check reads prices.",
        ["non_critical"] = nonCritical,
    };

    private static JsonObject SpecWith(params JsonObject[] questions)
    {
        var spec = RefinedSpec(touchesUi: false);
        spec["open_questions"] = new JsonArray([.. questions]);
        spec["brief"] = "One choice is open.";
        return spec;
    }

    [Fact]
    public void Only_a_critical_question_stops_the_spec()
    {
        Assert.False(StageRunner.AsksAHuman(SpecWith(Question("Where do prices come from?", nonCritical: true))));
        Assert.True(StageRunner.AsksAHuman(SpecWith(Question("Where do prices come from?", nonCritical: true), Question("Drop the salary filter?", nonCritical: false))));
        Assert.True(StageRunner.AsksAHuman(SpecWith(Question("Drop the salary filter?", nonCritical: false))));
        Assert.False(StageRunner.AsksAHuman(RefinedSpec(touchesUi: false)));
        var unmarked = Question("q", nonCritical: false);
        unmarked.Remove("non_critical");
        Assert.True(StageRunner.AsksAHuman(SpecWith(unmarked)));   // no flag: it asks, as before
    }

    [Fact]
    public void A_spec_shows_the_options_the_factory_took_and_asks_nothing()
    {
        var comment = OutputMarkdown.Render("refiner", SpecWith(Question("Where do prices come from?", nonCritical: true)), null);
        Assert.Contains("### Decided without you", comment, StringComparison.Ordinal);
        Assert.Contains("- **Where do prices come from?** Taken: Configured prices.", comment, StringComparison.Ordinal);
        Assert.DoesNotContain("### Open questions", comment, StringComparison.Ordinal);
        Assert.DoesNotContain("/pick", comment, StringComparison.Ordinal);

        var asks = OutputMarkdown.Render("refiner", SpecWith(Question("Where do prices come from?", nonCritical: true), Question("Drop the salary filter?", nonCritical: false)), null);
        Assert.Contains("### Open questions", asks, StringComparison.Ordinal);   // one needs Daniel: he sees both
        Assert.DoesNotContain("Decided without you", asks, StringComparison.Ordinal);
    }

    // --- the scheduler routes area:ui tickets through design ---

    /// <summary>Answers `issue list` with issues "number:status[:label,label]"; records edits.</summary>
    private sealed class ListGh(params string[] issues) : IGh
    {
        public List<IReadOnlyList<string>> Edits { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            if (args[1] == "edit")
            {
                Edits.Add(args);
                return Task.FromResult(Ok());
            }

            var list = new JsonArray(issues.Select(i =>
            {
                var p = i.Split(':', 3);
                var labels = new JsonArray(new JsonObject { ["name"] = "status:" + p[1] });
                foreach (var label in p.Length > 2 ? p[2].Split(',') : [])
                {
                    labels.Add(new JsonObject { ["name"] = label });
                }

                return (JsonNode)new JsonObject { ["number"] = int.Parse(p[0], System.Globalization.CultureInfo.InvariantCulture), ["state"] = "OPEN", ["labels"] = labels };
            }).ToArray());
            return Task.FromResult(Ok(list.ToJsonString()));
        }
    }

    private async Task<IReadOnlyList<ScheduleDecision>> Schedule(ListGh gh, int wip = 2)
    {
        var store = new PlanStore(Path.Combine(_tmp, "plans"));
        var record = store.Create("o/shop", 5, Plans.Valid());
        var n = 100;
        foreach (var t in ApprovablePlan.Parse(record.Plan).Milestones.SelectMany(m => m.Tickets))
        {
            record.Tickets[t.Key] = n++;
        }

        store.Save(record);
        return await new Scheduler(Rules, store, gh, new EventLog(EventsPath), wip, lane: SchedulerLane.Development)
            .RunAsync("o/shop", apply: true, CancellationToken.None);
    }

    private void Moved(int issue, string from, string to, string actor = "system", string? head = null) =>
        new EventLog(EventsPath).Append(new StageEvent
        {
            Ts = DateTimeOffset.UtcNow,
            Repo = "o/shop",
            Issue = issue,
            Stage = "x",
            Actor = actor,
            Outcome = "o",
            FromStatus = from,
            ToStatus = to,
            HeadSha = head,
        });

    [Fact]
    public async Task A_ready_ui_ticket_without_an_approved_design_goes_to_design()
    {
        var gh = new ListGh("100:ready:area:ui");

        var d = await Schedule(gh);

        Assert.Equal("status:ready → status:design", d.Single().Reason);
        Assert.Equal(["--remove-label", "status:ready", "--add-label", "status:design"], gh.Edits.Single().Skip(5));
        Assert.Contains("\"outcome\":\"picked_for_design\"", File.ReadAllText(EventsPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_ui_ticket_whose_design_daniel_approved_goes_to_development()
    {
        Moved(100, "ready", "design");
        Moved(100, "design", "needs-human", "ux_designer", Design);
        Moved(100, "needs-human", "ready", "human");
        var gh = new ListGh("100:ready:area:ui");

        await Schedule(gh);

        Assert.Equal(["--remove-label", "status:ready", "--add-label", "status:in-dev"], gh.Edits.Single().Skip(5));
    }

    [Fact]
    public async Task A_ticket_without_area_ui_goes_straight_to_development_and_designs_count_against_the_limit()
    {
        var gh = new ListGh("100:ready:type:feature", "101:design:area:ui");

        await Schedule(gh, wip: 2);
        Assert.Equal(["--remove-label", "status:ready", "--add-label", "status:in-dev"], gh.Edits.Single().Skip(5));

        var full = new ListGh("100:ready", "101:design:area:ui", "102:in-dev");
        var d = await Schedule(full, wip: 2);
        Assert.Empty(full.Edits);
        Assert.Contains("design and in-dev and in-review are full", d.Single().Reason, StringComparison.Ordinal);
    }

    // --- the designer's commit and checks, and the developer's branch on the approved design ---

    /// <summary>Answers each sandbox command by the first rule whose key it starts with; records every one.</summary>
    private sealed class Sandbox : ISandbox
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public Dictionary<string, AgentResult> Rules { get; } = new(StringComparer.Ordinal);

        public Task<AgentResult> ExecAsync(string sandbox, IReadOnlyList<string> command, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add(command);
            var line = string.Join(' ', command);
            var rule = Rules.Where(r => line.StartsWith(r.Key, StringComparison.Ordinal)).OrderByDescending(r => r.Key.Length).Select(r => r.Value).FirstOrDefault();
            return Task.FromResult(rule ?? Ok());
        }

        public Task PullAsync(string sandbox, string path, string localPath, CancellationToken cancellationToken)
        {
            File.WriteAllText(localPath, "bundle");
            return Task.CompletedTask;
        }

        public IEnumerable<string> Lines => Calls.Select(c => string.Join(' ', c));
    }

    private sealed class Git : IGit
    {
        public Dictionary<string, AgentResult> Rules { get; } = new(StringComparer.Ordinal);

        public Task<AgentResult> RunAsync(IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken)
        {
            var line = string.Join(' ', args[0] == "-C" ? args.Skip(2) : args);
            var rule = Rules.Where(r => line.StartsWith(r.Key, StringComparison.Ordinal)).OrderByDescending(r => r.Key.Length).Select(r => r.Value).FirstOrDefault();
            return Task.FromResult(rule ?? Ok());
        }
    }

    private DevelopmentWorkspace Space(Sandbox box, Git git) => new(box, git, Models.Workspace.Required(), Path.Combine(_tmp, "repos"));

    private static (Sandbox Box, Git Git) Committed(params string[] files)
    {
        var box = new Sandbox();
        box.Rules["git rev-parse HEAD"] = Ok(Head + "\n");
        var git = new Git();
        git.Rules["rev-parse refs/heads/"] = Ok(Head + "\n");
        git.Rules["diff --name-only"] = Ok(string.Join('\0', files) + "\0");
        return (box, git);
    }

    [Fact]
    public void Provision_puts_in_the_very_images_the_stages_run()
    {
        var script = File.ReadAllLines(Path.Combine(Paths.Root, "scripts", "sandbox.sh"));

        Assert.Contains($"SCREENSHOT_IMAGE_ID=\"{DesignTools.Image}\"", script);
        Assert.Contains($"SCAN_IMAGE=\"{SecretScan.Image}\"", script);
    }

    [Fact]
    public async Task A_design_s_check_skips_the_product_check_and_keeps_to_its_folder()
    {
        var (box, git) = Committed("design/issue-7/mockup/digest.html", "design/issue-7/tokens.css");

        var check = await Space(box, git).CheckAsync(Product, DesignFiles.Work(Product, 7), Base, TimeSpan.Zero, "https://github.com/o/shop.git", CancellationToken.None, onlyUnder: "design/issue-7");

        Assert.True(check.Passed, check.Reason);
        Assert.DoesNotContain("make check", box.Lines);
        Assert.Contains(box.Lines, l => l.StartsWith("sh -c exec docker run", StringComparison.Ordinal));   // the secret scan still runs
        Assert.Contains("in design/issue-7/", check.Reason, StringComparison.Ordinal);

        var (box2, git2) = Committed("design/issue-7/mockup/digest.html", "src/Api/Program.cs");
        var outside = await Space(box2, git2).CheckAsync(Product, DesignFiles.Work(Product, 7), Base, TimeSpan.Zero, "https://github.com/o/shop.git", CancellationToken.None, onlyUnder: "design/issue-7");
        Assert.False(outside.Passed);
        Assert.Contains("src/Api/Program.cs", outside.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_developer_s_branch_starts_with_the_approved_design_and_its_own_commits_count_from_there()
    {
        var box = new Sandbox();
        box.Rules["git -C /home/agent/work/shop-7 rev-parse HEAD"] = Ok(Head + "\n");
        var work = Workspace.For(Product, 7, "Digest page");

        var start = await Space(box, new Git()).ApplyDesignAsync(Product, work, 7, Design, CancellationToken.None);

        Assert.Equal(Head, start);
        var lines = box.Lines.ToList();
        Assert.Contains("git -C /home/agent/src/shop fetch -q origin +refs/heads/factory/7-design:refs/remotes/origin/factory/7-design", lines);
        Assert.Contains($"git -C /home/agent/src/shop cat-file -e {Design}^{{commit}}", lines);
        Assert.Contains($"git -C /home/agent/work/shop-7 cherry-pick --allow-empty {Design}", lines);

        // no commit of the developer's own after the design is no work
        var (b, g) = Committed("design/issue-7/mockup/digest.html");
        var check = await Space(b, g).CheckAsync(Product, work, Base, TimeSpan.FromMinutes(1), "https://github.com/o/shop.git", CancellationToken.None, startSha: Head);
        Assert.False(check.Passed);
        Assert.Contains("no commit", check.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_design_commit_that_is_gone_stops_the_developer_before_any_model()
    {
        var box = new Sandbox();
        box.Rules["git -C /home/agent/src/shop cat-file"] = Exit(128, "fatal: Not a valid object name");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Space(box, new Git()).ApplyDesignAsync(Product, Workspace.For(Product, 7, "x"), 7, Design, CancellationToken.None));
        Assert.Contains("approved design", ex.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => Space(box, new Git()).ApplyDesignAsync(Product, Workspace.For(Product, 7, "x"), 7, "HEAD", CancellationToken.None));
    }

    // --- a redesign starts from the designer's own earlier files (ADR-185) ---

    private static string Listed(string path, string mode = "100644", string type = "blob", string size = "1200") => $"{mode} {type} {Head} {size,7}\t{path}\0";

    private static readonly string EarlierFiles = Listed("design/issue-7/brief.md") + Listed("design/issue-7/mockup/digest.html") + Listed("design/issue-7/mockup/styles.css")
        + Listed("design/issue-7/screens/digest-desktop.png", size: "900000") + Listed("design/issue-7/tokens.css") + Listed("design/issue-7/tokens.json");

    /// <summary>A sandbox whose clone finds the design branch at <see cref="Design"/> with these files.</summary>
    private static Sandbox Branch(string listing)
    {
        var box = new Sandbox();
        box.Rules["git -C /home/agent/src/shop rev-parse refs/remotes/origin/factory/7-design"] = Ok(Design + "\n");
        box.Rules["git -C /home/agent/src/shop ls-tree"] = Ok(listing);
        return box;
    }

    private Task<EarlierDesign> Restore(Sandbox box) => Space(box, new Git()).RestoreDesignAsync(Product, DesignFiles.Work(Product, 7), 7, CancellationToken.None);

    private static bool Wrote(Sandbox box) => box.Lines.Any(l => l.Contains(" restore ", StringComparison.Ordinal));

    [Fact]
    public async Task A_redesign_gets_the_issue_s_earlier_files_and_nothing_else_of_the_branch()
    {
        var box = Branch(EarlierFiles);

        var earlier = await Restore(box);

        Assert.Equal(Design, earlier.Commit);
        var lines = box.Lines.ToList();
        Assert.Contains("git -C /home/agent/src/shop fetch -q --no-tags origin +refs/heads/factory/7-design:refs/remotes/origin/factory/7-design", lines);
        Assert.Contains($"git -C /home/agent/src/shop ls-tree -r -l -z --full-tree {Design} -- design/issue-7/", lines);
        // the worktree only, never the index or HEAD: the designer's checks accept only untracked files
        Assert.Equal($"git -C /home/agent/work/shop-7 restore --source={Design} --worktree -- design/issue-7", lines[^1]);
    }

    [Fact]
    public async Task A_first_design_has_no_branch_and_starts_from_main()
    {
        var box = new Sandbox();
        box.Rules["git -C /home/agent/src/shop fetch"] = Exit(128, "fatal: couldn't find remote ref refs/heads/factory/7-design");

        var earlier = await Restore(box);

        Assert.Null(earlier.Commit);
        Assert.Contains("couldn't find remote ref", earlier.Reason, StringComparison.Ordinal);
        Assert.False(Wrote(box));
    }

    [Fact]
    public async Task An_earlier_branch_that_can_t_be_read_leaves_the_worktree_at_main()
    {
        var noCommit = Branch(EarlierFiles);
        noCommit.Rules["git -C /home/agent/src/shop rev-parse refs/remotes/origin/factory/7-design"] = Ok("garbage\n");
        Assert.Null((await Restore(noCommit)).Commit);
        Assert.False(Wrote(noCommit));

        var noTree = Branch(EarlierFiles);
        noTree.Rules["git -C /home/agent/src/shop ls-tree"] = Exit(128, "fatal: not a tree object");
        Assert.Contains("not a tree object", (await Restore(noTree)).Reason, StringComparison.Ordinal);
        Assert.False(Wrote(noTree));

        // half a restore is cleared, and when even that fails no model runs
        var half = Branch(EarlierFiles);
        half.Rules["git -C /home/agent/work/shop-7 restore"] = Exit(1, "error: unable to write file");
        Assert.Null((await Restore(half)).Commit);
        Assert.Equal("rm -rf -- /home/agent/work/shop-7/design/issue-7", half.Lines.Last());
        half.Rules["rm -rf"] = Exit(1, "busy");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Restore(half));
    }

    [Fact]
    public async Task A_design_already_on_main_is_left_as_it_is()
    {
        var box = Branch(EarlierFiles);
        box.Rules["git -C /home/agent/work/shop-7 ls-files"] = Ok("design/issue-7/brief.md\n");

        var earlier = await Restore(box);

        Assert.Null(earlier.Commit);
        Assert.Contains("main already holds", earlier.Reason, StringComparison.Ordinal);
        Assert.False(Wrote(box));
    }

    public static TheoryData<string, string> NotADesign => new()
    {
        { "", "no mockup" },
        { Listed("design/issue-7/brief.md"), "no mockup" },
        { Listed("design/issue-7/mockup/digest.html", mode: "120000"), "isn't a plain file" },
        { Listed("design/issue-7/tokens.css", mode: "120000"), "isn't a plain file" },
        { Listed("design/issue-7/mockup", mode: "160000", type: "commit", size: "-"), "isn't a plain file" },
        { Listed("design/issue-7/mockup/app.js"), "isn't a design's file" },
        { Listed("design/issue-7/mockup/deep/digest.html"), "isn't a design's file" },
        { Listed("design/issue-7/screens/run.sh"), "isn't a design's file" },
        { Listed("design/issue-7/AGENTS.md"), "isn't a design's file" },
        { Listed("design/issue-70/mockup/digest.html"), "isn't a design's file" },
        { Listed("src/Api/Program.cs"), "isn't a design's file" },
        { Listed("design/issue-7/mockup/digest.html", size: "200001"), "larger than 200 kB" },
        { string.Concat(Enumerable.Range(0, 13).Select(i => Listed($"design/issue-7/mockup/p{i}.html"))), "more than 12 files" },
        { "nonsense\0", "can't read" },
    };

    [Theory]
    [MemberData(nameof(NotADesign))]
    public async Task A_branch_that_holds_anything_but_a_design_is_not_put_back(string listing, string why)
    {
        var box = Branch(listing);

        var earlier = await Restore(box);

        Assert.Null(earlier.Commit);
        Assert.Contains(why, earlier.Reason, StringComparison.Ordinal);
        Assert.False(Wrote(box));
    }

    [Fact]
    public async Task A_redesign_clears_what_the_executor_writes_and_the_dropped_pages_before_the_check()
    {
        var (box, git) = Committed("design/issue-7/mockup/digest.html", "design/issue-7/tokens.css");
        box.Rules["git status --porcelain=v1"] = Ok(Status("?? design/issue-7/mockup/digest.html"));
        var done = new StageResult(StageOutcome.Done, Output(), 1, null, null, "t");

        var outcome = await Run(box, git, redesign: true).FinishAsync(Request, done, "design", post: false, CancellationToken.None);

        Assert.True(outcome.Check.Passed, outcome.Check.Reason);
        const string Root = "/home/agent/work/shop-7/design/issue-7";
        var lines = box.Lines.ToList();
        var own = lines.IndexOf($"rm -rf -- {Root}/brief.md {Root}/tokens.json {Root}/tokens.css {Root}/screens");
        var pages = box.Calls.FindIndex(c => c.Contains("drop-pages"));
        Assert.True(own >= 0 && pages > own && lines.FindIndex(l => l.StartsWith("git status --porcelain=v1", StringComparison.Ordinal)) > pages);
        Assert.Equal(["drop-pages", Root, "digest.html"], box.Calls[pages].Skip(3));

        box.Rules["rm -rf"] = Exit(1, "busy");
        Assert.False((await Run(box, git, redesign: true).FinishAsync(Request, done, "design", post: false, CancellationToken.None)).Check.Passed);

        var (first, git2) = Committed("design/issue-7/mockup/digest.html");
        first.Rules["git status --porcelain=v1"] = Ok(Status("?? design/issue-7/mockup/digest.html"));
        await Run(first, git2).FinishAsync(Request, done, "design", post: false, CancellationToken.None);
        Assert.DoesNotContain(first.Calls, c => c[0] == "rm" || c.Contains("drop-pages"));   // a first design works as before
    }

    private DesignRun Run(Sandbox box, Git git, bool redesign = false) =>
        new(Rules, new IssueStage(Rules, IssueStageTests.Loops, new PostedCommentTests.Gh(), new EventLog(EventsPath)), box, null,
            Space(box, git), new DesignTools(box, Path.Combine(Paths.Root, "factory", "design")), DesignFiles.Work(Product, 7), Base, redesign);

    private static StageRequest Request => new("ux_designer", Product, 7, [], Title: "Digest page");

    [Fact]
    public async Task A_good_design_is_written_shot_committed_and_checked_and_would_ask_daniel()
    {
        var (box, git) = Committed("design/issue-7/mockup/digest.html", "design/issue-7/tokens.css", "design/issue-7/screens/digest-desktop.png");
        box.Rules["git status --porcelain=v1"] = Ok(Status("?? design/issue-7/mockup/digest.html", "?? design/issue-7/mockup/styles.css"));

        var outcome = await Run(box, git).FinishAsync(Request, new StageResult(StageOutcome.Done, Output(), 1, null, null, "t"), "design", post: false, CancellationToken.None);

        Assert.True(outcome.Check.Passed, outcome.Check.Reason);
        Assert.Equal("needs-human", outcome.Decision.To);
        Assert.Equal(Head, outcome.Decision.HeadSha);   // what /approve approves
        Assert.False(outcome.Posted);
        var lines = box.Lines.ToList();
        Assert.Contains(lines, l => l.Contains("/home/agent/work/shop-7/design/issue-7/tokens.css", StringComparison.Ordinal) && l.Contains("--color-accent: #2346a0;", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("/home/agent/work/shop-7/design/issue-7/brief.md", StringComparison.Ordinal));
        var shots = lines.FindIndex(l => l.Contains("node /tools/screenshot.mjs", StringComparison.Ordinal));
        var commit = lines.FindIndex(l => l.StartsWith("git commit", StringComparison.Ordinal));
        Assert.True(shots >= 0 && commit > shots);
        Assert.Contains("git add -- design/issue-7", lines);
        Assert.DoesNotContain("make check", lines);
    }

    [Fact]
    public async Task For_an_mvp_a_design_with_the_tokens_of_an_approved_one_goes_on_without_daniel()
    {
        // ADR-098
        var (box, git) = Committed("design/issue-7/mockup/digest.html", "design/issue-7/tokens.css", "design/issue-7/screens/digest-desktop.png");
        box.Rules["git status --porcelain=v1"] = Ok(Status("?? design/issue-7/mockup/digest.html"));
        box.Rules["git ls-tree -r --name-only"] = Ok("design/issue-3/tokens.json\ndesign/issue-5/tokens.json\ndesign/issue-5/brief.md\n");
        box.Rules["git show HEAD:design/issue-7/tokens.json"] = Ok("{\"same\":1}\n");
        box.Rules[$"git show {Base}:design/issue-5/tokens.json"] = Ok("{\"same\":1}\n");
        box.Rules[$"git show {Base}:design/issue-3/tokens.json"] = Ok("{\"other\":1}\n");
        var stage = new IssueStage(Rules, IssueStageTests.Loops, new PostedCommentTests.Gh(), new EventLog(EventsPath), stage: ProductStage.Mvp);
        DesignRun Mvp() => new(Rules, stage, box, null, Space(box, git), new DesignTools(box, Path.Combine(Paths.Root, "factory", "design")), DesignFiles.Work(Product, 7), Base);

        var outcome = await Mvp().FinishAsync(Request, new StageResult(StageOutcome.Done, Output(), 1, null, null, "t"), "design", post: false, CancellationToken.None);

        Assert.Equal((DesignRun.StyleApproved, "ready", TransitionRules.SystemActor), (outcome.Decision.On, outcome.Decision.To, outcome.Decision.Actor));
        Assert.Equal(Head, outcome.Decision.HeadSha);
        Assert.Contains("design/issue-5", outcome.Decision.Note, StringComparison.Ordinal);

        // new tokens: a new style, so Daniel approves it as before
        box.Rules["git show HEAD:design/issue-7/tokens.json"] = Ok("{\"new\":1}\n");
        Assert.Equal("needs-human", (await Mvp().FinishAsync(Request, new StageResult(StageOutcome.Done, Output(), 1, null, null, "t"), "design", post: false, CancellationToken.None)).Decision.To);

        // and a product in production always asks him
        box.Rules["git show HEAD:design/issue-7/tokens.json"] = Ok("{\"same\":1}\n");
        Assert.Equal("needs-human", (await Run(box, git).FinishAsync(Request, new StageResult(StageOutcome.Done, Output(), 1, null, null, "t"), "design", post: false, CancellationToken.None)).Decision.To);
    }

    [Fact]
    public void Approved_tokens_are_other_issues_design_tokens_newest_first()
    {
        var listing = "design/issue-3/tokens.json\ndesign/issue-12/tokens.json\ndesign/issue-7/tokens.json\ndesign/issue-5/tokens.css\ndesign/x/tokens.json\nsrc/design/issue-9/tokens.json\n";
        Assert.Equal(["design/issue-12/tokens.json", "design/issue-3/tokens.json"], DesignCheck.ApprovedTokens(listing, "design/issue-7/tokens.json"));
        Assert.Empty(DesignCheck.ApprovedTokens("", "design/issue-7/tokens.json"));
    }

    [Fact]
    public void A_style_approved_design_counts_as_approved_at_its_own_commit()
    {
        var reader = new EventReader(EventsPath);
        Move("ready", "design");
        new EventLog(EventsPath).Append(new StageEvent
        {
            Ts = DateTimeOffset.UtcNow,
            Repo = "o/shop",
            Issue = 7,
            Stage = "ux_designer",
            Actor = "system",
            Outcome = DesignRun.StyleApproved,
            FromStatus = "design",
            ToStatus = "ready",
            HeadSha = Head,
        });

        Assert.Equal(Head, reader.DesignOf("o/shop", 7)!.Commit);
        Assert.Equal("ready", Rules.Resolve("design", TransitionRules.SystemActor, DesignRun.StyleApproved).To);
    }

    [Fact]
    public async Task A_design_that_touched_other_files_or_whose_screenshots_failed_waits_for_daniel_with_nothing_pushed()
    {
        var (box, git) = Committed();
        box.Rules["git status --porcelain=v1"] = Ok(Status("?? design/issue-7/mockup/digest.html", " M README.md"));

        var outcome = await Run(box, git).FinishAsync(Request, new StageResult(StageOutcome.Done, Output(), 1, null, null, "t"), "design", post: false, CancellationToken.None);

        Assert.False(outcome.Check.Passed);
        Assert.Equal("checks_failed", outcome.Decision.On);
        Assert.Equal("needs-human", outcome.Decision.To);
        Assert.Contains("README.md", outcome.Comment, StringComparison.Ordinal);
        Assert.DoesNotContain(box.Lines, l => l.StartsWith("git commit", StringComparison.Ordinal));

        var (box2, git2) = Committed();
        box2.Rules["git status --porcelain=v1"] = Ok(Status("?? design/issue-7/mockup/digest.html"));
        box2.Rules["sh -c mkdir -p -- \"$2\" && exec docker run"] = Exit(1, "page.goto: net::ERR_FILE_NOT_FOUND");
        var shots = await Run(box2, git2).FinishAsync(Request, new StageResult(StageOutcome.Done, Output(), 1, null, null, "t"), "design", post: false, CancellationToken.None);
        Assert.False(shots.Check.Passed);
        Assert.Contains("screenshots failed", shots.Check.Reason, StringComparison.Ordinal);
        Assert.Contains("ERR_FILE_NOT_FOUND", shots.Comment, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Preparing_installs_the_pinned_tools_writes_the_mcp_config_and_needs_the_playwright_image()
    {
        var box = new Sandbox();
        var tools = new DesignTools(box, Path.Combine(Paths.Root, "factory", "design"));

        await tools.PrepareAsync("shop", Models, Models.Roles["ux_designer"], CancellationToken.None);

        var lines = box.Lines.ToList();
        Assert.Contains("npm ci --ignore-scripts --omit=dev --omit=optional --no-audit --no-fund --loglevel=error", lines);
        Assert.Contains(lines, l => l.Contains(DesignTools.McpConfig, StringComparison.Ordinal) && l.Contains("\"mcpServers\"", StringComparison.Ordinal));
        Assert.Contains($"docker image inspect --format {{{{.Id}}}} {DesignTools.Image}", lines);
        // cached pictures would skip the image cap, so the folder is emptied before the config is written
        var emptied = lines.IndexOf("rm -rf -- /home/agent/.cache/awwwards-mcp/images");
        Assert.InRange(emptied, 0, lines.FindIndex(l => l.Contains(DesignTools.McpConfig, StringComparison.Ordinal)) - 1);

        box.Rules["docker image inspect"] = Exit(1, "No such image");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => tools.PrepareAsync("shop", Models, Models.Roles["ux_designer"], CancellationToken.None));
        Assert.Contains("Playwright image", ex.Message, StringComparison.Ordinal);
    }
}
