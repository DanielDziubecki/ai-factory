using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Stages;

namespace Factory.Core.Tests;

// ADR-033: the board mirrors the status labels; the labels stay the truth.
public sealed class BoardTests
{
    private static readonly string[] Order = ["proposed", "planned", "refining", "critique", "ready", "in-dev", "in-review", "needs-human", "merged"];

    // ---------- plan ----------

    [Fact]
    public void The_columns_follow_the_pipeline_and_keep_the_ids_they_have()
    {
        var current = new[] { new BoardOption("o1", "Todo"), new BoardOption("o2", "ready"), new BoardOption("o3", "Done") };

        var options = BoardPlan.Options(Order, current)!;

        Assert.Equal(Order, options.Select(o => o.Name));
        Assert.Equal("o2", options.Single(o => o.Name == "ready").Id);   // the cards in "ready" keep their column
        Assert.All(options.Where(o => o.Name != "ready"), o => Assert.Null(o.Id));
        Assert.Equal("RED", options.Single(o => o.Name == "needs-human").Color);
        Assert.Equal("GREEN", options.Single(o => o.Name == "merged").Color);
        Assert.Equal("BLUE", options.Single(o => o.Name == "in-dev").Color);
    }

    [Fact]
    public void What_waits_for_Daniel_comes_first_and_rejected_last()
    {
        Assert.Equal(
            ["needs-human", "proposed", "planned", "refining", "merged", "rejected"],
            BoardPlan.Columns(["proposed", "planned", "rejected", "needs-human", "refining", "merged"]));
    }

    [Fact]
    public void Columns_already_right_change_nothing()
    {
        Assert.Null(BoardPlan.Options(Order, [.. Order.Select((s, i) => new BoardOption($"o{i}", s))]));
    }

    [Fact]
    public void Each_labelled_issue_gets_a_card_in_its_column()
    {
        BoardItem[] items =
        [
            new("i7", "me/shop", 7, "merged"),        // right already
            new("i8", "me/shop", 8, "in-review"),     // label moved on
            new("i5", "me/other", 9, "ready"),        // another repo's card with the same number
        ];
        BoardIssue[] issues =
        [
            new(9, "n9", "needs-human"),
            new(8, "n8", "merged"),
            new(7, "n7", "merged"),
            new(3, "n3", null),                       // no status label: not the factory's
        ];

        var moves = BoardPlan.Moves("ME/shop", items, issues);

        Assert.Equal(2, moves.Count);
        Assert.Equal(new BoardMove(8, "i8", "n8", "merged", "in-review"), moves[0]);
        Assert.Equal(new BoardMove(9, null, "n9", "needs-human", null), moves[1]);   // added, then set
    }

    [Fact]
    public void The_status_is_the_first_status_label()
    {
        Assert.Equal("in-dev", BoardPlan.StatusOf(["risk:high", "status:in-dev"]));
        Assert.Null(BoardPlan.StatusOf(["bug", "statusless"]));
    }

    // ---------- GraphQL ----------

    private sealed class Gh(params string[] answers) : IGh
    {
        private int _next;
        public List<(IReadOnlyList<string> Args, string? Stdin)> Calls { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add((args, stdin));
            var answer = answers[Math.Min(_next++, answers.Length - 1)];
            return Task.FromResult(answer.StartsWith("EXIT1:", StringComparison.Ordinal)
                ? new AgentResult(1, "", answer[6..], false, TimeSpan.Zero)
                : new AgentResult(0, answer, "", false, TimeSpan.Zero));
        }
    }

    private const string Project = """
        {"data":{"user":{"projectsV2":{"nodes":[
          {"id":"P0","title":"shop pipeline (old)","url":"u0","field":null},
          {"id":"P1","title":"shop pipeline","url":"https://github.com/users/bot/projects/1",
           "field":{"id":"F1","options":[{"id":"o1","name":"ready"},{"id":"o2","name":"merged"}]}}]}}}}
        """;

    private const string Items = """
        {"data":{"node":{"items":{"pageInfo":{"hasNextPage":false,"endCursor":null},"nodes":[
          {"id":"I7","fieldValueByName":{"name":"ready"},"content":{"number":7,"repository":{"nameWithOwner":"me/shop"}}},
          {"id":"D1","fieldValueByName":null,"content":{}}]}}}}
        """;

    [Fact]
    public async Task The_board_is_found_by_its_exact_title_with_its_cards()
    {
        var gh = new Gh(Project, Items);

        var board = (await new BoardSync(gh, "bot").FindAsync("me/shop", "shop pipeline", CancellationToken.None))!;

        Assert.Equal("P1", board.ProjectId);
        Assert.Equal("F1", board.FieldId);
        Assert.Equal(["ready", "merged"], board.Options.Select(o => o.Name));
        Assert.Equal(new BoardItem("I7", "me/shop", 7, "ready"), Assert.Single(board.Items));   // the draft is no card of ours
        Assert.All(gh.Calls, c => Assert.Equal(["api", "graphql", "--input", "-"], c.Args));
        Assert.Equal("bot", JsonNode.Parse(gh.Calls[0].Stdin!)!["variables"]!["login"]!.GetValue<string>());
    }

