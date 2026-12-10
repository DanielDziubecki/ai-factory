using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.Stages;

namespace Factory.Core.GitHub;

public sealed record BoardOption(string Id, string Name);

/// <summary>A card on the board: its item id, and the issue and Status value it shows.</summary>
public sealed record BoardItem(string ItemId, string Repo, int Number, string? Status);

/// <summary>An issue of the product repo: its node id (to add a card) and its status label, if any.</summary>
public sealed record BoardIssue(int Number, string NodeId, string? Status);

public sealed record BoardState(string ProjectId, string Url, string FieldId, IReadOnlyList<BoardOption> Options, IReadOnlyList<BoardItem> Items);

/// <summary>One change to a card: add it (ItemId null) and set its Status, or only set it.</summary>
public sealed record BoardMove(int Number, string? ItemId, string NodeId, string Status, string? From);

/// <summary>A Status option as GitHub takes it: an existing id keeps the cards that show it.</summary>
public sealed record BoardOptionInput(string? Id, string Name, string Color);

/// <summary>
/// What the board must change to show the labels (ADR-033). Pure: the labels are the truth and the
/// board only mirrors them, so a change by hand on the board is undone at the next sync.
/// </summary>
public static class BoardPlan
{
    public const string StatusPrefix = "status:";

    /// <summary>The issue's status label without its prefix; null without one.</summary>
    public static string? StatusOf(IEnumerable<string> labels) =>
        labels.FirstOrDefault(l => l.StartsWith(StatusPrefix, StringComparison.Ordinal)) is { } l ? l[StatusPrefix.Length..] : null;

    /// <summary>
    /// The Status options the board needs: one per pipeline status, in pipeline order, keeping the id
    /// of an option that already has the name. Null when the board already has exactly those.
    /// </summary>
    public static IReadOnlyList<BoardOptionInput>? Options(IReadOnlyList<string> order, IReadOnlyList<BoardOption> current)
    {
        if (current.Select(o => o.Name).SequenceEqual(order, StringComparer.Ordinal))
        {
            return null;
        }

        return [.. order.Select(s => new BoardOptionInput(current.FirstOrDefault(o => o.Name == s)?.Id, s, Color(s)))];
    }

    /// <summary>
    /// The cards to add or move: every issue with a status label gets a card showing that status.
    /// Issues without one (not the factory's) and cards of other repos are left alone.
    /// </summary>
    public static IReadOnlyList<BoardMove> Moves(string repo, IReadOnlyList<BoardItem> items, IReadOnlyList<BoardIssue> issues)
    {
        var cards = items.Where(i => string.Equals(i.Repo, repo, StringComparison.OrdinalIgnoreCase))
            .GroupBy(i => i.Number).ToDictionary(g => g.Key, g => g.First());
        var moves = new List<BoardMove>();
        foreach (var issue in issues.OrderBy(i => i.Number))
        {
            if (issue.Status is not { } status)
            {
                continue;
            }

            if (!cards.TryGetValue(issue.Number, out var card))
            {
                moves.Add(new BoardMove(issue.Number, null, issue.NodeId, status, null));
            }
            else if (card.Status != status)
            {
                moves.Add(new BoardMove(issue.Number, card.ItemId, issue.NodeId, status, card.Status));
            }
        }

        return moves;
    }

    /// <summary>
    /// The board's columns: what waits for Daniel first, then the pipeline in order, what was
    /// rejected last.
    /// </summary>
    public static IReadOnlyList<string> Columns(IReadOnlyList<string> pipeline) =>
    [
        .. pipeline.Where(s => s == "needs-human"),
        .. pipeline.Where(s => s is not ("needs-human" or "rejected")),
        .. pipeline.Where(s => s == "rejected"),
    ];

    /// <summary>Red where Daniel acts, green when done, gray when stopped, blue while the factory works.</summary>
    public static string Color(string status) => status switch
    {
        "needs-human" => "RED",
        "proposed" or "ready-to-merge" => "ORANGE",
        "merged" or "deployed" or "done" => "GREEN",
        "rejected" or "cancelled" => "GRAY",
        _ => "BLUE",
    };
}

/// <summary>
/// The product's board in GitHub Projects (ADR-033): a project of the factory's account titled
/// "{product} pipeline", whose Status field has one option per pipeline status. GraphQL goes to
/// `gh api graphql` on stdin, so no issue text is ever an argument.
/// </summary>
public sealed class BoardSync(IGh gh, string owner)
{
    public static string Title(string product) => $"{product} pipeline";

