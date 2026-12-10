using System.Text;
using Factory.Core.Notify;
using Factory.Core.Stages;

namespace Factory.Cli;

/// <summary>
/// factory watch [--once]
///
/// The agents at work (BUILD_PLAN "Alongside"): follows the newest model run as Pi writes it, which
/// tool it calls on what, how that ended, what the model says, the tokens per turn; then the next
/// run, until Ctrl+C. For a Herdr or tmux pane. --once shows the newest run and exits. Reads only
/// the executor's run files (src/Factory.Core/Stages/RunFiles); never part of the pipeline.
/// </summary>
public static class WatchCommand
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);

    public static async Task<int> RunAsync(Dictionary<string, string> o)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };

        var files = new RunFiles(FactoryState.RunsPath());
        var once = o.ContainsKey("once");
        string? current = null;
        var waiting = false;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var newest = files.Newest();
                if (newest is null || newest == current)
                {
                    if (once)
                    {
                        Console.WriteLine(newest is null ? "no run yet" : "");
                        return 0;
                    }

                    if (!waiting)
                    {
                        Console.WriteLine(newest is null ? "no run yet; waiting for the first…" : "waiting for the next run…");
                        waiting = true;
                    }

                    await Task.Delay(Poll * 2, stop.Token);
                    continue;
                }

                waiting = false;
                current = newest;
                await FollowAsync(files, current, once, stop.Token);
                if (once)
                {
                    return 0;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C
        }

        return 0;
    }

    /// <summary>Shows the run from its start and follows it until it ends or a newer run starts.</summary>
    private static async Task FollowAsync(RunFiles files, string path, bool once, CancellationToken cancellationToken)
    {
        Console.WriteLine();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var pending = new StringBuilder();
        var buffer = new char[16 * 1024];
        while (!cancellationToken.IsCancellationRequested)
        {
            var read = await reader.ReadAsync(buffer, cancellationToken);
            if (read > 0)
            {
                pending.Append(buffer, 0, read);
                var text = pending.ToString();
                var end = text.LastIndexOf('\n');
                if (end < 0)
                {
                    continue;
                }

                // only whole lines: Pi may be halfway through writing the last one
                pending.Clear().Append(text, end + 1, text.Length - end - 1);
                foreach (var line in text[..end].Split('\n'))
                {
                    foreach (var shown in RunView.Render(line))
                    {
                        Console.WriteLine(shown);
                    }

                    if (line.Contains("\"type\":\"agent_settled\"", StringComparison.Ordinal))
                    {
                        return;
                    }
                }

                continue;
            }

            if (once || files.Newest() != path)
            {
                return;   // a run cut off (timeout, crash) or a newer one: move on
            }

            await Task.Delay(Poll, cancellationToken);
        }
    }
}
