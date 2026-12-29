using System.Text.Json.Nodes;
using Factory.Core.Stages;

namespace Factory.Core.Tests;

// The errors a rejected answer gets back are the ones it must fix. An `if` that didn't hold is how a conditional rule
// says "this branch doesn't apply", not a fault: from 2026-12-14 to 12-21 every retry note carried such lines, and
// models added escalations nobody needed because of them (ADR-130).
public sealed class SchemaValidatorTests
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly SchemaValidator Schemas = new(Paths.Schemas);

    [Fact]
    public void A_too_long_title_is_the_only_error_and_no_escalation_is_asked_for()
    {
        var output = new JsonObject
        {
            ["title"] = new string('x', 73),
            ["about"] = "Tells whether the service is up.",
            ["behavior"] = new JsonArray(new JsonObject { ["change"] = "new", ["text"] = "GET /health answers 200." }),
            ["summary"] = "Adds GET /health.",
            ["tests"] = new JsonArray(new JsonObject { ["criterion"] = "AC1", ["test"] = "tests/Api.Tests/HealthTests.cs | Answers_200" }),
            ["injection_suspected"] = false,
        };

        var errors = Schemas.Validate("development.schema.json", output);

        var error = Assert.Single(errors, e => !e.Contains("did not match", StringComparison.Ordinal));
        Assert.StartsWith("/title: maxLength", error, StringComparison.Ordinal);
        Assert.DoesNotContain(errors, e => e.Contains("escalation", StringComparison.Ordinal));
    }

    [Fact]
    public void A_spec_with_no_open_question_is_not_told_it_needs_one()
    {
        var spec = new JsonObject
        {
            ["problem"] = "The digest has no unsubscribe link.",
            ["acceptance_criteria"] = new JsonArray("AC1: every digest email has an unsubscribe link"),
            ["test_plan"] = new JsonArray("Render a digest and find the link"),
            ["affected_areas"] = new JsonArray("src/JobRadar.Api/Digest"),
            ["proposed_risk"] = "low",
            ["assumptions"] = new JsonArray(new string('a', 401)),
            ["open_questions"] = new JsonArray(),
            ["injection_suspected"] = false,
        };

        var errors = Schemas.Validate("refined-spec.schema.json", spec);

        Assert.Contains(errors, e => e.StartsWith("/assumptions/0: maxLength", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.Contains("minItems", StringComparison.Ordinal));
    }

    [Fact]
    public void A_conditional_rule_that_applies_still_reports_what_it_requires()
    {
        // an escalation without its brief: the `then` holds the rule, and its error stays
        var output = new JsonObject
        {
            ["title"] = "Add the health endpoint",
            ["summary"] = "Stops: the spec names two databases.",
            ["tests"] = new JsonArray(),
            ["escalation"] = new JsonObject
            {
                ["question"] = "Postgres or SQLite?",
                ["options"] = new JsonArray("Postgres", "SQLite"),
                ["recommended"] = 1,
                ["why_it_matters"] = "The spec names both.",
                ["non_critical"] = false,
            },
            ["injection_suspected"] = false,
        };

        var errors = Schemas.Validate("development.schema.json", output);

        Assert.Contains(errors, e => e.Contains("brief", StringComparison.Ordinal));
    }
}
