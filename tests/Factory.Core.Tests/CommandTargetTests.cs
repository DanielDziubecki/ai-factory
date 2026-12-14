using Factory.Core.Commands;
using Factory.Core.GitHub;
using Factory.Core.Stages;
using Xunit;

namespace Factory.Core.Tests;

// ADR-039: a command on the factory's PR applies to the issue its branch is for.

public sealed class CommandTargetTests
{
    private sealed class Gh(string issue, string? pull = null) : IGh
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add(args);
            var body = args[1].Contains("/pulls/", StringComparison.Ordinal) ? pull ?? "" : issue;
            return Task.FromResult(new AgentResult(0, body, "", false, TimeSpan.Zero));
        }
    }

    private const string Pr = """{"number":27,"pull_request":{"url":"x"}}""";

    private static string Pull(string branch, string? from = "o/shop")
    {
        var repo = from is null ? "null" : "{\"full_name\":\"" + from + "\"}";
        return "{\"head\":{\"ref\":\"" + branch + "\",\"repo\":" + repo + "}}";
    }

    [Fact]
    public async Task A_comment_on_an_issue_stays_on_the_issue()
    {
        var gh = new Gh("""{"number":9}""");

        var t = await CommandTarget.ResolveAsync(gh, "o/shop", 9, CancellationToken.None);

        Assert.Equal(new CommandTarget(9, null, null), t);
        Assert.Single(gh.Calls);
    }

    [Fact]
    public async Task A_comment_on_the_factorys_pr_goes_to_its_issue()
    {
        var t = await CommandTarget.ResolveAsync(new Gh(Pr, Pull("factory/9-opentelemetry-baseline")), "o/shop", 27, CancellationToken.None);

        Assert.Equal(new CommandTarget(9, 27, null), t);
    }

    [Theory]
    [InlineData("feature/9-x", "o/shop")]          // not a factory branch
    [InlineData("factory/9-x", "mallory/shop")]   // a fork's branch named like the factory's
    [InlineData("factory/9-x", null)]             // a deleted fork
    [InlineData("factory/0-x", "o/shop")]
    public async Task Any_other_pr_refuses_the_command(string branch, string? from)
    {
        var t = await CommandTarget.ResolveAsync(new Gh(Pr, Pull(branch, from)), "o/shop", 27, CancellationToken.None);

        Assert.Equal(27, t.Issue);
        Assert.Equal(27, t.FromPr);
        Assert.Contains("commands go on the issue", t.Refused, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_repo_matches_without_regard_to_case() =>
        Assert.Equal(9, (await CommandTarget.ResolveAsync(new Gh(Pr, Pull("factory/9-x", "O/Shop")), "o/shop", 27, CancellationToken.None)).Issue);

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"number":27}""")]
    public void A_broken_pull_answer_is_an_error_not_a_guess(string pull) =>
        Assert.Throws<InvalidOperationException>(() => CommandTarget.FromPull("o/shop", 27, pull));

    [Fact]
    public async Task A_failed_read_is_an_error()
    {
        var gh = new FailingGh();

        await Assert.ThrowsAsync<InvalidOperationException>(() => CommandTarget.ResolveAsync(gh, "o/shop", 9, CancellationToken.None));
    }

    private sealed class FailingGh : IGh
    {
        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken) =>
            Task.FromResult(new AgentResult(1, "", "HTTP 404", false, TimeSpan.Zero));
    }

    [Fact]
    public void The_factorys_branch_names_its_issue() =>
        Assert.Equal(9, MergeWatch.IssueOf("factory/9-opentelemetry-baseline-with-optional"));
}
