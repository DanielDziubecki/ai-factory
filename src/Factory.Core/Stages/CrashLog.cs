using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Core.Notify;
using Factory.Core.Transitions;

namespace Factory.Core.Stages;

/// <summary>
/// A stage that threw before it recorded anything (ADR-038): an event, so the tick's plan waits
/// before it tries again instead of retrying every round, and a push the first time in a row, so a
/// stage that fails every tick is never silent for a weekend.
/// </summary>
public sealed class CrashLog(EventLog events, INotifier? notifier, string repo, TimeProvider? clock = null)
{
    private const int MaxError = 600;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task RecordAsync(int issue, string role, string error, CancellationToken cancellationToken, string? jobId = null)
    {
        ArgumentNullException.ThrowIfNull(error);
        var line = SecretMasker.Mask(error.ReplaceLineEndings(" ").Trim());
        if (line.Length > MaxError)
        {
            line = line[..MaxError] + "…";
        }

        var repeat = AlreadyCrashed(issue, role);
        events.Append(new StageEvent
        {
            Ts = _clock.GetUtcNow(),
            Repo = repo,
            Issue = issue,
            Stage = role,
            Actor = TransitionRules.SystemActor,
            Outcome = Tick.Crashed,
            Error = line,
            JobId = jobId,
        });

        if (repeat || notifier is null)
        {
            return;
        }

        var n = issue.ToString(CultureInfo.InvariantCulture);
        var notification = new Notification(
            $"#{n} {role} crashed ({repo})",
            $"#{n}: the {role} stage failed before it recorded a result.\nError: {line}\n"
                + "Do: the tick retries after a pause (budgets.yml retry_after_minutes); if the error is in the factory, it needs a fix. No more pushes until it works.",
            Urgency.High,
            new Uri($"https://github.com/{repo}/issues/{n}"),
            ["warning"]);
        try
        {
            await notifier.SendAsync(notification, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            // the event is the record; a lost push is not a reason to stop the tick
        }
    }

    /// <summary>True when the issue's last event (not a status repair) is already this role's crash.</summary>
    private bool AlreadyCrashed(int issue, string role)
    {
        if (!File.Exists(events.Path))
        {
            return false;
        }

        var last = new EventReader(events.Path).All().LastOrDefault(e =>
            e["repo"]?.ToString() == repo && e["issue"] is JsonValue v && v.TryGetValue<int>(out var number) && number == issue
            && e["stage"]?.ToString() != StatusRepair.Stage && !EventReader.IsWait(e));
        return last is not null && last["stage"]?.ToString() == role && last["outcome"]?.ToString() == Tick.Crashed;
    }
}
