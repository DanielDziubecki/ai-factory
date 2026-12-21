using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Stages;

namespace Factory.Core.Tests;

// ADR-133: a later review round reads what changed since the last review; after changes asked on two commits, it looks for their cause.
public sealed class ReviewRoundsTests
{
    private const string Factory = "factory-bot";
    private static readonly string A = new('a', 40);
    private static readonly string B = new('b', 40);
    private static readonly string C = new('c', 40);

    private static IssueComment Review(string verdict, string sha, string author = Factory)
    {
        var output = new JsonObject
        {
            ["verdict"] = verdict,
            ["summary"] = "Checked.",
            ["brief"] = "The retry path still drops the error; fix it so the run can merge.",
            ["acceptance_check"] = new JsonArray(),
            ["spec_findings"] = new JsonArray(),
            ["standards_findings"] = new JsonArray(),
        };
        var pr = new PullRequestSnapshot(5, "https://github.com/o/shop/pull/5", "t", "b", "factory/7-x", sha, Factory, true, false, []);
        return new IssueComment(author, OutputMarkdown.Review(DeveloperThread.Reviewer, output, "trace", pr));
    }

    [Fact]
    public void Earlier_reviews_are_read_with_their_verdict_and_commit()
    {
        var rounds = ReviewRounds.Read([Review("changes", A), new IssueComment("someone", "## Review: approved"), Review("approve", B)], Factory);

        Assert.Equal([new ReviewRound(ReviewRounds.ChangesRequested, A), new ReviewRound(ReviewRounds.Approved, B)], rounds);
    }

    [Fact]
    public void A_review_written_by_another_account_does_not_count()
    {
        Assert.Empty(ReviewRounds.Read([Review("changes", A, author: "someone")], Factory));
    }

    [Fact]
    public void The_first_review_and_the_same_commit_again_are_initial()
    {
        Assert.Equal(ReviewMode.Initial, ReviewRounds.Mode([], A));
        Assert.Equal(ReviewMode.Initial, ReviewRounds.Mode([new(ReviewRounds.ChangesRequested, A)], A));
        Assert.Equal(ReviewMode.Initial, ReviewRounds.Mode([new(ReviewRounds.Approved, A)], B));
    }

    [Fact]
    public void Changes_asked_on_one_earlier_commit_make_a_re_review()
    {
        var rounds = new[] { new ReviewRound(ReviewRounds.ChangesRequested, A) };

        Assert.Equal(ReviewMode.ReReview, ReviewRounds.Mode(rounds, B));
        Assert.Equal(A, ReviewRounds.Previous(rounds, B)!.Sha);
    }

    [Fact]
    public void Changes_asked_on_two_commits_since_the_last_approval_make_convergence()
    {
        var rounds = new[] { new ReviewRound(ReviewRounds.ChangesRequested, A), new ReviewRound(ReviewRounds.ChangesRequested, B) };

        Assert.Equal(ReviewMode.Convergence, ReviewRounds.Mode(rounds, C));
    }

    [Fact]
    public void An_approval_starts_the_count_again()
    {
        var rounds = new[]
        {
            new ReviewRound(ReviewRounds.ChangesRequested, A),
            new ReviewRound(ReviewRounds.Approved, B),
            new ReviewRound(ReviewRounds.ChangesRequested, B),
        };

        Assert.Equal(ReviewMode.ReReview, ReviewRounds.Mode(rounds, C));
    }

    [Fact]
    public void A_re_review_gets_the_factory_note_and_the_diff_since_the_last_review()
    {
        var inputs = ReviewRounds.Inputs("o/shop", 5, ReviewMode.ReReview, new(ReviewRounds.ChangesRequested, A), B, "diff --git a/x b/x");

        Assert.Equal(2, inputs.Count);
        Assert.True(inputs[0].Trusted);
        Assert.Contains("Mode: re-review", inputs[0].Text, StringComparison.Ordinal);
        Assert.False(inputs[1].Trusted);   // code: the injection gate reads it
        Assert.Contains("changes since the last review", inputs[1].Source, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_the_diff_the_note_says_so()
    {
        var inputs = ReviewRounds.Inputs("o/shop", 5, ReviewMode.Convergence, new(ReviewRounds.ChangesRequested, A), B, null);

        var note = Assert.Single(inputs);
        Assert.Contains("Mode: convergence", note.Text, StringComparison.Ordinal);
        Assert.Contains("couldn't be read", note.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void An_initial_review_gets_no_extra_input() =>
        Assert.Empty(ReviewRounds.Inputs("o/shop", 5, ReviewMode.Initial, null, A, null));

    private sealed class Gh(int exit, string stdout) : IGh
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add(args);
            return Task.FromResult(new AgentResult(exit, stdout, "", false, TimeSpan.Zero));
        }
    }

    [Fact]
    public async Task The_diff_since_comes_from_github_s_compare_of_the_two_commits()
    {
        var gh = new Gh(0, "diff --git a/x b/x");

        Assert.Equal("diff --git a/x b/x", await ReviewRounds.SinceAsync(gh, "o/shop", A, B, CancellationToken.None));
        Assert.Equal($"repos/o/shop/compare/{A}...{B}", gh.Calls[0][^1]);
        Assert.Null(await ReviewRounds.SinceAsync(new Gh(1, ""), "o/shop", A, B, CancellationToken.None));
        Assert.Null(await ReviewRounds.SinceAsync(gh, "o/shop", "not-a-sha", B, CancellationToken.None));
    }
}
