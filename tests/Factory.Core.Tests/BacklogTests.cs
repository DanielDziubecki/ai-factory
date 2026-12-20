using System.Text.Json.Nodes;
using Factory.Core.Ui;

namespace Factory.Core.Tests;

public sealed class BacklogTests
{
    private static BacklogIssue I(int n, string status, bool closed = false, string title = "a ticket", string? milestone = null) =>
        new(n, title, closed, status.Length == 0 ? ["bug"] : ["bug", "status:" + status], milestone);

    [Fact]
    public void Merged_deployed_and_closed_tickets_are_done_the_rest_wait()
    {
        var p = Backlog.Progress([I(1, "merged"), I(2, "deployed"), I(3, "in-dev", closed: true), I(4, "ready"), I(5, "needs-human")]);

        Assert.Equal(3, p.All.Done);
        Assert.Equal(2, p.All.Waiting);
        Assert.Equal(5, p.All.Total);
        Assert.Equal(60, p.All.DonePercent);
        Assert.Equal(40, p.All.WaitingPercent);
    }

    [Fact]
    public void Rejected_ideas_plans_and_issues_without_a_status_are_left_out()
    {
        var p = Backlog.Progress([
            I(1, "rejected", closed: true),
            I(2, "rejected"),
            I(3, "idea"),
            I(4, "plan-review"),
            I(5, "planned", title: "Plan M2: the next milestone"),
            I(6, "", closed: true),
            I(7, "planned"),
        ]);

        Assert.Equal(1, p.All.Total);
        Assert.Equal(0, p.All.Done);
        Assert.Equal(1, p.All.Waiting);
    }

    [Fact]
    public void An_empty_backlog_is_zero_percent_both_ways()
    {
        var p = Backlog.Progress([I(1, "idea")]);

        Assert.Equal(0, p.All.Total);
        Assert.Equal(0, p.All.DonePercent);
        Assert.Equal(0, p.All.WaitingPercent);
        Assert.Empty(p.Milestones);
        Assert.Equal("0 of 0 done (0%), 0 waiting (0%)", Backlog.Line(p.All));
    }

    [Theory]
    [InlineData(1, 3, 33, 67)]
    [InlineData(2, 3, 67, 33)]
    [InlineData(1, 8, 13, 87)] // 12.5 rounds half away from zero
    [InlineData(1, 200, 1, 99)] // 0.5 rounds up
    [InlineData(3, 3, 100, 0)]
    public void Percents_are_whole_and_add_up_to_a_hundred(int done, int total, int donePercent, int waitingPercent)
    {
        var part = new BacklogPart("", done, total - done);

        Assert.Equal(donePercent, part.DonePercent);
        Assert.Equal(waitingPercent, part.WaitingPercent);
    }

    [Fact]
    public void Each_milestone_gets_its_own_part_in_title_order()
    {
        var p = Backlog.Progress([
            I(1, "merged", milestone: "M2: more"),
            I(2, "ready", milestone: "M1: first"),
            I(3, "deployed", milestone: "M1: first"),
            I(4, "ready"),
            I(5, "idea", milestone: "M3: later"),
        ]);

        Assert.Equal(["M1: first", "M2: more"], p.Milestones.Select(m => m.Name));
        Assert.Equal((1, 1), (p.Milestones[0].Done, p.Milestones[0].Waiting));
        Assert.Equal((1, 0), (p.Milestones[1].Done, p.Milestones[1].Waiting));
        Assert.Equal(4, p.All.Total);
    }

    [Fact]
    public void Parse_reads_gh_issue_list_with_state_labels_and_milestone()
    {
        var issues = Backlog.Parse("""
            [
              {"number": 1, "title": "one", "state": "CLOSED", "labels": [{"name": "status:merged"}], "milestone": {"number": 1, "title": "M1: first"}},
              {"number": 2, "title": "two", "state": "OPEN", "labels": [], "milestone": null},
              {"number": 3}
            ]
            """);

        Assert.Equal(3, issues.Count);
        Assert.True(issues[0].Closed);
        Assert.Equal("merged", Backlog.StatusOf(issues[0]));
        Assert.Equal("M1: first", issues[0].Milestone);
        Assert.False(issues[1].Closed);
        Assert.Null(issues[1].Milestone);
        Assert.Null(Backlog.StatusOf(issues[2]));
        Assert.Throws<InvalidOperationException>(() => Backlog.Parse("not json"));
    }

    [Fact]
    public void Scopes_get_their_repo_backlog_and_the_whole_factory_all_of_them_without_milestones()
    {
        var events = new List<JsonObject>();
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var scopes = Metrics.Build(events, [("shop", "o/shop"), ("blog", "o/blog"), ("docs", "o/docs")], [], now, 7);
        var byRepo = new Dictionary<string, IReadOnlyList<BacklogIssue>>(StringComparer.Ordinal)
        {
            ["o/shop"] = [I(1, "merged", milestone: "M1: first"), I(2, "ready")],
            ["o/blog"] = [I(1, "deployed")],
        };

        var with = Metrics.WithBacklog(scopes, byRepo);

        var all = with.Single(s => s.Product.Length == 0).Backlog!;
        Assert.Equal((2, 1), (all.All.Done, all.All.Waiting));
        Assert.Empty(all.Milestones);
        Assert.Equal(50, with.Single(s => s.Product == "shop").Backlog!.All.DonePercent);
        Assert.Single(with.Single(s => s.Product == "shop").Backlog!.Milestones);
        Assert.Null(with.Single(s => s.Product == "docs").Backlog);
        Assert.Contains("Backlog: 1 of 2 done (50%), 1 waiting (50%)", Metrics.Render(with), StringComparison.Ordinal);
        Assert.Contains("M1: first: 1 of 1 done (100%), 0 waiting (0%)", Metrics.Render(with), StringComparison.Ordinal);
    }
}
