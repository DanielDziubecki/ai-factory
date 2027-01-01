using System.ComponentModel;
using System.Globalization;

namespace Factory.Core.Stages;

/// <summary>
/// What an agent left running in the sandbox when its stage ended (ADR-184): a stage's Pi carries a marker in its
/// environment, every process it starts inherits it, and those are stopped after the run, and before the next one on
/// the same worktree in case the executor died in between. It runs as the agent, so it can stop only the agent's processes.
/// </summary>
public static class StageLeftovers
{
    public const string Variable = "FACTORY_STAGE";

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    /// <summary>
    /// $1 is the whole marker, compared as one exact entry of the environment, so issue 18 never matches 181. .NET's shared
    /// build servers stay: another ticket's build may be using them, and they end by themselves when idle. Prints a count,
    /// never a command line or an environment.
    /// </summary>
    public const string Script = """
        find_marked() {
          for d in /proc/[0-9]*; do
            grep -qzxF -- "$1" "$d/environ" 2>/dev/null || continue
            tr '\0' ' ' 2>/dev/null < "$d/cmdline" | grep -qE 'VBCSCompiler|/nodeReuse:true' && continue
            echo "${d#/proc/}"
          done
        }
        found=$(find_marked "$1")
        [ -n "$found" ] || { echo 0; exit 0; }
        kill -TERM $found 2>/dev/null
        for _ in 1 2 3 4 5 6 7 8 9 10; do
          left=$(find_marked "$1")
          [ -n "$left" ] || break
          sleep 0.5
        done
        [ -z "$left" ] || kill -KILL $left 2>/dev/null
        echo $found | wc -w
        """;

    public static string Marker(string worktree) => $"{Variable}={worktree}";

    public static IReadOnlyList<string> Command(string worktree) => ["bash", "-c", Script, "bash", Marker(worktree)];

    /// <summary>Stops them and says how many there were. A cleanup that fails is a line in the log, never the stage's failure.</summary>
    public static async Task StopAsync(ISandbox sandbox, string box, string worktree, TextWriter log)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        ArgumentNullException.ThrowIfNull(log);
        try
        {
            // not the run's own token: a stage stopped from `factory ui` leaves the most behind
            var result = await sandbox.ExecAsync(box, Command(worktree), IncusAgentRunner.AgentHome, Limit, CancellationToken.None);
            if (result.ExitCode != 0 || !int.TryParse(result.Stdout.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var stopped))
            {
                await log.WriteLineAsync($"couldn't stop what a stage left running in sandbox {box} (exit {result.ExitCode.ToString(CultureInfo.InvariantCulture)})");
            }
            else if (stopped > 0)
            {
                await log.WriteLineAsync($"stopped {stopped.ToString(CultureInfo.InvariantCulture)} processes a stage left running in sandbox {box} (ADR-184)");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Win32Exception)
        {
            await log.WriteLineAsync($"couldn't stop what a stage left running in sandbox {box}: {SecretMasker.Mask(ex.Message)}");
        }
    }
}
