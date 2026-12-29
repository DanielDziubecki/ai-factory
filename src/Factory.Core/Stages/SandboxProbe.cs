using Factory.Core.Transitions;

namespace Factory.Core.Stages;

/// <summary>
/// Whether a product's sandbox can work at all (ADR-179): it answers, has its agent, and reaches the proxy, its
/// only way to the network (ADR-011). Asked before the tick starts stages, and after a run that gave no output.
/// It only opens a connection to the proxy: it needs no allowed host, and it opens nothing.
/// </summary>
public sealed class SandboxProbe(ISandbox sandbox)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    // the address is the one lockdown wrote to /etc/environment, which the login loads; none means the network isn't locked
    private const string Script =
        """
        proxy="${https_proxy#http://}"
        [ -n "$proxy" ] || exit 0
        exec timeout 5 bash -c 'exec 3<>"/dev/tcp/$1/$2"' probe "${proxy%%:*}" "${proxy##*:}"
        """;

    /// <summary>The event of a run its sandbox cut off: a crash to the tick's plan, so it runs again after the pause (ADR-038).</summary>
    public static StageEvent CutOff(string repo, int issue, string role, string problem, DateTimeOffset now) => new()
    {
        Ts = now,
        Repo = repo,
        Issue = issue,
        Stage = role,
        Actor = TransitionRules.SystemActor,
        Outcome = Tick.Crashed,
        Error = $"cut off: {problem}",
    };

    /// <summary>What keeps every stage of the product from working, in one line, or null when nothing does.</summary>
    public async Task<string?> ProblemAsync(string box, CancellationToken cancellationToken)
    {
        AgentResult result;
        try
        {
            result = await sandbox.ExecAsync(box, ["bash", "-c", Script.ReplaceLineEndings("\n")], IncusAgentRunner.AgentHome, Timeout, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }

        // the text is the factory's own: what the sandbox printed isn't needed, and isn't trusted
        return result is { ExitCode: 0, TimedOut: false }
            ? null
            : $"sandbox {box} can't reach its proxy, so it has no network: on the VPS, `systemctl status tinyproxy` says why and `sudo systemctl restart tinyproxy` starts it";
    }
}
