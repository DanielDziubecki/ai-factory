using Factory.Core.Stages;
using Xunit;

namespace Factory.Core.Tests;

// Pictures of the app in the PR (ADR-173): what leaves the sandbox, the commit that holds it, and the camera's setup.

public sealed class AppScreensTests : IDisposable
{
    private static readonly ProductRegistration Product = new("shop", ["o/shop"]);
    private static readonly Workspace Work = Workspace.For(Product, 7, "Show payments");
    private static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 1];
    private static readonly string Design = Path.Combine(FactoryPaths.Discover(AppContext.BaseDirectory).Root, "factory", "design");
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-screens-").FullName;

    public void Dispose()
    {
        // git marks its objects read-only
        foreach (var f in Directory.EnumerateFiles(_tmp, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(f, FileAttributes.Normal);
        }

        Directory.Delete(_tmp, recursive: true);
    }

    /// <summary>A sandbox with these pictures; <paramref name="fails"/> names a command that doesn't work.</summary>
    private sealed class Box(Dictionary<string, byte[]> pictures, string? fails = null) : ISandbox
    {
        public List<string> Calls { get; } = [];

        public Task<AgentResult> ExecAsync(string sandbox, IReadOnlyList<string> command, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var line = string.Join(' ', command);
            Calls.Add(line);
            var failed = fails is not null && line.Contains(fails, StringComparison.Ordinal);
            return Task.FromResult(new AgentResult(failed ? 1 : 0, command.Contains("list") ? string.Join('\0', pictures.Keys) : "", failed ? "no" : "", false, TimeSpan.Zero));
        }

        public Task PullAsync(string sandbox, string path, string localPath, CancellationToken cancellationToken)
        {
            Assert.StartsWith("/home/agent/work/shop-7.screens/", path, StringComparison.Ordinal);
            return File.WriteAllBytesAsync(localPath, pictures[path["/home/agent/work/shop-7.screens/".Length..]], cancellationToken);
        }
    }

    [Fact]
    public void Only_the_cameras_own_names_leave_and_only_a_few_screens()
    {
        Assert.Equal(["after/home-desktop.png", "before/home-mobile.png"],
            AppScreens.Wanted("after/home-desktop.png\0before/home-mobile.png\0after/../x-desktop.png\0after/Home-desktop.png\0other/home-desktop.png\0after/home.png\0after/a b-mobile.png\0after/home-desktop.png\n"));
        Assert.Equal(AppScreens.MaxScreens, AppScreens.Wanted(string.Join('\0', Enumerable.Range(0, 9).Select(i => $"after/s{i}-desktop.png"))).Count);
        Assert.False(AppScreens.IsPng("<svg onload=x>"u8));
        Assert.False(AppScreens.IsPng([.. Png, .. new byte[AppScreens.MaxBytes]]));
        Assert.True(AppScreens.IsPng(Png));
    }

    [Fact]
    public void The_pictures_branch_is_no_tickets_branch()
    {
        Assert.Equal("factory/7.screens", AppScreens.Branch(7));
        Assert.False(PullRequests.IsFactoryBranch(AppScreens.Branch(7), 7));
    }

    [Fact]
    public async Task The_pictures_become_a_commit_with_nothing_else_in_it()
    {
        var git = new LocalGit();
        var bare = Path.Combine(_tmp, "bare.git");
        Assert.Equal(0, (await git.RunAsync(["init", "-q", "--bare", bare], null, CancellationToken.None)).ExitCode);
        var box = new Box(new()
        {
            ["before/home-desktop.png"] = Png,
            ["after/home-desktop.png"] = [.. Png, 2],
            ["before/list-mobile.png"] = Png,
            ["after/list-mobile.png"] = Png,              // didn't change: not shown
            ["after/new-mobile.png"] = [.. Png, 3],       // a new screen
            ["after/fake-desktop.png"] = "not a picture"u8.ToArray(),
        });

        var pushed = await new AppCamera(box, git, Design, _tmp).CollectAsync("shop", Work, bare, CancellationToken.None);

        Assert.NotNull(pushed);
        Assert.Equal([new("home", "desktop", true, true), new("new", "mobile", false, true)], pushed.Screens);
        var files = (await git.RunAsync(["-C", bare, "ls-tree", "-r", "--name-only", pushed.Commit], null, CancellationToken.None)).Stdout;
        Assert.DoesNotContain("fake", files, StringComparison.Ordinal);
        Assert.Contains("after/home-desktop.png", files, StringComparison.Ordinal);
        Assert.Equal(pushed.Commit, (await git.RunAsync(["-C", bare, "rev-list", pushed.Commit], null, CancellationToken.None)).Stdout.Trim());   // no parent
        Assert.Empty(Directory.GetFiles(_tmp));   // the copies are gone
        var markdown = AppScreens.Markdown("o/shop", pushed);
        Assert.Contains($"src=\"https://raw.githubusercontent.com/o/shop/{pushed.Commit}/before/home-desktop.png\"", markdown, StringComparison.Ordinal);
        Assert.Contains("| new, mobile | not there before |", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_usable_picture_there_is_no_commit()
    {
        Assert.Null(await new AppCamera(new Box([]), new LocalGit(), Design, _tmp).CollectAsync("shop", Work, _tmp, CancellationToken.None));
        // git fails: no exception reaches the run
        Assert.Null(await new AppCamera(new Box(new() { ["after/a-mobile.png"] = Png }), new LocalGit(), Design, _tmp).CollectAsync("shop", Work, Path.Combine(_tmp, "missing"), CancellationToken.None));
    }

    [Theory]
    [InlineData(false, "rm -rf -- /home/agent/work/shop-7.screens")]
    [InlineData(true, "rm -rf -- /home/agent/work/shop-7.screens/after")]   // this worktree isn't main: the old "before" stays
    public async Task The_camera_is_put_in_and_the_last_pictures_are_cleared(bool keepBefore, string clears)
    {
        var box = new Box([]);

        Assert.Null(await new AppCamera(box, new LocalGit(), Design, _tmp).PrepareAsync("shop", Work, keepBefore, CancellationToken.None));

        Assert.Equal(clears, box.Calls[0]);
        foreach (var file in AppScreens.Files)
        {
            Assert.Contains(box.Calls, c => c.Contains($"{AppScreens.Folder}/{file} ", StringComparison.Ordinal));
        }

        Assert.Contains(box.Calls, c => c.Contains(DesignTools.Image, StringComparison.Ordinal) && c.StartsWith("docker image inspect", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("npm ci")]
    [InlineData("docker image inspect")]
    public async Task A_camera_that_cannot_be_made_ready_says_why_and_stops_nothing(string fails) =>
        Assert.Contains("failed", await new AppCamera(new Box([], fails), new LocalGit(), Design, _tmp).PrepareAsync("shop", Work, false, CancellationToken.None), StringComparison.Ordinal);

    [Fact]
    public void The_developer_is_told_the_cameras_own_path() =>
        Assert.Contains(AppScreens.Folder.Replace(IncusAgentRunner.AgentHome, "~", StringComparison.Ordinal) + "/" + AppScreens.Script,
            File.ReadAllText(Path.Combine(FactoryPaths.Discover(AppContext.BaseDirectory).Prompts, "developer.md")), StringComparison.Ordinal);
}
