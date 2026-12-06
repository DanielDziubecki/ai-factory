using System.Diagnostics;
using System.Globalization;

namespace Factory.Core.Stages;

/// <summary>
/// Runs Pi inside a product's sandbox as the user "agent" (scripts/sandbox.sh), through
/// `incus exec`, from the VPS (ADR-017). Arguments go to Pi as an argument list, never through a
/// shell's parser; the login environment (proxy settings, PATH) is loaded by a fixed script. The
/// time limit is enforced inside the sandbox too, so Pi stops even if this process dies.
/// </summary>
public sealed class IncusAgentRunner : IAgentRunner
{
    public const string AgentUser = "agent";
    public const string AgentHome = "/home/agent";

    // loads /etc/environment (the proxy, set by lockdown) and the agent's tools, then runs "$@"
    private const string Login =
        "set -a; [ -f /etc/environment ] && . /etc/environment; set +a; export PATH=\"$HOME/.local/bin:$HOME/.dotnet:$PATH\"; exec \"$@\"";

    public async Task<AgentResult> RunAsync(AgentCall request, CancellationToken cancellationToken)
    {
        var seconds = ((int)request.Timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        var command = new List<string> { "timeout", "--kill-after=30", seconds, "pi" };
        command.AddRange(request.PiArguments);
        return await ExecAsAgentAsync(request.Sandbox, command, request.Timeout + TimeSpan.FromMinutes(1), cancellationToken);
    }

    public async Task<string> ListModelsAsync(string sandbox, IReadOnlyList<string> piArguments, CancellationToken cancellationToken)
    {
        var command = new List<string> { "pi" };
        command.AddRange(piArguments);
        var result = await ExecAsAgentAsync(sandbox, command, TimeSpan.FromMinutes(2), cancellationToken);
        return result.ExitCode == 0
            ? result.Stdout
            : throw new InvalidOperationException($"`{string.Join(' ', command)}` failed in {sandbox}: {result.Stderr.Trim()}");
    }

    /// <summary>Runs a command as the agent with its login environment; stdin is optional text.</summary>
    public static async Task<AgentResult> ExecAsAgentAsync(string sandbox, IReadOnlyList<string> command, TimeSpan timeout, CancellationToken cancellationToken, string? stdin = null)
    {
        var (uid, gid) = await AgentIdsAsync(sandbox, cancellationToken);
        var args = new List<string>
        {
            "exec", sandbox, "--user", uid, "--group", gid, "--cwd", AgentHome,
            "--env", $"HOME={AgentHome}", "--env", $"USER={AgentUser}", "--",
            "bash", "-c", Login, "bash",
        };
        args.AddRange(command);
        return await Run("incus", args, timeout, cancellationToken, stdin);
    }

    private static async Task<(string Uid, string Gid)> AgentIdsAsync(string sandbox, CancellationToken cancellationToken)
    {
        var uid = await Run("incus", ["exec", sandbox, "--", "id", "-u", AgentUser], TimeSpan.FromSeconds(30), cancellationToken);
        var gid = await Run("incus", ["exec", sandbox, "--", "id", "-g", AgentUser], TimeSpan.FromSeconds(30), cancellationToken);
        if (uid.ExitCode != 0 || gid.ExitCode != 0)
        {
            throw new InvalidOperationException($"no user {AgentUser} in sandbox {sandbox}: run `sandbox.sh provision`");
        }

        return (uid.Stdout.Trim(), gid.Stdout.Trim());
    }

    public static async Task<AgentResult> Run(string file, IEnumerable<string> args, TimeSpan timeout, CancellationToken cancellationToken, string? stdin = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
        {
            psi.Environment[key] = value;
        }

        var watch = Stopwatch.StartNew();
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"couldn't start {file}");
        if (stdin is not null)
        {
            await process.StandardInput.WriteAsync(stdin);
        }

        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
        }

        // `timeout` inside the sandbox exits 124 (or 137 after --kill-after) when the limit hits
        timedOut |= process.ExitCode is 124 or 137;
        return new AgentResult(process.ExitCode, await stdout, await stderr, timedOut, watch.Elapsed);
    }
}
