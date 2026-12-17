using System.Diagnostics;

namespace Factory.Core.Stages;

/// <summary>
/// Starts a tick in the background right after a human's command moved a label (ADR-041), so an
/// `/answer` takes effect within seconds instead of at the next cron round. The tick's lock keeps it
/// to one tick at a time: when one already runs, the woken one does nothing and the running one sees
/// the move at its next look at GitHub. The tick runs in its own session (`setsid -f`), with its
/// output in the tick's log and no stdin, and without the Actions runner's tracking id, so the runner
/// doesn't kill it when the command's job ends. No shell parses a value: the root and
/// the log path reach the tick as arguments and an environment variable.
/// </summary>
public static class TickWaker
{
    /// <summary>The environment variable the Actions runner marks a job's processes with, to kill them when the job ends.</summary>
    public const string RunnerTrackingId = "RUNNER_TRACKING_ID";

    /// <summary>Where the woken tick's output goes, read by the fixed script below.</summary>
    public const string LogVariable = "FACTORY_TICK_LOG";

    // appends the tick's output to the log and closes stdin; "$@" is the tick's command, never parsed
    private const string Script = "exec \"$@\" >>\"$" + LogVariable + "\" 2>&1 </dev/null";

    /// <summary>A command that moved a label wakes the tick: a dry run, a refusal or an ignored comment changes nothing for it.</summary>
    public static bool ShouldWake(bool applied, bool apply, bool noWake) => applied && apply && !noWake && OperatingSystem.IsLinux();

    /// <summary>
    /// The background tick: <paramref name="self"/> is how this CLI was started (its executable, and its
    /// dll when that is `dotnet`), then `tick --all --apply --started-by command --root …`: one tick runs every product (ADR-060), so a woken one never holds the lock for one product while the others wait.
    /// </summary>
    public static ProcessStartInfo Command(IReadOnlyList<string> self, string root, string log)
    {
        ArgumentNullException.ThrowIfNull(self);
        if (self.Count == 0)
        {
            throw new ArgumentException("the CLI's own command line is empty", nameof(self));
        }

        var start = new ProcessStartInfo("setsid") { UseShellExecute = false };
        foreach (var arg in new[] { "-f", "sh", "-c", Script, "sh" })
        {
            start.ArgumentList.Add(arg);
        }

        foreach (var arg in self)
        {
            start.ArgumentList.Add(arg);
        }

        foreach (var arg in new[] { "tick", "--all", "--apply", "--started-by", EventLog.ByCommand, "--root", root })
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment.Remove(RunnerTrackingId);
        start.Environment[LogVariable] = log;
        return start;
    }

    /// <summary>How this process was started: the app's own executable, or `dotnet` and the entry dll.</summary>
    public static IReadOnlyList<string> Self(string processPath, string entryAssembly) =>
        string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.Ordinal)
            ? [processPath, entryAssembly]
            : [processPath];

    /// <summary>Starts the tick; false (and a line on <paramref name="log"/>) when it couldn't, which never undoes the command.</summary>
    public static bool Wake(ProcessStartInfo start, TextWriter log)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(log);
        try
        {
            using var setsid = Process.Start(start);
            if (setsid is null)
            {
                log.WriteLine("warning: the tick wasn't woken; cron starts it within two minutes");
                return false;
            }

            // `setsid -f` forks the tick off and returns at once
            setsid.WaitForExit(5_000);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            log.WriteLine($"warning: the tick wasn't woken ({ex.Message}); cron starts it within two minutes");
            return false;
        }
    }
}