    [Fact]
    public async Task No_project_with_the_title_is_no_board()
    {
        var gh = new Gh("""{"data":{"user":{"projectsV2":{"nodes":[]}}}}""");

        Assert.Null(await new BoardSync(gh, "bot").FindAsync("me/shop", "shop pipeline", CancellationToken.None));
    }

    [Fact]
    public async Task A_new_card_is_added_then_set_and_ids_travel_as_variables_on_stdin()
    {
        var gh = new Gh("""{"data":{"addProjectV2ItemById":{"item":{"id":"I9"}}}}""", """{"data":{"updateProjectV2ItemFieldValue":{"clientMutationId":null}}}""");
        var board = new BoardState("P1", "u", "F1", [new BoardOption("o1", "ready"), new BoardOption("o2", "merged")], []);

        await new BoardSync(gh, "bot").ApplyAsync("me/shop", board, new BoardMove(9, null, "N9", "merged", null), CancellationToken.None);

        Assert.Equal(2, gh.Calls.Count);
        var add = JsonNode.Parse(gh.Calls[0].Stdin!)!["variables"]!;
        Assert.Equal("N9", add["content"]!.GetValue<string>());
        var set = JsonNode.Parse(gh.Calls[1].Stdin!)!["variables"]!;
        Assert.Equal("I9", set["item"]!.GetValue<string>());
        Assert.Equal("o2", set["option"]!.GetValue<string>());
        Assert.Equal("F1", set["field"]!.GetValue<string>());
    }

    // the first board opened as a table: GitHub gives a new project one table view
    [Fact]
    public async Task A_projects_table_view_becomes_the_board_once()
    {
        var gh = new Gh("""{"data":{"node":{"views":{"nodes":[{"id":"V1","name":"View 1","layout":"TABLE_LAYOUT"}]}}}}""", """{"data":{"updateProjectV2View":{"clientMutationId":null}}}""");

        var did = await new BoardSync(gh, "bot").EnsureBoardViewAsync("me/shop", "P1", apply: true, CancellationToken.None);

        Assert.Equal("the view 'View 1' becomes the board 'Pipeline'", did);
        Assert.Equal(2, gh.Calls.Count);
        Assert.Contains("BOARD_LAYOUT", JsonNode.Parse(gh.Calls[1].Stdin!)!["query"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("V1", JsonNode.Parse(gh.Calls[1].Stdin!)!["variables"]!["view"]!.GetValue<string>());

        var already = new Gh("""{"data":{"node":{"views":{"nodes":[{"id":"V1","name":"Pipeline","layout":"BOARD_LAYOUT"}]}}}}""");
        Assert.Null(await new BoardSync(already, "bot").EnsureBoardViewAsync("me/shop", "P1", apply: true, CancellationToken.None));
        Assert.Single(already.Calls);

        var dry = new Gh("""{"data":{"node":{"views":{"nodes":[]}}}}""");
        Assert.Equal("a board view 'Pipeline' is created", await new BoardSync(dry, "bot").EnsureBoardViewAsync("me/shop", "P1", apply: false, CancellationToken.None));
        Assert.Single(dry.Calls);   // without --apply, only the look
    }

    [Fact]
    public async Task A_status_without_a_column_is_an_error_not_a_guess()
    {
        var board = new BoardState("P1", "u", "F1", [new BoardOption("o1", "ready")], []);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new BoardSync(new Gh("{}"), "bot").ApplyAsync("me/shop", board, new BoardMove(9, "I9", "N9", "merged", "ready"), CancellationToken.None));
    }

    [Fact]
    public async Task GraphQL_errors_and_a_failed_gh_are_errors_with_secrets_masked()
    {
        var token = "ghp_" + new string('a', 36);
        var refused = new Gh("""{"data":null,"errors":[{"message":"Your token has not been granted the required scopes"}]}""");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new BoardSync(refused, "bot").FindAsync("me/shop", "t", CancellationToken.None));
        Assert.Contains("required scopes", ex.Message, StringComparison.Ordinal);

        var failed = new Gh("EXIT1:bad credentials " + token);
        ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new BoardSync(failed, "bot").FindAsync("me/shop", "t", CancellationToken.None));
        Assert.DoesNotContain(token, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Issues_come_open_and_closed_with_node_id_and_status()
    {
        var gh = new Gh("""[{"number":7,"id":"N7","labels":[{"name":"status:merged"}]},{"number":3,"id":"N3","labels":[]}]""");

        var issues = await new BoardSync(gh, "bot").IssuesAsync("me/shop", CancellationToken.None);

        Assert.Equal([new BoardIssue(7, "N7", "merged"), new BoardIssue(3, "N3", null)], issues);
        Assert.Contains("all", gh.Calls[0].Args);
    }
}
