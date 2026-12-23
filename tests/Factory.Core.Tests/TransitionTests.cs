using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Core.Tests;

public class TransitionRulesTests
{
    // the real config files, so a typo in transitions.yml, labels.yml or models.yml fails here
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly TransitionRules Rules = TransitionRules.Load(Paths);

    private static readonly HashSet<string> Statuses = new(StringComparer.Ordinal) { "a", "b", "c", "needs-human", "rejected" };
    private static readonly HashSet<string> Actors = new(StringComparer.Ordinal) { "stage", "human", "system" };

    private static TransitionRules Parse(string yaml) => TransitionRules.Parse(yaml, Statuses, Actors);

    [Theory]
    // every row of factory/config/transitions.yml that doesn't leave needs-human
    [InlineData("proposed", "planned", "triage", "accept")]
    [InlineData("proposed", "rejected", "triage", "duplicate")]
    [InlineData("proposed", "needs-human", "triage", "escalate")]
    [InlineData("planned", "refining", "system", "picked")]
    [InlineData("refining", "critique", "refiner", "done")]
    [InlineData("refining", "needs-human", "refiner", "escalate")]
    [InlineData("critique", "ready", "spec_critic", "approve")]
    [InlineData("critique", "refining", "spec_critic", "changes")]
    [InlineData("critique", "needs-human", "spec_critic", "escalate")]
    [InlineData("ready", "in-dev", "system", "picked")]
    [InlineData("in-dev", "in-review", "developer", "pr_opened")]
    [InlineData("in-dev", "needs-human", "developer", "escalate")]
    [InlineData("in-review", "in-dev", "reviewer", "changes")]
    [InlineData("in-review", "ready-to-merge", "system", "checks_green_and_approved")]
    [InlineData("in-review", "needs-human", "system", "checks_failed")]
    [InlineData("in-review", "needs-human", "system", "not_mergeable")]
    [InlineData("in-review", "needs-human", "reviewer", "escalate")]
    [InlineData("ready-to-merge", "merged", "system", "auto_merge")]
    [InlineData("ready-to-merge", "needs-human", "system", "attention")]
    [InlineData("ready-to-merge", "needs-human", "system", "high_risk")]
    [InlineData("ready-to-merge", "in-dev", "human", "rebuild")]   // ADR-158: Daniel's /rebuild
    [InlineData("merged", "deployed", "system", "deploy_healthy")]
    [InlineData("merged", "needs-human", "system", "rollback_failed")]
    public void Listed_transitions_are_allowed(string from, string to, string by, string on) =>
        Assert.True(Rules.Check(from, to, by, on).Allowed);

