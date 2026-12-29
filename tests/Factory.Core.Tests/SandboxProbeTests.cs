using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Xunit;

namespace Factory.Core.Tests;

// ADR-179: a sandbox that is down, or without its proxy, is named as such and pauses the product.

public sealed class SandboxProbeTests
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);

    /// <summary>Runs the probe on this machine with the given proxy in its environment, as lockdown sets it in a sandbox.</summary>
    private sealed class LocalBox(string? proxy) : ISandbox
    {
        public Task<AgentResult> ExecAsync(string sandbox, IReadOnlyList<string> command, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken) =>
            IncusAgentRunner.Run("env", ["-u", "https_proxy", .. proxy is null ? Array.Empty<string>() : ["https_proxy=" + proxy], .. command], timeout, cancellationToken);

        public Task PullAsync(string sandbox, string path, string localPath, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class DeadBox : ISandbox
    {
        public Task<AgentResult> ExecAsync(string sandbox, IReadOnlyList<string> command, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("sandbox shop doesn't answer");

        public Task PullAsync(string sandbox, string path, string localPath, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static Task<string?> Probe(ISandbox box) => new SandboxProbe(box).ProblemAsync("shop", CancellationToken.None);

    private static AgentResult Id(int code, string stderr, bool timedOut = false) => new(code, "", stderr, timedOut, TimeSpan.Zero);

    [Fact]
    public async Task A_proxy_that_refuses_connections_is_a_problem_and_one_that_listens_is_not()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var address = $"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}";
        Assert.Null(await Probe(new LocalBox(address)));

        proxy.Stop();
        var problem = await Probe(new LocalBox(address));
        Assert.Contains("sandbox shop can't reach its proxy", problem, StringComparison.Ordinal);
        Assert.Contains("restart tinyproxy", problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sandbox_without_a_proxy_has_nothing_to_probe()
    {
        if (OperatingSystem.IsLinux())
        {
            Assert.Null(await Probe(new LocalBox(null)));
        }
    }

    [Fact]
    public async Task A_sandbox_that_doesnt_answer_is_the_problem_itself() =>
        Assert.Equal("sandbox shop doesn't answer", await Probe(new DeadBox()));

    [Fact]
    public void Only_a_missing_user_asks_for_provision()
    {
        Assert.Null(IncusAgentRunner.NoAgent("shop", Id(0, "")));
        Assert.Contains("sandbox.sh provision", IncusAgentRunner.NoAgent("shop", Id(1, "id: ‘agent’: no such user")), StringComparison.Ordinal);

        foreach (var id in new[] { Id(1, "Error: Instance is not running"), Id(255, ""), Id(137, "", timedOut: true), Id(0, "", timedOut: true) })
        {
            var problem = IncusAgentRunner.NoAgent("shop", id);
            Assert.Contains("sandbox shop doesn't answer", problem, StringComparison.Ordinal);
            Assert.DoesNotContain("provision", problem, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_run_its_sandbox_cut_off_runs_again_after_the_pause_and_keeps_its_retry()
    {
        var log = Path.Combine(Directory.CreateTempSubdirectory("factory-probe-").FullName, "events.jsonl");
        var now = new DateTimeOffset(2026, 12, 29, 8, 25, 0, TimeSpan.Zero);
        new EventLog(log).Append(SandboxProbe.CutOff("o/shop", 7, "developer", "sandbox shop can't reach its proxy", now));
        var rules = TransitionRules.Load(Paths);
        var models = ModelsConfig.Load(Path.Combine(Paths.Config, "models.yml"));
        TickStep Step(int minutes) => Assert.Single(Tick.Plan("o/shop", [new OpenIssue(7, ["status:in-dev"])], rules, models, new EventReader(log), TickState.Idle with { Now = now.AddMinutes(minutes) }));

        Assert.Null(Step(5).Role);
        Assert.Equal("developer", Step(31).Role);
        Directory.Delete(Path.GetDirectoryName(log)!, recursive: true);
    }
}
