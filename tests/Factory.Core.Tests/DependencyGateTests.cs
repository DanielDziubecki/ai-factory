using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Stages;
using Xunit;

namespace Factory.Core.Tests;

// Tests for the developer stage's dependency check (ADR-155): a run by hand or from the tick waits,
// without escalating, while an issue it builds on is open and not merged. GitHub is a fake.

public sealed class DependencyGateTests
{
    /// <summary>Answers `issue view N` with each issue's state and status label; records every call.</summary>
    private sealed class Gh(params (int Number, string State, string Status)[] issues) : IGh
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public bool Fail { get; init; }

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add(args);
            if (Fail)
            {
                return Task.FromResult(new AgentResult(1, "", "HTTP 502", false, TimeSpan.Zero));
            }

            var number = int.Parse(args[2], CultureInfo.InvariantCulture);
            var (_, state, status) = issues.Single(i => i.Number == number);
            var json = new JsonObject
            {
                ["state"] = state,
                ["labels"] = new JsonArray(new JsonObject { ["name"] = "status:" + status }, new JsonObject { ["name"] = "type:feature" }),
            };
            return Task.FromResult(new AgentResult(0, json.ToJsonString(), "", false, TimeSpan.Zero));
        }
    }

    [Fact]
    public async Task An_open_dependency_in_review_blocks_the_developer_and_is_named()
    {
        var gh = new Gh((5, "OPEN", "in-review"));

        var blocker = await DependencyGate.BlockerAsync(gh, "o/shop", 8, [5], CancellationToken.None);

        Assert.Equal(5, blocker);
        Assert.Equal("it waits for #5 to merge or close", Tick.WaitReason(blocker!.Value));
    }

    [Theory]
    [InlineData("OPEN", "merged")]
    [InlineData("OPEN", "deployed")]
    [InlineData("CLOSED", "in-review")]
    public async Task A_merged_deployed_or_closed_dependency_does_not_block(string state, string status)
    {
        var gh = new Gh((5, state, status));

        Assert.Null(await DependencyGate.BlockerAsync(gh, "o/shop", 8, [5], CancellationToken.None));
    }

    [Fact]
    public async Task The_first_open_dependency_is_named()
    {
        var gh = new Gh((5, "OPEN", "merged"), (6, "OPEN", "in-dev"));

        Assert.Equal(6, await DependencyGate.BlockerAsync(gh, "o/shop", 8, [5, 6], CancellationToken.None));
    }

    [Fact]
    public async Task Without_dependencies_github_is_not_asked_and_nothing_blocks()
    {
        var gh = new Gh();

        Assert.Null(await DependencyGate.BlockerAsync(gh, "o/shop", 8, [], CancellationToken.None));
        Assert.Empty(gh.Calls);
    }

    [Fact]
    public async Task The_issues_own_number_never_blocks_it()
    {
        var gh = new Gh((8, "OPEN", "in-dev"));

        Assert.Null(await DependencyGate.BlockerAsync(gh, "o/shop", 8, [8], CancellationToken.None));
        Assert.Empty(gh.Calls);
    }

    [Fact]
    public async Task A_failed_github_read_stops_the_run_instead_of_starting_it()
    {
        var gh = new Gh { Fail = true };

        await Assert.ThrowsAsync<InvalidOperationException>(() => DependencyGate.BlockerAsync(gh, "o/shop", 8, [5], CancellationToken.None));
    }
}