    [Theory]
    [InlineData("planned", "ready", "system", "picked")]          // skips the spec loop
    [InlineData("proposed", "planned", "planner", "accept")]      // right move, wrong actor
    [InlineData("critique", "ready", "refiner", "approve")]       // the author can't approve its own spec
    [InlineData("in-review", "ready-to-merge", "reviewer", "checks_green_and_approved")] // only code decides merges
    [InlineData("ready-to-merge", "merged", "reviewer", "auto_merge")]
    [InlineData("in-review", "merged", "system", "auto_merge")]           // the gate merges only from ready-to-merge
    [InlineData("in-dev", "in-review", "developer", "done")]      // right move, wrong outcome
    [InlineData("in-dev", "merged", "developer", "pr_opened")]
    [InlineData("deployed", "planned", "system", "picked")]
    [InlineData("rejected", "planned", "human", "approve")]       // human exits are needs-human, or /rebuild from ready-to-merge (ADR-158)
    [InlineData("planned", "refining", "human", "picked")]
    public void Unlisted_transitions_are_rejected(string from, string to, string by, string on)
    {
        var check = Rules.Check(from, to, by, on);
        Assert.False(check.Allowed);
        Assert.Contains("transitions.yml", check.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("refining", "refining", "answer")]      // refiner asked, the answer goes back to it
    [InlineData("critique", "refining", "answer")]      // spec critic asked, the spec goes back to refining
    [InlineData("critique", "ready", "approve")]        // spec critic asked, the human approves the spec
    [InlineData("in-dev", "in-dev", "answer")]          // developer asked
    [InlineData("in-review", "in-dev", "answer")]       // reviewer asked, the work goes back to development
    [InlineData("proposed", "planned", "approve")]      // triage asked, the proposal is approved
    [InlineData("ready-to-merge", "merged", "approve")] // a high-risk merge approved
    [InlineData("merged", "merged", "approve")]         // a failed rollback acknowledged
    public void Needs_human_returns_to_where_the_escalation_came_from(string origin, string to, string on) =>
        Assert.True(Rules.Check("needs-human", to, "human", on, origin).Allowed);

    [Theory]
    [InlineData("refining", "in-dev", "answer")]        // an answer to a spec question can't start development
    [InlineData("refining", "planned", "approve")]
    [InlineData("refining", "merged", "approve")]
    [InlineData("refining", "ready", "approve")]         // a spec question can't skip the critic
    [InlineData("in-review", "ready", "approve")]
    [InlineData("critique", "in-dev", "answer")]
    [InlineData("in-dev", "refining", "answer")]
    [InlineData("in-dev", "merged", "approve")]         // a developer's question can't end in a merge
    [InlineData("in-review", "merged", "approve")]      // nor a reviewer's
    [InlineData("proposed", "merged", "approve")]
    [InlineData("proposed", "in-dev", "answer")]
    [InlineData("ready-to-merge", "planned", "approve")]
    public void Needs_human_cannot_jump_elsewhere(string origin, string to, string on)
    {
        var check = Rules.Check("needs-human", to, "human", on, origin);
        Assert.False(check.Allowed);
        Assert.Contains(origin, check.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("refining")]
    [InlineData("in-dev")]
    [InlineData("ready-to-merge")]
    [InlineData(null)]
    public void Reject_is_always_a_way_out_of_needs_human(string? origin) =>
        Assert.True(Rules.Check("needs-human", "rejected", "human", "reject", origin).Allowed);

    [Theory]
    [InlineData("planned", "approve")]
    [InlineData("refining", "answer")]
    [InlineData("in-dev", "answer")]
    [InlineData("merged", "approve")]
    public void Unknown_origin_allows_only_reject(string to, string on)
    {
        var check = Rules.Check("needs-human", to, "human", on, origin: null);
        Assert.False(check.Allowed);
        Assert.Contains("origin", check.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ready")]     // nothing escalates from ready, so no escalation came from there
    [InlineData("planned")]
    [InlineData("deployed")]
    [InlineData("needs-human")]
    [InlineData("nonsense")]
    public void An_origin_without_an_escalation_edge_is_rejected(string origin)
    {
        // ready → in-dev exists, and needs-human → in-dev exists, but no escalation leaves ready
        var check = Rules.Check("needs-human", "in-dev", "human", "answer", origin);
        Assert.False(check.Allowed);
        Assert.Contains("origin", check.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Needs_human_exits_belong_to_humans()
    {
        var check = Rules.Check("needs-human", "refining", "refiner", "answer", "refining");
        Assert.False(check.Allowed);
    }

    [Theory]
    [InlineData("planned", "planned", "system", "picked")]
    [InlineData("needs-human", "needs-human", "human", "answer")]
    public void Staying_put_is_not_a_move(string from, string to, string by, string on)
    {
        var check = Rules.Check(from, to, by, on, "refining");
        Assert.False(check.Allowed);
        Assert.Contains("same", check.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Planned", "refining", "system", "picked")]         // statuses are exact, lower case
    [InlineData("status:planned", "refining", "system", "picked")]  // bare names only; the CLI strips the prefix
    [InlineData("planned", "refining", "System", "picked")]
    [InlineData("planned", "refining", "system", "Picked")]
    [InlineData("planned", "refining", "", "picked")]
    [InlineData("planned", "unknown", "system", "picked")]
    public void Inputs_match_exactly(string from, string to, string by, string on) =>
        Assert.False(Rules.Check(from, to, by, on).Allowed);

    [Fact]
    public void Status_label_prefix_is_stripped_only_when_present()
    {
        Assert.Equal("planned", TransitionRules.BareStatus("status:planned"));
        Assert.Equal("planned", TransitionRules.BareStatus("planned"));
        Assert.Equal("risk:low", TransitionRules.BareStatus("risk:low"));
    }

    [Fact]
    public void Statuses_come_from_labels_yml()
    {
        var statuses = TransitionRules.StatusesFromLabels("""
            labels:
              - {name: "status:planned", color: "c5def5"}
              - {name: "risk:low", color: "c2e0c6"}
              - {name: "status:needs-human", color: "b60205"}
            """);
        Assert.Equal(["needs-human", "planned"], statuses.Order(StringComparer.Ordinal));
    }

    // the file itself is a brake: anything malformed fails loading instead of allowing less or more

    [Theory]
    [InlineData("")]
    [InlineData("transitions: []")]
    [InlineData("other: 1")]
    public void Empty_rules_fail_to_load(string yaml) =>
        Assert.Throws<FormatException>(() => Parse(yaml));

    [Theory]
    [InlineData("transitions:\n  - {to: b, by: stage, on: done}")]
    [InlineData("transitions:\n  - {from: a, by: stage, on: done}")]
    [InlineData("transitions:\n  - {from: a, to: b, on: done}")]
    [InlineData("transitions:\n  - {from: a, to: b, by: stage}")]
    [InlineData("transitions:\n  - {from: a, to: b, by: stage, on: \" \"}")]
    public void A_row_with_a_missing_field_fails_to_load(string yaml) =>
        Assert.Throws<FormatException>(() => Parse(yaml));

    [Theory]
    [InlineData("transitions:\n  - {from: x, to: b, by: stage, on: done}", "x")]
    [InlineData("transitions:\n  - {from: a, to: x, by: stage, on: done}", "x")]
    [InlineData("transitions:\n  - {from: a, to: b, by: refine, on: done}", "refine")]
    [InlineData("transitions:\n  - {from: a, to: a, by: stage, on: done}", "a")]
    public void A_row_with_an_unknown_name_fails_to_load(string yaml, string name)
    {
        var ex = Assert.Throws<FormatException>(() => Parse(yaml));
        Assert.Contains(name, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_keys_fail_to_load() =>
        Assert.Throws<FormatException>(() => Parse("transitions:\n  - {from: a, to: b, by: stage, on: done, when: always}"));

    [Fact]
    public void Broken_yaml_fails_to_load() =>
        Assert.Throws<FormatException>(() => Parse("transitions:\n  - {from: a, to: [b"));

    [Fact]
    public void Missing_config_files_fail_to_load() =>
        Assert.ThrowsAny<IOException>(() => TransitionRules.Load(new FactoryPaths(Path.Combine(AppContext.BaseDirectory, "no-such-root"))));

    [Fact]
    public void Every_actor_in_transitions_yml_is_a_role_human_or_system()
    {
        var roles = ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml")).Roles.Keys;
        Assert.All(Rules.All, t => Assert.True(roles.Contains(t.By) || t.By is "human" or "system", t.By));
    }
}
