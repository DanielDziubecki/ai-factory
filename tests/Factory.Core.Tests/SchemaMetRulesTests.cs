using System.Text.Json.Nodes;
using Factory.Core.Stages;
using Xunit;

namespace Factory.Core.Tests;

/// <summary>A rule the answer meets is never listed among its errors, and never gets it rejected (ADR-147).</summary>
public sealed class SchemaMetRulesTests
{
    private static readonly SchemaValidator Schemas = new(FactoryPaths.Discover(AppContext.BaseDirectory).Schemas);

    private static JsonObject Finding(string severity) => new()
    {
        ["file"] = "src/A.cs",
        ["line"] = 3,
        ["severity"] = severity,
        ["issue"] = "the check runs right after the flush, with no wait",
        ["suggestion"] = "wait for the event",
    };

    // an approval as the reviewer writes it: a minor finding, and an explicit null where the schema allows one
    private static JsonObject Approval(params JsonNode[] findings) => new()
    {
        ["verdict"] = "approve",
        ["card"] = ReviewCardTests.Card(),
        ["summary"] = "It does what the spec asks for, with a test for each criterion.",
        ["standards_findings"] = new JsonArray(findings),
        ["spec_findings"] = new JsonArray(),
        ["acceptance_check"] = new JsonArray(new JsonObject { ["id"] = "AC1", ["status"] = "met", ["evidence"] = "ATests.Works" }),
        ["risk_raise"] = null,
        ["injection_suspected"] = false,
    };

    [Fact]
    public void An_approval_with_a_minor_finding_is_valid() =>
        Assert.Empty(Schemas.ValidateAnswer("review.schema.json", Approval(Finding("minor"))));

    [Fact]
    public void An_approval_whose_only_fault_is_text_a_little_too_long_passes()
    {
        var limit = JsonNode.Parse(Schemas.Text("review.schema.json"))!["properties"]!["brief"]!["maxLength"]!.GetValue<int>();
        var output = Approval(Finding("minor"));
        output["brief"] = new string('x', limit + 5);

        Assert.Empty(Schemas.ValidateAnswer("review.schema.json", output));
        Assert.Single(Schemas.Validate("review.schema.json", output));
    }

    [Fact]
    public void A_real_error_is_listed_alone()
    {
        var output = Approval(Finding("minor"));
        output["summary"] = 7;

        var error = Assert.Single(Schemas.ValidateAnswer("review.schema.json", output));

        Assert.StartsWith("/summary: type:", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("blocker")]
    [InlineData("major")]
    public void An_approval_with_a_blocking_finding_is_still_rejected(string severity) =>
        Assert.NotEmpty(Schemas.ValidateAnswer("review.schema.json", Approval(Finding("minor"), Finding(severity))));

    [Fact]
    public void Changes_without_anything_to_change_are_still_rejected()
    {
        var output = Approval();
        output["verdict"] = "changes";
        output["brief"] = "Decide whether to keep the filter.";

        Assert.NotEmpty(Schemas.ValidateAnswer("review.schema.json", output));
    }

    [Fact]
    public void A_value_no_branch_allows_is_still_rejected()
    {
        var output = Approval(Finding("minor"));
        output["risk_raise"] = "enormous";

        Assert.Contains(Schemas.ValidateAnswer("review.schema.json", output), e => e.StartsWith("/risk_raise: ", StringComparison.Ordinal));
    }
}
