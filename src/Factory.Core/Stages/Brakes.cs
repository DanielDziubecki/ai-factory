using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.Notify;
using Factory.Core.Transitions;

namespace Factory.Core.Stages;

/// <summary>
/// The pushes the tick's brakes already sent (ADR-040), by key, so a brake that holds for hours
/// pushes once and not every two minutes. A JSON file next to the event log, never in it: a line
/// there about an issue would become that issue's last event in the tick's plan. A key older than
/// <see cref="Keep"/> is dropped when the file is written.
/// </summary>
public sealed class BrakeLedger(string path)
{
    public static readonly TimeSpan Keep = TimeSpan.FromDays(90);

    public string Path { get; } = path;

    public bool Has(string key) => Read().ContainsKey(key);

    public void Add(string key, DateTimeOffset now)
    {
        var keys = Read();
        keys[key] = now;
        Write(keys, now);
    }

    /// <summary>Forgets a key, so the brake pushes again the next time it holds.</summary>
    public void Remove(string key, DateTimeOffset now)
    {
        var keys = Read();
        if (keys.Remove(key))
        {
            Write(keys, now);
        }
    }

    private Dictionary<string, DateTimeOffset> Read()
    {
        if (!File.Exists(Path))
        {
            return new(StringComparer.Ordinal);
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(Path)) is { } keys
                ? new(keys, StringComparer.Ordinal)
                : new(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            // a broken file only means a push may come again; it never stops the tick
            return new(StringComparer.Ordinal);
        }
    }

    private void Write(Dictionary<string, DateTimeOffset> keys, DateTimeOffset now)
    {
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var kept = keys.Where(k => now - k.Value < Keep).ToDictionary(k => k.Key, k => k.Value, StringComparer.Ordinal);
        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(kept));
        File.Move(tmp, Path, overwrite: true);
    }
}

/// <summary>An open issue that sat in one status longer than budgets.yml <c>stalls</c> allows.</summary>
public sealed record Stall(int Issue, string Status, DateTimeOffset Since, bool WaitsForHuman, string Key);

/// <summary>
/// The tick's spending and stall brakes (ADR-040), all deterministic and read from the factory's
/// own event log: the monthly budget (one push at <c>monthly_alert_at</c>, nothing new starts at
/// 100%), the failure-rate breaker over the last hour (nothing new starts, one push per episode)
/// and one push per stalled issue. With <c>apply</c> false it only says what holds: no push, no
/// ledger change. A lost push is a line in the log and comes again next tick.
/// </summary>
public sealed class TickBrakes(BudgetsConfig budgets, BrakeLedger ledger, INotifier? notifier, TextWriter log, TimeProvider? clock = null)
{
    /// <summary>Statuses where the issue waits for a human, not for a stage.</summary>
    public static readonly IReadOnlySet<string> HumanStatuses = new HashSet<string>(StringComparer.Ordinal) { TransitionRules.NeedsHuman, "ready-to-merge" };

    private const string FailureKey = "failure-rate";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Why the tick starts no new stage now, or null when it may; pushes once per hold.</summary>
    public async Task<string?> HoldAsync(IReadOnlyList<JsonObject> events, bool apply, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var month = now.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        string? hold = null;
        if (budgets.MonthlyUsd > 0)
        {
            var spent = Spend.Month(events, now);
            var limit = budgets.MonthlyUsd;
            if (spent >= limit)
            {
                hold = $"this month's estimated spend is {Usd(spent)} of {Usd(limit)} (budgets.yml monthly_usd); the tick starts nothing until next month, `factory stage` by hand still runs";
                await PushOnceAsync($"monthly-stop:{month}", new Notification(
                    $"Factory stopped: monthly budget {Usd(limit)} reached",
                    $"Estimated spend in {month}: {Usd(spent)} of {Usd(limit)}.\nThe tick starts no stage until next month. Do: raise budgets.yml monthly_usd, or run `factory stage` by hand.",
                    Urgency.High, null, ["money_with_wings"]), apply, cancellationToken);
            }
            else if (budgets.MonthlyAlertAt > 0 && spent >= budgets.MonthlyAlertAt * limit)
            {
                await PushOnceAsync($"monthly-alert:{month}", new Notification(
                    $"Factory at {Percent(spent / limit)} of the monthly budget",
                    $"Estimated spend in {month}: {Usd(spent)} of {Usd(limit)} (budgets.yml monthly_usd).\nAt 100% the tick starts nothing until next month.",
                    Urgency.Normal, null, ["moneybag"]), apply, cancellationToken);
            }
        }

        var breaker = budgets.CircuitBreakers;
        if (breaker.StageFailureRate1h > 0)
        {
            var rate = Spend.LastHour(events, now);
            if (rate.Runs >= Math.Max(1, breaker.MinRuns1h) && rate.Rate > breaker.StageFailureRate1h)
            {
                var why = $"runs on {Num(rate.Failures)} issue(s) failed or crashed in the last hour's {Num(rate.Runs)} stage runs ({Percent(rate.Rate)}, budgets.yml circuit_breakers.stage_failure_rate_1h {Percent(breaker.StageFailureRate1h)}); the tick starts nothing until the rate is below it";
                hold ??= why;
                await PushOnceAsync(FailureKey, new Notification(
                    "Factory paused: too many failed stage runs",
                    $"{why}.\nDo: look at the failures (`factory status`, events.jsonl); the tick goes on by itself once the hour's rate is below the limit.",
                    Urgency.High, null, ["warning"]), apply, cancellationToken);
            }
            else if (apply && ledger.Has(FailureKey))
            {
                // the episode is over: the next one pushes again
                ledger.Remove(FailureKey, now);
            }
        }

        return hold;
    }

