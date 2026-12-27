using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Ui;
using Xunit;

namespace Factory.Core.Tests;

// Tests for the decision card of a PR that waits for a merge (ADR-141): what the schema asks of an
// approval, what the event keeps, when the panel shows it, and that nothing in it names a product.

public sealed class ReviewCardTests
{
    private const string Repo = "o/shop";
    private static readonly string Head = new('a', 40);
    private static readonly string[] Kinds = ["code", "tests", "docs", "design", "generated"];
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly SchemaValidator Schemas = new(Paths.Schemas);

    internal static JsonObject Card(string[]? departures = null, string[]? dangers = null, string[]? missing = null, string recommendation = "merge")
    {
        static JsonArray List(string[]? items) => new([.. (items ?? []).Select(i => (JsonNode)i)]);
        return new()
        {
            ["change"] = "Callers can ask whether the service is up.",
            ["departures"] = List(departures),
            ["dangers"] = List(dangers),
            ["not_working_yet"] = List(missing),
            ["undo"] = "Reverting the PR is enough.",
            ["recommendation"] = recommendation,
            ["why"] = "Every criterion has its test.",
        };
    }

    private static JsonObject Approval(JsonObject? card)
    {
        var review = ReviewSchemaTests.Review("approve");
        review.Remove("card");
        if (card is not null)
        {
            review["card"] = card;
        }

        return review;
    }

    [Fact]
    public void An_approval_needs_a_card_and_the_other_verdicts_dont()
    {
        Assert.Empty(Schemas.Validate("review.schema.json", Approval(Card())));
        Assert.NotEmpty(Schemas.Validate("review.schema.json", Approval(null)));
        Assert.Empty(Schemas.Validate("review.schema.json", ReviewSchemaTests.Review("changes", spec: [ReviewSchemaTests.Finding("major")])));
    }

    [Theory]
    [InlineData("departures")]
    [InlineData("dangers")]
    [InlineData("not_working_yet")]
    [InlineData("undo")]
    public void A_card_that_leaves_a_question_out_is_rejected(string field)
    {
        var card = Card();
        card.Remove(field);
        Assert.NotEmpty(Schemas.Validate("review.schema.json", Approval(card)));
    }

    [Fact]
    public void The_card_is_one_line_masked_cut_and_counts_the_criteria_itself()
    {
        var output = Approval(Card(dangers: ["one\ntwo", new string('x', 290), "ghp_" + new string('a', 36), "a fourth"]));
        var card = ReviewCard.Of(output)!;

        Assert.Equal(3, card.Dangers.Count);
        Assert.Equal("one two", card.Dangers[0]);
        Assert.InRange(card.Dangers[1].Length, 1, ReviewCard.TextMax);
        Assert.DoesNotContain("ghp_a", card.Dangers[2], StringComparison.Ordinal);
        Assert.Equal(2, card.CriteriaMet);
        Assert.Null(ReviewCard.Of(Approval(null)));
        Assert.Null(ReviewCard.Of(null));
    }

    [Fact]
    public void An_unclear_recommendation_reads_as_wait() =>
        Assert.Equal(ReviewCard.Wait, ReviewCard.Of(Approval(Card(recommendation: "sure")))!.Recommendation);