    /// <summary>The board, or null when the factory's account has no project with that title.</summary>
    public async Task<BoardState?> FindAsync(string repo, string title, CancellationToken cancellationToken)
    {
        var data = await QueryAsync(repo, """
            query($login: String!, $title: String!) {
              user(login: $login) {
                projectsV2(first: 20, query: $title) {
                  nodes { id title url field(name: "Status") { ... on ProjectV2SingleSelectField { id options { id name } } } }
                }
              }
            }
            """, new JsonObject { ["login"] = owner, ["title"] = title }, cancellationToken);
        var project = data["user"]?["projectsV2"]?["nodes"]?.AsArray()
            .FirstOrDefault(p => p?["title"]?.GetValue<string>() == title);
        if (project is null)
        {
            return null;
        }

        var id = Str(project, "id");
        var field = project["field"] ?? throw new InvalidOperationException($"the project '{title}' has no single-select field named Status");
        var options = field["options"]?.AsArray().Select(o => new BoardOption(Str(o!, "id"), Str(o!, "name"))).ToList() ?? [];
        return new BoardState(id, Str(project, "url"), Str(field, "id"), options, await ItemsAsync(repo, id, cancellationToken));
    }

    /// <summary>
    /// Creates the board, public (the repo is public). Not linked to the repo: GitHub links a project
    /// only to repos of its own owner, and cards are added by issue id without a link.
    /// </summary>
    public async Task CreateAsync(string repo, string title, CancellationToken cancellationToken)
    {
        var ids = await QueryAsync(repo, """
            query($login: String!) { user(login: $login) { id } }
            """, new JsonObject { ["login"] = owner }, cancellationToken);
        var created = await QueryAsync(repo, """
            mutation($owner: ID!, $title: String!) {
              createProjectV2(input: { ownerId: $owner, title: $title }) { projectV2 { id } }
            }
            """, new JsonObject { ["owner"] = Str(ids["user"]!, "id"), ["title"] = title }, cancellationToken);
        var project = Str(created["createProjectV2"]!["projectV2"]!, "id");
        await QueryAsync(repo, """
            mutation($id: ID!, $about: String!) {
              updateProjectV2(input: { projectId: $id, public: true, shortDescription: $about }) { projectV2 { id } }
            }
            """, new JsonObject { ["id"] = project, ["about"] = $"Where every issue of {repo} stands; the factory mirrors the status labels here." }, cancellationToken);
    }

    public const string ViewName = "Pipeline";

    /// <summary>
    /// Makes sure the project opens as a board: a view in board layout (columns by Status, GitHub's
    /// default for a board). A new project has one table view; it becomes the board. Returns what
    /// it did, or null when a board view exists.
    /// </summary>
    public async Task<string?> EnsureBoardViewAsync(string repo, string projectId, bool apply, CancellationToken cancellationToken)
    {
        var data = await QueryAsync(repo, """
            query($id: ID!) { node(id: $id) { ... on ProjectV2 { views(first: 20) { nodes { id name layout } } } } }
            """, new JsonObject { ["id"] = projectId }, cancellationToken);
        var views = data["node"]?["views"]?["nodes"]?.AsArray().Where(v => v is not null).Select(v => v!).ToList() ?? [];
        if (views.Any(v => v["layout"]?.GetValue<string>() == "BOARD_LAYOUT"))
        {
            return null;
        }

        if (views.FirstOrDefault() is { } first)
        {
            if (apply)
            {
                await QueryAsync(repo, """
                    mutation($view: ID!, $name: String!) {
                      updateProjectV2View(input: { viewId: $view, name: $name, layout: BOARD_LAYOUT }) { clientMutationId }
                    }
                    """, new JsonObject { ["view"] = Str(first, "id"), ["name"] = ViewName }, cancellationToken);
            }

            return $"the view '{first["name"]?.GetValue<string>()}' becomes the board '{ViewName}'";
        }

        if (apply)
        {
            await QueryAsync(repo, """
                mutation($project: ID!, $name: String!) {
                  createProjectV2View(input: { projectId: $project, name: $name, layout: BOARD_LAYOUT }) { clientMutationId }
                }
                """, new JsonObject { ["project"] = projectId, ["name"] = ViewName }, cancellationToken);
        }

        return $"a board view '{ViewName}' is created";
    }

    public async Task SetOptionsAsync(string repo, string fieldId, IReadOnlyList<BoardOptionInput> options, CancellationToken cancellationToken)
    {
        var list = new JsonArray();
        foreach (var o in options)
        {
            var item = new JsonObject { ["name"] = o.Name, ["color"] = o.Color, ["description"] = "" };
            if (o.Id is not null)
            {
                item["id"] = o.Id;
            }

            list.Add(item);
        }

        await QueryAsync(repo, """
            mutation($field: ID!, $options: [ProjectV2SingleSelectFieldOptionInput!]!) {
              updateProjectV2Field(input: { fieldId: $field, singleSelectOptions: $options }) { clientMutationId }
            }
            """, new JsonObject { ["field"] = fieldId, ["options"] = list }, cancellationToken);
    }

