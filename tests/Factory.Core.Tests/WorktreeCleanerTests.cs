using Factory.Core.Stages;
using Xunit;

namespace Factory.Core.Tests;

// The shared clear of a factory work folder (ADR-162): which paths it may touch, and the root
// script run for real with sh in a temp folder, symlinks and all.

public sealed class WorktreeCleanerTests : IDisposable
{
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-clean-").FullName;

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_tmp, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_tmp, recursive: true);
    }

    /// <summary>Records every command, agent and root, in one log; the agent's rm and the root step answer as told.</summary>
    private sealed class Recorder(int agentExit = 0) : ISandbox
    {
        public List<string> Log { get; } = [];

        public Task<AgentResult> ExecAsync(string sandbox, IReadOnlyList<string> command, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Log.Add(string.Join(' ', command));
            return Task.FromResult(new AgentResult(agentExit, "", agentExit == 0 ? "" : "Permission denied", false, TimeSpan.Zero));
        }

        public Task<AgentResult> ExecAsRootAsync(string sandbox, IReadOnlyList<string> command, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Log.Add("root: " + string.Join(' ', command.Skip(4)));
            return Task.FromResult(new AgentResult(0, "", "", false, TimeSpan.Zero));
        }

        public Task PullAsync(string sandbox, string path, string localPath, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static Task Clear(ISandbox box, string path) =>
        WorktreeCleaner.ClearAsync(box, "shop", path, "clearing the old worktree", TimeSpan.FromMinutes(1), CancellationToken.None);

    [Theory]
    [InlineData("/home/agent")]
    [InlineData("/home/agent/work")]
    [InlineData("/home/agent/work/")]
    [InlineData("/home/agent/work/..")]
    [InlineData("/home/agent/work/.")]
    [InlineData("/home/agent/work/../.ssh")]
    [InlineData("/etc/passwd")]
    [InlineData("/home/agent/src/shop")]
    [InlineData("/home/agent/work/a/b")]
    [InlineData("/home/agent/work/shop 7")]
    [InlineData("/home/agent/work/shop-7;rm")]
    [InlineData("home/agent/work/shop-7")]
    [InlineData("/home/agent//work/shop-7")]
    [InlineData("")]
    public async Task A_path_that_isn_t_a_factory_work_folder_reaches_no_command(string path)
    {
        var box = new Recorder(agentExit: 1);

        await Assert.ThrowsAsync<ArgumentException>(() => Clear(box, path));

        Assert.Empty(box.Log);
    }

    [Theory]
    [InlineData("/home/agent/work/shop-7")]
    [InlineData("/home/agent/work/shop-7.bundle")]
    [InlineData("/home/agent/work/shop-deploy")]
    [InlineData("/home/agent/work/shop-7-chat")]
    [InlineData("/home/agent/work/shop-idea-chat")]
    [InlineData("/home/agent/evals/shop-work")]
    public async Task A_factory_work_folder_the_agent_can_remove_is_removed_by_the_agent_alone(string path)
    {
        var box = new Recorder();

        await Clear(box, path);

        Assert.Equal([$"rm -rf -- {path}"], box.Log);
    }

    [Fact]
    public async Task A_factory_work_folder_the_agent_can_t_remove_is_removed_as_root_after_the_agent_tried()
    {
        var box = new Recorder(agentExit: 1);

        await Clear(box, "/home/agent/work/shop-7");

        Assert.Equal(["rm -rf -- /home/agent/work/shop-7", "root: /home/agent/work shop-7"], box.Log);
    }

    private static async Task<AgentResult> RunScript(string parent, string name) =>
        await IncusAgentRunner.Run("sh", ["-c", WorktreeCleaner.Script, "sh", parent, name], TimeSpan.FromMinutes(1), CancellationToken.None);

    private async Task<string> RealTmp() => (await IncusAgentRunner.Run("realpath", [_tmp], TimeSpan.FromMinutes(1), CancellationToken.None)).Stdout.Trim();

    [Fact]
    public async Task The_root_script_removes_a_folder_with_a_read_only_file_and_a_symlink_without_following_it()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var tmp = await RealTmp();
        var parent = Directory.CreateDirectory(Path.Combine(tmp, "work")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(parent, "shop-7", "e2e", "test-results")).FullName;
        var stuck = Path.Combine(nested, ".last-run.json");
        File.WriteAllText(stuck, "{}");
        File.SetAttributes(stuck, FileAttributes.ReadOnly);
        var elsewhere = Directory.CreateDirectory(Path.Combine(tmp, "elsewhere")).FullName;
        var marker = Path.Combine(elsewhere, "marker");
        File.WriteAllText(marker, "keep");
        var link = Path.Combine(parent, "shop-7.bundle");
        File.CreateSymbolicLink(link, elsewhere);

        var folder = await RunScript(parent, "shop-7");
        var symlink = await RunScript(parent, "shop-7.bundle");

        Assert.Equal(0, folder.ExitCode);
        Assert.Equal(0, symlink.ExitCode);
        Assert.False(Directory.Exists(Path.Combine(parent, "shop-7")));
        Assert.False(File.Exists(link) || Directory.Exists(link));
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public async Task The_root_script_refuses_a_parent_that_is_a_symlink()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var tmp = await RealTmp();
        var target = Directory.CreateDirectory(Path.Combine(tmp, "target")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(target, "shop-7")).FullName;
        var linked = Path.Combine(tmp, "work");
        Directory.CreateSymbolicLink(linked, target);

        var result = await RunScript(linked, "shop-7");

        Assert.NotEqual(0, result.ExitCode);
        Assert.True(Directory.Exists(child));
    }
}
