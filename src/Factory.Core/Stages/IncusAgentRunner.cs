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
        var (command, prompt) = PiCommand(seconds, request.PiArguments);
        return await ExecAsAgentAsync(request.Sandbox, command, request.Timeout + TimeSpan.FromMinutes(1), cancellationToken, prompt, request.WorkingDirectory);
    }

    /// <summary>
    /// Pi's command line and its stdin. The prompt (the last of <see cref="PiArguments"/>) goes on stdin,
    /// which Pi reads as the first message when it isn't a terminal: Linux refuses one argument over
    /// 128 KiB, and a reviewer's prompt holds a PR's whole diff (E2BIG on the first review of a real PR).
    /// </summary>
    public static (IReadOnlyList<string> Command, string Prompt) PiCommand(string timeoutSeconds, IReadOnlyList<string> piArguments)
    {
        if (piArguments.Count == 0)
        {
            throw new ArgumentException("Pi's arguments end with the prompt", nameof(piArguments));
        }

        List<string> command = ["timeout", "--kill-after=30", timeoutSeconds, "pi", .. piArguments.Take(piArguments.Count - 1)];
        return (command, piArguments[^1]);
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

    /// <summary>Runs a command as the agent with its login environment, in its home unless another directory is given; stdin is optional text.</summary>
    public static async Task<AgentResult> ExecAsAgentAsync(string sandbox, IReadOnlyList<string> command, TimeSpan timeout, CancellationToken cancellationToken, string? stdin = null, string? workingDirectory = null)
    {
        var id = await Run("incus", ["exec", sandbox, "--", "id", "-u", AgentUser], TimeSpan.FromSeconds(30), cancellationToken);
        if (id.ExitCode != 0)
        {
            throw new InvalidOperationException($"no user {AgentUser} in sandbox {sandbox}: run `sandbox.sh provision`");
        }

        return await Run("incus", AgentArguments(sandbox, command, workingDirectory), timeout, cancellationToken, stdin);
    }

    /// <summary>
    /// `incus exec` as the agent: `runuser` switches to it with all its groups (`docker` among them,
    /// for Testcontainers); `incus exec --user --group` would set only the primary group (ADR-026).
    /// </summary>
    public static IReadOnlyList<string> AgentArguments(string sandbox, IReadOnlyList<string> command, string? workingDirectory = null)
    {
        var args = new List<string>
        {
            "exec", sandbox, "--cwd", workingDirectory ?? AgentHome,
            "--env", $"HOME={AgentHome}", "--env", $"USER={AgentUser}", "--",
            "runuser", "-u", AgentUser, "--",
            "bash", "-c", Login, "bash",
        };
        args.AddRange(command);
        return args;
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

/// <summary>The product's sandbox as the agent (ADR-026): commands in a directory there, files out through `incus file pull`.</summary>
public sealed class IncusSandbox : ISandbox
{
    public Task<AgentResult> ExecAsync(string sandbox, IReadOnlyList<string> command, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var seconds = ((int)timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        // the limit holds inside the sandbox too, so a hung check stops even if this process dies
        var limited = new List<string> { "timeout", "--kill-after=30", seconds };
        limited.AddRange(command);
        return IncusAgentRunner.ExecAsAgentAsync(sandbox, limited, timeout + TimeSpan.FromMinutes(1), cancellationToken, workingDirectory: workingDirectory);
    }

    public async Task PullAsync(string sandbox, string path, string localPath, CancellationToken cancellationToken)
    {
        var result = await IncusAgentRunner.Run("incus", ["file", "pull", $"{sandbox}{path}", localPath], TimeSpan.FromMinutes(5), cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"incus file pull failed: {result.Stderr.Trim()}");
        }
    }
}

/// <summary>git on the VPS for the executor's bare repositories: no system or user config, never a prompt.</summary>
public sealed class LocalGit : IGit
{
    public Task<AgentResult> RunAsync(IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken)
    {
        var env = new Dictionary<string, string>
        {
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_CONFIG_GLOBAL"] = "/dev/null",
            ["GIT_TERMINAL_PROMPT"] = "0",
        };
        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
        {
            env[key] = value;
        }

        return IncusAgentRunner.Run("git", args, TimeSpan.FromMinutes(5), cancellationToken, environment: env);
    }
}