    /// <summary>
    /// A product whose sandbox can't work now (ADR-179, <see cref="SandboxProbe"/>) starts no stage: one push for the
    /// product per episode, whatever number of issues wait. It goes out the second time in a row the problem is seen,
    /// so a restart of the VPS that heals within a round pushes nothing. Returns why the product waits, or null.
    /// </summary>
    public async Task<string?> SandboxAsync(string product, string? problem, bool apply, CancellationToken cancellationToken)
    {
        var (seen, pushed) = ($"sandbox-seen:{product}", $"sandbox:{product}");
        var now = _clock.GetUtcNow();
        if (problem is null)
        {
            foreach (var key in new[] { seen, pushed }.Where(k => apply && ledger.Has(k)))
            {
                ledger.Remove(key, now);
            }

            return null;
        }

        if (apply && !ledger.Has(seen))
        {
            ledger.Add(seen, now);
            return problem;
        }

        await PushOnceAsync(pushed, new Notification(
            $"{product} paused: its sandbox can't work",
            $"{problem}.\nNo stage of {product} starts, and no retry is used up. The tick goes on by itself once the sandbox works.",
            Urgency.High, null, ["warning"]), apply, cancellationToken);
        return problem;
    }

    /// <summary>
    /// Open issues that sat too long in one status: a status a tick role works on (from
    /// transitions.yml and models.yml) for <c>status_hours</c>, or one waiting for a human for
    /// <c>human_hours</c>. Queue statuses (planned, ready) and the rest are not stalls. The time
    /// counts from the event that moved the issue there, else from the issue's creation; for a
    /// review that approved, from the approval. Each stall pushes once.
    /// </summary>
    public async Task<IReadOnlyList<Stall>> StallsAsync(string repo, IReadOnlyList<OpenIssue> issues, IReadOnlyList<JsonObject> events,
        IReadOnlySet<string> stageStatuses, bool apply, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(issues);
        var stalls = Find(repo, issues, events, stageStatuses, budgets.Stalls, _clock.GetUtcNow());
        foreach (var stall in stalls)
        {
            var n = Num(stall.Issue);
            var hours = Num((int)(_clock.GetUtcNow() - stall.Since).TotalHours);
            var since = stall.Since.UtcDateTime.ToString("ddd HH:mm", CultureInfo.InvariantCulture);
            var body = stall.WaitsForHuman
                ? $"#{n} has waited for a human in status:{stall.Status} for {hours} h (since {since} UTC).\nDo: answer, merge or reject it."
                : $"#{n} has sat in status:{stall.Status} for {hours} h (since {since} UTC) and no stage moved it.\nDo: `factory tick` without --apply says why it waits; events.jsonl has its runs.";
            await PushOnceAsync(stall.Key, new Notification(
                $"#{n} stuck in {stall.Status} ({repo})",
                body,
                stall.WaitsForHuman ? Urgency.Normal : Urgency.High,
                new Uri($"https://github.com/{repo}/issues/{n}"),
                ["hourglass"]), apply, cancellationToken);
        }

        return stalls;
    }

    public static IReadOnlyList<Stall> Find(string repo, IReadOnlyList<OpenIssue> issues, IReadOnlyList<JsonObject> events,
        IReadOnlySet<string> stageStatuses, StallsConfig limits, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(issues);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(stageStatuses);
        ArgumentNullException.ThrowIfNull(limits);
        var stalls = new List<Stall>();
        foreach (var issue in issues)
        {
            if (issue.Statuses is not [var status])
            {
                continue;
            }

            // the factory's own record of this issue; status repairs (ADR-037) and the tick's own lines say nothing about where it waits
            var mine = events.Where(e => e["repo"]?.ToString() == repo
                && e["issue"] is JsonValue v && v.TryGetValue<int>(out var number) && number == issue.Number
                && e["stage"]?.ToString() is { } stage && stage != StatusRepair.Stage && stage != Spend.TickStage && !Chat.IssueChat.IsChat(stage)).ToList();
            var last = mine.LastOrDefault();
            var approved = stageStatuses.Contains(status) && last?["outcome"]?.ToString() == Tick.Approved;
            var human = HumanStatuses.Contains(status) || approved;
            if (!human && !stageStatuses.Contains(status))
            {
                continue;
            }

            var hours = human ? limits.HumanHours : limits.StatusHours;
            if (hours <= 0)
            {
                continue;
            }

            var since = approved
                ? Spend.Ts(last!)
                : mine.LastOrDefault(e => e["to_status"]?.ToString() == status) is { } moved ? Spend.Ts(moved) : issue.CreatedAt;
            if (since is not { } at || now - at < TimeSpan.FromHours(hours))
            {
                continue;
            }

            var key = $"stall:{repo}#{Num(issue.Number)}:{status}{(approved ? ":approved" : "")}:{at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}";
            stalls.Add(new(issue.Number, status, at, human, key));
        }

        return stalls;
    }

    private async Task PushOnceAsync(string key, Notification notification, bool apply, CancellationToken cancellationToken)
    {
        if (!apply || ledger.Has(key))
        {
            return;
        }

        if (notifier is not null)
        {
            try
            {
                await notifier.SendAsync(notification, cancellationToken);
                log.WriteLine("notified: " + notification.Title);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                // not recorded: the next tick tries again
                log.WriteLine($"warning: the push wasn't sent ({ex.Message}); the next tick tries again");
                return;
            }
        }

        ledger.Add(key, _clock.GetUtcNow());
    }

    private static string Usd(double usd) => "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);

    private static string Percent(double share) => (share * 100).ToString("0", CultureInfo.InvariantCulture) + "%";

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}
