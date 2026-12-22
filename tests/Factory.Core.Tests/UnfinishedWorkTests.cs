using Factory.Core.Stages;
using Xunit;

namespace Factory.Core.Tests;

// ADR-149: a developer run stopped at its time limit leaves its changes and notes for the next one.
// The save script runs for real, with sh and git, on Linux (the sandbox's system, and CI's).

public sealed class UnfinishedWorkTests : IDisposable
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private static readonly ProductRegistration Product = new("shop", ["o/shop"]);
    private static Workspace Work => Workspace.For(Product, 7, "Feed");

    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-unfinished-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    /// <summary>Runs the sandbox's commands on this machine.</summary>
    private sealed class LocalBox : ISandbox
    {
        public async Task<AgentResult> ExecAsync(string sandbox, IReadOnlyList<string> command, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken)
        {
            // the agent's home is only where a command with absolute paths starts; here it may be missing or closed to us
            var cwd = workingDirectory == IncusAgentRunner.AgentHome ? Path.GetTempPath() : workingDirectory;
            return await IncusAgentRunner.Run("env", ["-C", cwd, .. command], timeout, cancellationToken);
        }

        public Task PullAsync(string sandbox, string path, string localPath, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeBox(Func<IReadOnlyList<string>, AgentResult> answer) : ISandbox
    {
        public List<string> Calls { get; } = [];

        public Task<AgentResult> ExecAsync(string sandbox, IReadOnlyList<string> command, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add(string.Join(' ', command));
            return Task.FromResult(answer(command));
        }

        public Task PullAsync(string sandbox, string path, string localPath, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static AgentResult Result(int code, string stdout = "", string stderr = "") => new(code, stdout, stderr, false, TimeSpan.Zero);

    private Workspace Local => Work with { RepoDir = Path.Combine(_tmp, "src"), Worktree = Path.Combine(_tmp, "shop-7") };

    private static async Task<string> Git(string dir, params string[] args)
    {
        var result = await IncusAgentRunner.Run("git", ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", .. args], TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.True(result.ExitCode == 0, result.Stderr);
        return result.Stdout.Trim();
    }

    /// <summary>A clone with one commit and a fresh worktree for the issue, as the executor prepares them; returns the commit.</summary>
    private async Task<string> Prepare()
    {
        var w = Local;
        if (!Directory.Exists(w.RepoDir))
        {
            Directory.CreateDirectory(w.RepoDir);
            await Git(w.RepoDir, "init", "-q", "-b", "main");
            File.WriteAllText(Path.Combine(w.RepoDir, "Feed.cs"), "old\n");
            File.WriteAllText(Path.Combine(w.RepoDir, ".gitignore"), "bin/\n");
            await Git(w.RepoDir, "add", "-A");
            await Git(w.RepoDir, "commit", "-q", "-m", "start");
        }
        else
        {
            await Git(w.RepoDir, "worktree", "remove", "--force", w.Worktree);
        }

        await Git(w.RepoDir, "worktree", "add", "-q", "-B", w.Branch, w.Worktree, "main");
        return await Git(w.Worktree, "rev-parse", "HEAD");
    }

    private Task<string> Save(string start) => new UnfinishedWork(new LocalBox()).SaveAsync("box", Local, start, CancellationToken.None);

    private Task<StageInput?> Input() => new UnfinishedWork(new LocalBox()).InputAsync("box", Local, CancellationToken.None);

    private void Write(string file, string text) => File.WriteAllText(Path.Combine(Local.Worktree, file), text);

    private async Task WriteNotes(string text) =>
        await File.WriteAllTextAsync(Path.Combine(await Git(Local.Worktree, "rev-parse", "--absolute-git-dir"), UnfinishedWork.NotesFile), text);

    [Fact]
    public async Task Committed_uncommitted_and_new_files_and_the_notes_survive_into_the_next_worktree()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var start = await Prepare();
        Write("Committed.cs", "committed\n");
        await Git(Local.Worktree, "add", "-A");
        await Git(Local.Worktree, "commit", "-q", "-m", "part");
        Write("Feed.cs", "changed\n");
        Write("New.cs", "new\n");
        Directory.CreateDirectory(Path.Combine(Local.Worktree, "bin"));
        Write("bin/out.dll", "built\n");
        await WriteNotes("Next: the consumer.\n");
        // a git killed with the run leaves the index locked
        File.WriteAllText(Path.Combine(await Git(Local.Worktree, "rev-parse", "--absolute-git-dir"), "index.lock"), "");

        Assert.Contains("is kept in", await Save(start), StringComparison.Ordinal);
        await Prepare();

        // the next run starts clean, and takes the work only by applying it
        Assert.Equal("", await Git(Local.Worktree, "status", "--porcelain"));
        var input = (await Input())!;
        Assert.False(input.Trusted);   // so the injection gate reads it
        Assert.EndsWith(UnfinishedWork.Source, input.Source, StringComparison.Ordinal);
        Assert.Contains("Next: the consumer.", input.Text, StringComparison.Ordinal);
        Assert.Contains("+changed", input.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("out.dll", input.Text, StringComparison.Ordinal);
        await Git(Local.Worktree, "apply", "--3way", Path.Combine(UnfinishedWork.Folder(Local), UnfinishedWork.PatchFile));
        Assert.Equal("changed\n", File.ReadAllText(Path.Combine(Local.Worktree, "Feed.cs")));
        Assert.True(File.Exists(Path.Combine(Local.Worktree, "Committed.cs")));
        Assert.True(File.Exists(Path.Combine(Local.Worktree, "New.cs")));

        await new UnfinishedWork(new LocalBox()).DiscardAsync("box", Local, CancellationToken.None);
        Assert.Null(await Input());
    }

    [Fact]
    public async Task A_run_that_left_nothing_saves_nothing_and_keeps_what_it_was_given()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var start = await Prepare();
        Assert.Contains("left no change and no notes", await Save(start), StringComparison.Ordinal);
        Assert.Null(await Input());

        Write("New.cs", "first run\n");
        await Save(start);
        await Prepare();
        await Save(start);
        Assert.Contains("+first run", (await Input())!.Text, StringComparison.Ordinal);

        await WriteNotes("only read\n");   // notes without a change don't drop the earlier patch
        await Save(start);
        var text = (await Input())!.Text;
        Assert.Contains("only read", text, StringComparison.Ordinal);
        Assert.Contains("+first run", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Notes_that_are_a_link_are_not_followed()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var start = await Prepare();
        var outside = Path.Combine(_tmp, "login.json");
        File.WriteAllText(outside, "private\n");
        File.CreateSymbolicLink(Path.Combine(await Git(Local.Worktree, "rev-parse", "--absolute-git-dir"), UnfinishedWork.NotesFile), outside);

        await Save(start);

        Assert.Null(await Input());
    }

    [Fact]
    public async Task Long_work_is_cut_and_secrets_are_masked()
    {
        var token = "ghp" + "_" + string.Concat(Enumerable.Repeat("x1Y2", 9));
        var box = new FakeBox(c => c[^1].EndsWith(UnfinishedWork.PatchFile, StringComparison.Ordinal)
            ? Result(0, new string('p', UnfinishedWork.MaxPatch + 1))
            : Result(0, "use " + token));

        var input = (await new UnfinishedWork(box).InputAsync("box", Work, CancellationToken.None))!;

        Assert.DoesNotContain(token, input.Text, StringComparison.Ordinal);
        Assert.Contains("…(cut; the file holds the rest)", input.Text, StringComparison.Ordinal);
        Assert.True(input.Text.Length < UnfinishedWork.MaxPatch + UnfinishedWork.MaxNotes);
        Assert.Equal($"head -c {UnfinishedWork.MaxPatch + 1} -- /home/agent/work/shop-7.unfinished/work.patch", box.Calls[1]);
    }

    [Fact]
    public async Task A_failed_save_or_read_never_fails_the_stage()
    {
        var broken = new UnfinishedWork(new FakeBox(_ => throw new InvalidOperationException("incus is down")));

        Assert.Contains("couldn't be kept: incus is down", await broken.SaveAsync("box", Work, new string('a', 40), CancellationToken.None), StringComparison.Ordinal);
        Assert.Null(await broken.InputAsync("box", Work, CancellationToken.None));
        await broken.DiscardAsync("box", Work, CancellationToken.None);
    }

    [Fact]
    public async Task The_save_takes_only_a_full_commit() =>
        await Assert.ThrowsAsync<ArgumentException>(() => new UnfinishedWork(new FakeBox(_ => Result(0))).SaveAsync("box", Work, "main", CancellationToken.None));

    [Fact]
    public void The_developers_prompt_names_its_limit_from_budgets_yml_and_where_the_work_is()
    {
        var limit = BudgetsConfig.Load(Path.Combine(Paths.Config, "budgets.yml")).Timeout("develop");
        var prompt = PromptBuilder.WithTimeLimit(File.ReadAllText(Path.Combine(Paths.Prompts, "developer.md")), limit);

        Assert.Contains($"stops this run after {limit.TotalMinutes} minutes", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", prompt, StringComparison.Ordinal);
        Assert.Contains(UnfinishedWork.Source, prompt, StringComparison.Ordinal);
        Assert.Contains("--git-dir)/" + UnfinishedWork.NotesFile, prompt, StringComparison.Ordinal);
        Assert.Contains("--show-toplevel)" + UnfinishedWork.Folder(Work)[Work.Worktree.Length..] + "/" + UnfinishedWork.PatchFile, prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void A_timeouts_brief_says_the_ticket_may_be_too_big()
    {
        var text = HumanBrief.NoOutput("developer", StageRunner.TimedOutError + "60 min (budgets.yml timeouts_minutes.develop)");

        Assert.StartsWith("The developer timed out after 60 min", text, StringComparison.Ordinal);
        Assert.Contains("narrower plan", text, StringComparison.Ordinal);
        Assert.DoesNotContain("format", text, StringComparison.Ordinal);
    }
}
