using System.Diagnostics;
using Factory.Core.Stages;
using Xunit;

namespace Factory.Core.Tests;

// ADR-184: what an agent left running is stopped when its stage ends, and nothing else is.
public sealed class StageLeftoversTests
{
    private sealed class Box(Func<IReadOnlyList<string>, Task<AgentResult>> run) : ISandbox
    {
        public Task<AgentResult> ExecAsync(string sandbox, IReadOnlyList<string> command, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken) => run(command);

        public Task PullAsync(string sandbox, string path, string localPath, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static readonly Box Local = new(command => IncusAgentRunner.Run(command[0], command.Skip(1), TimeSpan.FromSeconds(30), CancellationToken.None));

    private static Process Start(string worktree, params string[] command)
    {
        var info = new ProcessStartInfo(command[0]) { UseShellExecute = false, RedirectStandardInput = true };
        foreach (var argument in command.Skip(1))
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment[StageLeftovers.Variable] = worktree;
        return Process.Start(info)!;
    }

    private static async Task<string> StopAsync(ISandbox box, string worktree)
    {
        using var log = new StringWriter();
        await StageLeftovers.StopAsync(box, "shop", worktree, log);
        return log.ToString();
    }

    [Fact]
    public async Task Only_processes_of_that_worktree_are_stopped_and_shared_build_servers_stay()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var worktree = "/work/" + Guid.NewGuid().ToString("N");
        using var left = Start(worktree, "sleep", "300");
        using var stubborn = Start(worktree, "bash", "-c", "trap '' TERM; while :; do sleep 0.2; done");
        using var other = Start(worktree + "1", "sleep", "300");
        // it waits on its own stdin: a child would carry the marker too
        using var server = Start(worktree, "bash", "-c", "read -r _", "/nodeReuse:true");
        try
        {
            await Task.Delay(500);   // the shell sets its trap

            var log = await StopAsync(Local, worktree);

            Assert.Contains("processes a stage left running in sandbox shop", log, StringComparison.Ordinal);
            Assert.DoesNotContain(worktree, log, StringComparison.Ordinal);
            await left.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await stubborn.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(other.HasExited);
            Assert.False(server.HasExited);
        }
        finally
        {
            foreach (var process in new[] { left, stubborn, other, server })
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
        }
    }

    [Fact]
    public async Task Nothing_left_says_nothing()
    {
        if (OperatingSystem.IsLinux())
        {
            Assert.Empty(await StopAsync(Local, "/work/" + Guid.NewGuid().ToString("N")));
        }
    }

    [Fact]
    public async Task A_cleanup_that_fails_is_logged_and_never_thrown()
    {
        Assert.Contains("couldn't stop", await StopAsync(new Box(_ => throw new InvalidOperationException("sandbox shop doesn't answer")), "/work/shop-7"), StringComparison.Ordinal);
        Assert.Contains("exit 124", await StopAsync(new Box(_ => Task.FromResult(new AgentResult(124, "", "", true, TimeSpan.Zero))), "/work/shop-7"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_marker_is_in_a_stages_environment_and_in_no_other_command()
    {
        var marker = StageLeftovers.Marker("/home/agent/work/shop-7");

        var stage = IncusAgentRunner.AgentArguments("shop", ["pi"], "/home/agent/work/shop-7", marker).ToList();

        Assert.Equal("--env", stage[stage.IndexOf(marker) - 1]);
        Assert.True(stage.IndexOf(marker) < stage.IndexOf("--"));
        Assert.DoesNotContain(marker, IncusAgentRunner.AgentArguments("shop", ["pi"], "/home/agent/work/shop-7"));
        Assert.Equal(marker, StageLeftovers.Command("/home/agent/work/shop-7")[^1]);
    }
}
