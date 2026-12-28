using System.Text.Json.Nodes;
using Factory.Core.Attention;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Xunit;

namespace Factory.Core.Tests;

// ADR-166: after a conflict with main the approved PR is merged into the developer's fresh worktree, and the
// developer only resolves it. The merge runs for real, with git, in a clone of a small repository.

public sealed class CarriedWorkTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly ModelsConfig Models = ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml"));
    private static readonly ProductRegistration Product = new("shop", ["o/shop"]);
    private static readonly string Base = new('a', 40);
    private static readonly string Head = new('b', 40);

    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-carried-").FullName;

    public void Dispose()
    {
        // git keeps its objects read-only, which stops a delete on Windows
        foreach (var file in Directory.EnumerateFiles(_tmp, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_tmp, recursive: true);
    }

    /// <summary>Runs the sandbox's git commands on this machine; every one names its folder with -C.</summary>
    private sealed class LocalBox : ISandbox
    {
        public Func<IReadOnlyList<string>, AgentResult?> Instead { get; init; } = _ => null;

        public async Task<AgentResult> ExecAsync(string sandbox, IReadOnlyList<string> command, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Assert.Equal(["git", "-C"], command.Take(2));
            return Instead(command) ?? await IncusAgentRunner.Run("git", [.. command.Skip(1)], timeout, cancellationToken);
        }

        public Task PullAsync(string sandbox, string path, string localPath, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>Good work of one commit; the bare repository's marker search answers <c>unresolved</c>.</summary>
    private sealed class FinishedBox : ISandbox
    {
        public Task<AgentResult> ExecAsync(string sandbox, IReadOnlyList<string> command, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(Result(0, string.Join(' ', command) == "git rev-parse HEAD" ? Head : ""));

        public Task PullAsync(string sandbox, string path, string localPath, CancellationToken cancellationToken)
        {
            File.WriteAllText(localPath, "bundle");
            return Task.CompletedTask;
        }
    }

    private sealed class BareGit(string unresolved) : IGit
    {
        public Task<AgentResult> RunAsync(IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken) =>
            Task.FromResult(Result(0, args.Contains("rev-parse") ? Head : args.Contains("-G") ? unresolved : args.Contains("diff") ? "docs/feed.md\0" : ""));
    }

    private static AgentResult Result(int code, string stdout = "", string stderr = "") => new(code, stdout, stderr, false, TimeSpan.Zero);

    private Workspace Local => Workspace.For(Product, 7, "Feed") with { RepoDir = Path.Combine(_tmp, "src"), Worktree = Path.Combine(_tmp, "shop-7") };

    private string Origin => Path.Combine(_tmp, "origin");

    private static async Task<string> Git(string dir, params string[] args)
    {
        var result = await IncusAgentRunner.Run("git", ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "core.autocrlf=false", .. args], TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.True(result.ExitCode == 0, result.Stderr);
        return result.Stdout.Trim();
    }

    private async Task<string> Commit(params (string File, string Text)[] files)
    {
        foreach (var (file, text) in files)
        {
            await File.WriteAllTextAsync(Path.Combine(Origin, file), text);
        }

        await Git(Origin, "add", "-A");
        await Git(Origin, "commit", "-q", "-m", "change");
        return await Git(Origin, "rev-parse", "HEAD");
    }

    /// <summary>A PR and a main that both changed map.md, and a fresh worktree on that main, as the executor prepares it.</summary>
    private async Task<(string Approved, string Main)> Conflict(params (string File, string Text)[] alsoInPr)
    {
        Directory.CreateDirectory(Origin);
        await Git(Origin, "init", "-q", "-b", "main");
        await Commit(("map.md", "old\n"), ("Feed.cs", "one\n"));
        await Git(Origin, "checkout", "-q", "-b", Local.Branch);
        var approved = await Commit([("map.md", "from the PR\n"), ("New.cs", "new\n"), .. alsoInPr]);
        await Git(Origin, "checkout", "-q", "main");
        var main = await Commit(("map.md", "from main\n"), ("Feed.cs", "two\n"));
        await Git(_tmp, "clone", "-q", "-c", "core.autocrlf=false", Origin, Local.RepoDir);
        // git merge refuses to start without an identity, which PrepareAsync gives the clone
        await Git(Local.RepoDir, "config", "user.name", "factory");
        await Git(Local.RepoDir, "config", "user.email", "factory@example.com");
        await Git(Local.RepoDir, "worktree", "add", "-q", "-B", Local.Branch, Local.Worktree, main);
        return (approved, main);
    }

    private DevelopmentWorkspace Space(ISandbox box, IGit? git = null) => new(box, git ?? new LocalGit(), Models.Workspace.Required(), Path.Combine(_tmp, "repos"));

    private Task<string?> Carry(string main, string approved, ISandbox? box = null) =>
        Space(box ?? new LocalBox()).CarryAsync(Product, Local, main, approved, CancellationToken.None);

    private string Text(string file) => File.ReadAllText(Path.Combine(Local.Worktree, file));

    [Fact]
    public async Task The_approved_change_lands_on_main_and_only_the_conflict_is_left()
    {
        var (approved, main) = await Conflict();

        Assert.Null(await Carry(main, approved));

        Assert.Equal(main, await Git(Local.Worktree, "rev-parse", "HEAD"));   // main is still the base every check builds on
        Assert.Equal("new\n", Text("New.cs"));
        Assert.Equal("two\n", Text("Feed.cs"));   // main's own change stays
        Assert.Equal("map.md", await Git(Local.Worktree, "diff", "--name-only", "--diff-filter=U"));
        foreach (var line in new[] { "from main", "old", "from the PR", "<<<<<<< ", "||||||| " })
        {
            Assert.Contains(line, Text("map.md"), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_branch_that_moved_since_the_approval_is_not_carried()
    {
        var (approved, main) = await Conflict();
        await Git(Origin, "checkout", "-q", Local.Branch);
        await Commit(("New.cs", "pushed later\n"));

        Assert.Contains("isn't at the approved commit", await Carry(main, approved), StringComparison.Ordinal);

        Assert.Equal("", await Git(Local.Worktree, "status", "--porcelain"));
    }

    [Theory]
    [InlineData("fetch", 128)]
    [InlineData("merge", 128)]
    [InlineData("merge", 0)]    // nothing merged: a normal round, not an empty one
    [InlineData("diff", 128)] // after a real merge: its half-done files must go
    public async Task A_failure_leaves_the_clean_worktree_a_round_from_main_needs(string step, int code)
    {
        var (approved, main) = await Conflict();
        var box = new LocalBox { Instead = c => c.Contains(step) ? Result(code, stderr: "fatal: no") : null };

        Assert.NotNull(await Carry(main, approved, box));

        Assert.Equal("", await Git(Local.Worktree, "status", "--porcelain"));
        Assert.Equal("from main\n", Text("map.md"));
    }

    [Fact]
    public async Task A_protected_change_daniel_added_to_the_pr_is_not_carried()
    {
        Directory.CreateDirectory(Path.Combine(Origin, ".github"));
        var (approved, main) = await Conflict((".github/ci.yml", "his\n"));

        Assert.Contains("protected paths", await Carry(main, approved), StringComparison.Ordinal);

        Assert.Equal("", await Git(Local.Worktree, "status", "--porcelain"));
        Assert.False(File.Exists(Path.Combine(Local.Worktree, ".github", "ci.yml")));
    }

    [Fact]
    public async Task A_worktree_that_cannot_be_cleaned_stops_before_any_model_runs()
    {
        var (approved, main) = await Conflict();
        var box = new LocalBox { Instead = c => c.Contains("diff") || c.Contains("reset") ? Result(128) : null };

        await Assert.ThrowsAsync<InvalidOperationException>(() => Carry(main, approved, box));
    }

    [Theory]
    [InlineData("main", true)]
    [InlineData("--upload-pack=x", false)]
    public async Task Only_full_commits_reach_git(string sha, bool asStart) =>
        await Assert.ThrowsAsync<ArgumentException>(() => asStart ? Carry(sha, Head) : Carry(Base, sha));

    [Theory]
    [InlineData(true, "docs/feed.md\0", false)]
    [InlineData(true, "", true)]
    [InlineData(false, "docs/feed.md\0", true)]   // a round from main may write a test about conflict markers
    public async Task A_carried_round_that_commits_a_conflict_marker_fails_its_check(bool carried, string unresolved, bool passes)
    {
        var check = await Space(new FinishedBox(), new BareGit(unresolved)).CheckAsync(Product, Local, Base, TimeSpan.FromMinutes(1),
            "https://github.com/o/shop.git", CancellationToken.None, carried: carried);

        Assert.Equal(passes, check.Passed);
        Assert.Equal(!passes, check.Reason.Contains("merge conflict is still in docs/feed.md", StringComparison.Ordinal));
    }

    private static JsonObject Move(string stage, string outcome, string from, string to, string? head, int issue = 7) => new()
    {
        ["repo"] = "o/shop",
        ["issue"] = issue,
        ["stage"] = stage,
        ["outcome"] = outcome,
        ["from_status"] = from,
        ["to_status"] = to,
        ["head_sha"] = head,
    };

    private string? ConflictHead(params JsonObject[] events) => Conflicted(events)?.Sha;

    private ConflictedWork? Conflicted(params JsonObject[] events)
    {
        var path = Path.Combine(_tmp, "events.jsonl");
        File.WriteAllLines(path, events.Select(e => e.ToJsonString()));
        return new EventReader(path).ConflictOf("o/shop", 7);
    }

    [Fact]
    public void Only_a_conflict_that_is_the_issues_last_move_is_carried()
    {
        var conflict = () => Move(MergeGate.EventStage, MergeGate.OnConflict, "ready-to-merge", "in-dev", Head);
        // a run or a failed check that retries moves nothing: the retry after it still resolves the conflict
        var run = new JsonObject { ["repo"] = "o/shop", ["issue"] = 7, ["stage"] = "developer", ["outcome"] = "done" };

        Assert.Equal(Head, ConflictHead(conflict()));
        Assert.Equal(Head, ConflictHead(conflict(), run, Move("developer", "pr_opened", "in-dev", "in-review", Base, issue: 8)));
        Assert.Null(ConflictHead());
        Assert.Null(ConflictHead(conflict(), Move("developer", "pr_opened", "in-dev", "in-review", null)));
        // the review or Daniel asked for something else: that round builds from main
        Assert.Null(ConflictHead(conflict(), Move("reviewer", "changes", "in-review", "in-dev", null)));
        Assert.Null(ConflictHead(conflict(), Move("command", "answer", "needs-human", "in-dev", null)));
        Assert.Null(ConflictHead(Move(MergeGate.EventStage, MergeGate.OnConflict, "ready-to-merge", "in-dev", "main")));
    }

    [Fact]
    public void An_answer_to_a_conflict_starts_from_the_approved_work_too()
    {
        // ADR-170: the gate gave Daniel the PR because its rebuilds were used up
        JsonObject GaveUp(string reason, string outcome = MergeGate.OnNotMergeable)
        {
            var e = Move(MergeGate.EventStage, outcome, "in-review", "needs-human", Head);
            e["reason"] = reason;
            return e;
        }

        var answer = () => Move("command", "answer", "needs-human", "in-dev", null);

        Assert.Equal(new ConflictedWork(Head, true), Conflicted(GaveUp(MergeGate.ConflictReason), answer()));
        Assert.Equal(new ConflictedWork(Head, false), Conflicted(answer(), Move(MergeGate.EventStage, MergeGate.OnConflict, "in-review", "in-dev", Head)));
        // any other reason to stop is no conflict, and the work may have to change
        Assert.Null(Conflicted(GaveUp("GitHub won't merge the PR now (merge state blocked)"), answer()));
        Assert.Null(Conflicted(GaveUp("the check failed", MergeGate.OnChecksFailed), answer()));
        Assert.Null(Conflicted(GaveUp(MergeGate.ConflictReason)));
        Assert.Null(Conflicted(GaveUp(MergeGate.ConflictReason), answer(), Move("developer", "pr_opened", "in-dev", "in-review", null)));

        Assert.Contains("/answer", CarriedWork.Input("o/shop", 7, Head, Base, answered: true).Text, StringComparison.Ordinal);
        Assert.DoesNotContain("/answer", CarriedWork.Input("o/shop", 7, Head, Base).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_developer_is_told_in_words_its_prompt_knows()
    {
        var input = CarriedWork.Input("o/shop", 7, Head, Base);

        Assert.True(input.Trusted);   // the factory's own text: no name or line of the PR for the gate to read
        Assert.EndsWith(CarriedWork.Source, input.Source, StringComparison.Ordinal);
        Assert.Contains(CarriedWork.Source, File.ReadAllText(Path.Combine(Paths.Prompts, "developer.md")).ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }
}
