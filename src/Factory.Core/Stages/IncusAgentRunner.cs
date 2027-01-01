using System.Diagnostics;
using System.Globalization;
using System.Text;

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
        // a chat turn may share a running stage's worktree, so only a stage marks what it starts (ADR-184)
        if (request is not { IsStage: true, WorkingDirectory: { } worktree })
        {
            return await ExecAsAgentAsync(request.Sandbox, command, request.Timeout + TimeSpan.FromMinutes(1), cancellationToken, prompt, request.WorkingDirectory, request.StreamTo, request.OnLine);
        }

        await StageLeftovers.StopAsync(new IncusSandbox(), request.Sandbox, worktree, Console.Error);
        try
        {
            return await ExecAsAgentAsync(request.Sandbox, command, request.Timeout + TimeSpan.FromMinutes(1), cancellationToken, prompt, worktree, request.StreamTo, request.OnLine, StageLeftovers.Marker(worktree));
        }
        finally
        {
            await StageLeftovers.StopAsync(new IncusSandbox(), request.Sandbox, worktree, Console.Error);
        }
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

    /// <summary>`pi --version` as the agent; null when it fails: the version is a record, never a reason to stop a run.</summary>
    public async Task<string?> PiVersionAsync(string sandbox, CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExecAsAgentAsync(sandbox, ["pi", "--version"], TimeSpan.FromMinutes(1), cancellationToken);
            var version = result.Stdout.Trim();
            return result.ExitCode == 0 && version.Length is > 0 and <= 100 ? version : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Runs a command as the agent with its login environment, in its home unless another directory is given; stdin is optional text.</summary>
    public static async Task<AgentResult> ExecAsAgentAsync(string sandbox, IReadOnlyList<string> command, TimeSpan timeout, CancellationToken cancellationToken, string? stdin = null, string? workingDirectory = null,
        string? streamTo = null, Action<string>? onLine = null, string? marker = null)
    {
        var id = await Run("incus", ["exec", sandbox, "--", "id", "-u", AgentUser], TimeSpan.FromSeconds(30), cancellationToken);
        if (NoAgent(sandbox, id) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        return await Run("incus", AgentArguments(sandbox, command, workingDirectory, marker), timeout, cancellationToken, stdin, streamTo: streamTo, onLine: onLine);
    }

    /// <summary>
    /// Why the agent can't run, from `id -u agent` in the sandbox, or null when it can (ADR-179). Only `id` itself saying
    /// that the user is missing means a sandbox without provision; anything else is a sandbox that is stopped, stopping
    /// or starting, or an Incus that didn't answer.
    /// </summary>
    public static string? NoAgent(string sandbox, AgentResult id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (id is { ExitCode: 0, TimedOut: false })
        {
            return null;
        }

        if (id.Stderr.Contains("no such user", StringComparison.OrdinalIgnoreCase))
        {
            return $"no user {AgentUser} in sandbox {sandbox}: run `sandbox.sh provision`";
        }

        var said = SecretMasker.Mask(id.Stderr.ReplaceLineEndings(" ").Trim());
        said = id.TimedOut ? "no answer in time" : said.Length == 0 ? "no message" : said.Length > 300 ? said[..300] + "…" : said;
        return $"sandbox {sandbox} doesn't answer (it may be stopped, stopping or starting; `incus list` shows it): {said} (exit {id.ExitCode.ToString(CultureInfo.InvariantCulture)})";
    }

    /// <summary>
    /// `incus exec` as the agent: `runuser` switches to it with all its groups (`docker` among them,
    /// for Testcontainers); `incus exec --user --group` would set only the primary group (ADR-026).
    /// </summary>
    public static IReadOnlyList<string> AgentArguments(string sandbox, IReadOnlyList<string> command, string? workingDirectory = null, string? marker = null)
    {
        var args = new List<string>
        {
            "exec", sandbox, "--cwd", workingDirectory ?? AgentHome,
            "--env", $"HOME={AgentHome}", "--env", $"USER={AgentUser}",
        };
        if (marker is not null)
        {
            args.AddRange(["--env", marker]);
        }

        args.AddRange(["--", "runuser", "-u", AgentUser, "--", "bash", "-c", Login, "bash"]);
        args.AddRange(command);
        return args;
    }

    public static async Task<AgentResult> Run(string file, IEnumerable<string> args, TimeSpan timeout, CancellationToken cancellationToken, string? stdin = null,
        IReadOnlyDictionary<string, string>? environment = null, string? streamTo = null, Action<string>? onLine = null)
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
        var stdout = streamTo is null && onLine is null ? process.StandardOutput.ReadToEndAsync(cancellationToken) : Tee(process.StandardOutput, streamTo, cancellationToken, onLine);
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
        catch (OperationCanceledException)
        {
            // the caller stopped the run (a stop from `factory ui`, ADR-043): the process goes with it
            process.Kill(entireProcessTree: true);
            throw;
        }

        // `timeout` inside the sandbox exits 124 (or 137 after --kill-after) when the limit hits
        timedOut |= process.ExitCode is 124 or 137;
        return new AgentResult(process.ExitCode, await stdout, await stderr, timedOut, watch.Elapsed);
    }

    /// <summary>
    /// Reads stdout line by line, keeping all of it, and appends each line to the run file at once,
    /// so `factory watch` sees the run as it happens, and hands it to <paramref name="onLine"/> when given
    /// (ADR-054). A file that can't be written, or a listener that throws, never fails the run.
    /// </summary>
    public static async Task<string> Tee(TextReader output, string? path, CancellationToken cancellationToken, Action<string>? onLine = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        var all = new StringBuilder();
        StreamWriter? file = null;
        try
        {
            file = path is null ? null : new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // the watch is a window, not part of the stage
        }

        try
        {
            while (await output.ReadLineAsync(cancellationToken) is { } line)
            {
                all.Append(line).Append('\n');
                if (onLine is not null)
                {
                    try
                    {
                        onLine(line);
                    }
#pragma warning disable CA1031 // a listener is a window onto the run, never part of it
                    catch (Exception)
#pragma warning restore CA1031
                    {
                        onLine = null;
                    }
                }

                if (file is not null)
                {
                    try
                    {
                        await file.WriteLineAsync(line);
                        await file.FlushAsync(cancellationToken);
                    }
                    catch (IOException)
                    {
                        await file.DisposeAsync();
                        file = null;
                    }
                }
            }
        }
        finally
        {
            if (file is not null)
            {
                await file.DisposeAsync();
            }
        }

        return all.ToString();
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

    public Task<AgentResult> ExecAsRootAsync(string sandbox, IReadOnlyList<string> command, TimeSpan timeout, CancellationToken cancellationToken) =>
        IncusAgentRunner.Run("incus", RootArguments(sandbox, command, timeout), timeout + TimeSpan.FromMinutes(1), cancellationToken);

    /// <summary>
    /// `incus exec` as root (ADR-162): no runuser, from `/`, the command as arguments after `--` under the same
    /// `timeout` limit as the agent's commands, so no shell parses anything the factory passes.
    /// </summary>
    public static IReadOnlyList<string> RootArguments(string sandbox, IReadOnlyList<string> command, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(command);
        var seconds = ((int)timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        return ["exec", sandbox, "--cwd", "/", "--", "timeout", "--kill-after=30", seconds, .. command];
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
