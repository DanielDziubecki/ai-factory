using System.Text.Json.Nodes;
using Factory.Core.Stages;

namespace Factory.Core.Tests;

// Models can't count characters: text a little over a maxLength passes instead of costing a full second run (ADR-131).
public sealed class SchemaLengthSlackTests
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly SchemaValidator Schemas = new(Paths.Schemas);

    private static JsonObject Development(string summary, string title = "Add the health endpoint") => new()
    {
        ["title"] = title,
        ["about"] = "Tells whether the service is up.",
        ["behavior"] = new JsonArray(new JsonObject { ["change"] = "new", ["text"] = "GET /health answers 200." }),
        ["summary"] = summary,
        ["tests"] = new JsonArray(new JsonObject { ["criterion"] = "AC1", ["test"] = "tests/Api.Tests/HealthTests.cs | Answers_200" }),
        ["injection_suspected"] = false,
    };

    [Theory]
    [InlineData(3001)]
    [InlineData(3750)]
    public void A_summary_up_to_a_quarter_over_its_limit_passes(int length) =>
        Assert.Empty(Schemas.ValidateAnswer("development.schema.json", Development(new string('x', length))));

    [Fact]
    public void A_summary_more_than_a_quarter_over_its_limit_still_fails()
    {
        var errors = Schemas.ValidateAnswer("development.schema.json", Development(new string('x', 3751)));

        Assert.Contains(errors, e => e.StartsWith("/summary: maxLength", StringComparison.Ordinal));
    }

    [Fact]
    public void Only_the_field_past_its_slack_is_named_in_the_errors()
    {
        // the summary is within slack, the title is not: the retry asks for the title alone
        var errors = Schemas.ValidateAnswer("development.schema.json", Development(new string('x', 3200), title: new string('t', 100)));

        var error = Assert.Single(errors);
        Assert.StartsWith("/title: maxLength", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Slack_never_excuses_another_kind_of_error()
    {
        var output = Development(new string('x', 3100));
        output.Remove("tests");

        Assert.Contains(Schemas.ValidateAnswer("development.schema.json", output), e => e.Contains("tests", StringComparison.Ordinal));
    }

    [Fact]
    public void The_factorys_own_records_get_no_slack() =>
        Assert.NotEmpty(Schemas.Validate("development.schema.json", Development(new string('x', 3001))));

    [Fact]
    public void Text_in_an_array_item_gets_the_same_slack()
    {
        var output = Development("Adds GET /health.");
        output["tests"] = new JsonArray(new JsonObject { ["criterion"] = "AC1", ["test"] = new string('t', 360) });

        Assert.Empty(Schemas.ValidateAnswer("development.schema.json", output));
    }
}
