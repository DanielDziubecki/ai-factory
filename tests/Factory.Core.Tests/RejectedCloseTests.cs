using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Xunit;

namespace Factory.Core.Tests;

// ADR-102: a rejected issue is closed as not planned by the tick.

public sealed class RejectedCloseTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-rejected-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private EventLog Events => new(Path.Combine(_tmp, "events.jsonl"));

    private sealed class Gh(int exit = 0) : IGh
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add(args);
            return Task.FromResult(new AgentResult(exit, "", exit == 0 ? "" : "GraphQL: Something went wrong", false, TimeSpan.Zero));
        }
    }

    private static readonly OpenIssue[] Issues =
    [
        new(1, ["status:rejected", "friction"]),
        new(2, ["status:needs-human"]),
        new(3, ["status:rejected", "status:refining"]),   // two statuses: the repair's to fix, not this
        new(4, ["type:feature"]),
    ];

    [Fact]
    public void Only_an_issue_whose_one_status_is_rejected_is_closed() => Assert.Equal([1], RejectedClose.Plan(Issues));

    [Fact]
    public async Task It_closes_as_not_planned_and_records_it()
    {
        var gh = new Gh();

        Assert.Equal([1], await new RejectedClose(gh, Events).RunAsync("o/shop", Issues, apply: true, CancellationToken.None));

        Assert.Equal(["issue", "close", "1", "--repo", "o/shop", "--reason", "not planned"], gh.Calls.Single());
        var e = JsonNode.Parse(File.ReadAllLines(Events.Path).Single())!.AsObject();
        Assert.Equal((RejectedClose.Stage, RejectedClose.Outcome, 1), (e["stage"]!.ToString(), e["outcome"]!.ToString(), e["issue"]!.GetValue<int>()));
        Assert.Null(e["model"]);   // not a run: the daily limit and the breaker ignore it
        Assert.Empty(new SchemaValidator(Paths.Schemas).Validate("event.schema.json", e));
    }

    [Fact]
    public async Task A_dry_run_closes_nothing_and_a_failed_close_says_so()
    {
        var dry = new Gh();
        Assert.Equal([1], await new RejectedClose(dry, Events).RunAsync("o/shop", Issues, apply: false, CancellationToken.None));
        Assert.Empty(dry.Calls);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new RejectedClose(new Gh(exit: 1), Events).RunAsync("o/shop", Issues, apply: true, CancellationToken.None));
        Assert.Contains("gh issue close 1 failed", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Events.Path));
    }
}