    [Fact]
    public void The_comment_carries_the_card_without_its_empty_parts()
    {
        var md = OutputMarkdown.Render("reviewer", Approval(Card(departures: ["Signed-out visitors go to the sign-in page."])), null).ReplaceLineEndings("\n");

        Assert.StartsWith("## Review: approved\n", md, StringComparison.Ordinal);
        Assert.Contains("- **Recommendation:** merge. Every criterion has its test.", md, StringComparison.Ordinal);
        Assert.Contains("- **Not in the spec:** Signed-out visitors go to the sign-in page.", md, StringComparison.Ordinal);
        Assert.DoesNotContain("Watch out", md, StringComparison.Ordinal);
        Assert.DoesNotContain("Before", md, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("src/Orders.cs", "code")]
    [InlineData("cmd/server/main.go", "code")]
    [InlineData("tests/Shop.Tests/OrderTests.cs", "tests")]
    [InlineData("web/src/cart.test.ts", "tests")]
    [InlineData("pkg/cart_test.go", "tests")]
    [InlineData("README.md", "docs")]
    [InlineData("design/issue-7/mockup/index.html", "design")]
    [InlineData("package-lock.json", "generated")]
    [InlineData("src/Db/Migrations/20261201_Init.Designer.cs", "generated")]
    public void Lines_count_by_what_the_file_is(string path, string kind)
    {
        var size = JsonSerializer.SerializeToNode(PrSize.Of([(path, 12)]), EventLog.Json)!;
        Assert.Equal(12, size[kind]!.GetValue<int>());
        Assert.Equal(12, Kinds.Sum(k => size[k]!.GetValue<int>()));
        Assert.Equal(1, size["files"]!.GetValue<int>());
    }

    // ---------- the panel ----------

    private static JsonObject Event(string stage, string outcome, int minutesAgo, string sha, JsonObject? extra = null)
    {
        var e = new JsonObject
        {
            ["ts"] = Now.AddMinutes(-minutesAgo).ToString("O"),
            ["repo"] = Repo,
            ["issue"] = 9,
            ["pr"] = 12,
            ["stage"] = stage,
            ["actor"] = stage,
            ["outcome"] = outcome,
            ["head_sha"] = sha,
        };
        foreach (var (key, value) in extra ?? [])
        {
            e[key] = value?.DeepClone();
        }

        return e;
    }

    private static JsonObject Approved(JsonObject card, string? sha = null) =>
        Event("reviewer", "approve", 9, sha ?? Head, new JsonObject { ["card"] = JsonSerializer.SerializeToNode(ReviewCard.Of(Approval(card)), EventLog.Json) });

    private static JsonObject Held(string tier) => Event("merge_gate", "attention", 5, Head, new JsonObject
    {
        ["risk_tier"] = tier,
        ["reason"] = "risk:high because of authentication (1 file)",
        ["pr_size"] = JsonSerializer.SerializeToNode(PrSize.Of([("src/a.cs", 40), ("tests/a.cs", 60)]), EventLog.Json),
    });

    private static WaitItem Waiting(params JsonObject[] events) =>
        Assert.Single(DashboardTests.Build([new StatusIssue(9, "a ticket", ["status:ready-to-merge", "attention:needs-human"])], events).WaitsForYou);

    [Fact]
    public void A_held_pr_shows_the_reviewer_s_card_and_the_factory_s_facts()
    {
        var card = Waiting(Approved(Card()), Held("high")).Card!;

        Assert.True(card.Full);
        Assert.Equal("Callers can ask whether the service is up.", card.Review.Change);
        Assert.Equal("risk:high because of authentication (1 file)", card.Held);
        Assert.Equal((40, 60), (card.Size!.Code, card.Size.Tests));
        Assert.Equal("2 acceptance criteria met, reviewed at aaaaaaaaaaaa", card.Proof);
    }

    [Fact]
    public void Only_a_pr_with_something_to_weigh_gets_the_full_card()
    {
        Assert.False(Waiting(Approved(Card()), Held("medium")).Card!.Full);
        Assert.True(Waiting(Approved(Card(departures: ["Adds a second endpoint."])), Held("medium")).Card!.Full);
        Assert.True(Waiting(Approved(Card(dangers: ["Deletes without asking."])), Held("medium")).Card!.Full);
        Assert.True(Waiting(Approved(Card(missing: ["Nothing reads the setting."])), Held("medium")).Card!.Full);
        Assert.True(Waiting(Approved(Card(recommendation: "wait")), Held("medium")).Card!.Full);
    }

    [Fact]
    public void A_card_of_another_commit_or_an_older_approval_isn_t_shown()
    {
        Assert.Null(Waiting(Approved(Card(), new string('b', 40)), Held("high")).Card);
        Assert.Null(Waiting(Approved(Card()), Event("reviewer", "changes", 7, Head), Held("high")).Card);
        Assert.Null(Waiting(Event("reviewer", "approve", 9, Head), Held("high")).Card);   // recorded before ADR-141
        Assert.NotEmpty(Waiting(Event("reviewer", "approve", 9, Head), Held("high")).Summary);
    }

    [Fact]
    public void The_card_s_prompt_schema_and_page_name_no_product()
    {
        var card = File.ReadAllText(Path.Combine(Paths.Root, "factory", "prompts", "reviewer.md"));
        var schema = File.ReadAllText(Path.Combine(Paths.Root, "factory", "schemas", "review.schema.json"));
        foreach (var product in Directory.GetDirectories(Path.Combine(Paths.Root, "products")).Select(d => Path.GetFileName(d)!).Append("job-radar"))   // retired (ADR-163)
        {
            Assert.DoesNotContain(product, card, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(product, schema, StringComparison.OrdinalIgnoreCase);
        }
    }
}