    public async Task ApplyAsync(string repo, BoardState board, BoardMove move, CancellationToken cancellationToken)
    {
        var option = board.Options.FirstOrDefault(o => o.Name == move.Status)
            ?? throw new InvalidOperationException($"the board has no Status option '{move.Status}'; transitions.yml and the board differ");
        var itemId = move.ItemId;
        if (itemId is null)
        {
            var added = await QueryAsync(repo, """
                mutation($project: ID!, $content: ID!) {
                  addProjectV2ItemById(input: { projectId: $project, contentId: $content }) { item { id } }
                }
                """, new JsonObject { ["project"] = board.ProjectId, ["content"] = move.NodeId }, cancellationToken);
            itemId = Str(added["addProjectV2ItemById"]!["item"]!, "id");
        }

        await QueryAsync(repo, """
            mutation($project: ID!, $item: ID!, $field: ID!, $option: String!) {
              updateProjectV2ItemFieldValue(input: { projectId: $project, itemId: $item, fieldId: $field, value: { singleSelectOptionId: $option } }) { clientMutationId }
            }
            """, new JsonObject { ["project"] = board.ProjectId, ["item"] = itemId, ["field"] = board.FieldId, ["option"] = option.Id }, cancellationToken);
    }

    /// <summary>Every issue of the repo, open and closed, with its node id and status label.</summary>
    public async Task<IReadOnlyList<BoardIssue>> IssuesAsync(string repo, CancellationToken cancellationToken)
    {
        var list = await gh.RunAsync(repo, ["issue", "list", "--repo", repo, "--state", "all", "--limit", "1000", "--json", "number,id,labels"], null, cancellationToken);
        if (list.ExitCode != 0)
        {
            throw new InvalidOperationException($"gh issue list failed: {SecretMasker.Mask(list.Stderr.Trim())}");
        }

        try
        {
            using var doc = JsonDocument.Parse(list.Stdout);
            return [.. doc.RootElement.EnumerateArray().Select(i => new BoardIssue(
                i.GetProperty("number").GetInt32(),
                i.GetProperty("id").GetString() ?? "",
                BoardPlan.StatusOf(i.GetProperty("labels").EnumerateArray().Select(l => l.GetProperty("name").GetString() ?? ""))))];
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException("gh issue list returned no issue list", ex);
        }
    }

    private async Task<IReadOnlyList<BoardItem>> ItemsAsync(string repo, string projectId, CancellationToken cancellationToken)
    {
        var items = new List<BoardItem>();
        string? after = null;
        for (var page = 0; page < 50; page++)
        {
            var vars = new JsonObject { ["id"] = projectId, ["after"] = after };
            var data = await QueryAsync(repo, """
                query($id: ID!, $after: String) {
                  node(id: $id) {
                    ... on ProjectV2 {
                      items(first: 100, after: $after) {
                        pageInfo { hasNextPage endCursor }
                        nodes {
                          id
                          fieldValueByName(name: "Status") { ... on ProjectV2ItemFieldSingleSelectValue { name } }
                          content { ... on Issue { number repository { nameWithOwner } } }
                        }
                      }
                    }
                  }
                }
                """, vars, cancellationToken);
            var connection = data["node"]?["items"] ?? throw new InvalidOperationException("the project's items didn't come back");
            foreach (var n in connection["nodes"]?.AsArray() ?? [])
            {
                // drafts and pull requests have no issue number: not the factory's cards
                if (n?["content"]?["number"] is { } number && n["content"]!["repository"]?["nameWithOwner"] is { } owner)
                {
                    items.Add(new BoardItem(Str(n, "id"), owner.GetValue<string>(), number.GetValue<int>(), n["fieldValueByName"]?["name"]?.GetValue<string>()));
                }
            }

            if (connection["pageInfo"]?["hasNextPage"]?.GetValue<bool>() != true)
            {
                return items;
            }

            after = connection["pageInfo"]!["endCursor"]?.GetValue<string>();
        }

        return items;
    }

    private async Task<JsonNode> QueryAsync(string repo, string query, JsonObject variables, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["query"] = query, ["variables"] = variables }.ToJsonString();
        var result = await gh.RunAsync(repo, ["api", "graphql", "--input", "-"], body, cancellationToken);
        JsonNode? doc = null;
        try
        {
            doc = JsonNode.Parse(result.Stdout);
        }
        catch (JsonException)
        {
            // gh's own error text below says more
        }

        var errors = doc?["errors"]?.AsArray().Select(e => e?["message"]?.GetValue<string>()).Where(m => m is not null).ToList();
        if (result.ExitCode != 0 || errors is { Count: > 0 } || doc?["data"] is null)
        {
            var why = errors is { Count: > 0 } ? string.Join("; ", errors) : result.Stderr.Trim();
            throw new InvalidOperationException($"GitHub's GraphQL API refused: {SecretMasker.Mask(Cap(why))}");
        }

        return doc["data"]!;
    }

    private static string Str(JsonNode node, string key) =>
        node[key]?.GetValue<string>() ?? throw new InvalidOperationException($"GitHub's answer has no {key}");

    private static string Cap(string text) => text.Length <= 300 ? text : text[..300] + "…";

    public static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}
