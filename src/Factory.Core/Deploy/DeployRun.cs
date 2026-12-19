using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Core.Deploy;

/// <summary>Where a deploy stopped: the step that failed, or <c>done</c>.</summary>
public static class DeployPhase
{
    public const string Staging = "staging";
    public const string Smoke = "smoke";
    public const string Production = "production";
    public const string Health = "health";
    public const string Done = "done";
}

/// <summary>The deploy step's part of an event (event.schema.json `deploy`, ADR-062).</summary>
public sealed record DeployRecord(string Phase, int? BugIssue = null, string? Url = null);

/// <summary>What a deploy came to.</summary>
public enum DeployKind
{
    /// <summary>Nothing to deploy: switched off, or no issue waits in merged.</summary>
    Nothing,

    /// <summary>This commit was tried already and didn't go live; the next merge (or --retry) tries again.</summary>
    Skip,

    /// <summary>Without apply: what it would deploy.</summary>
    Would,

    /// <summary>Live in production and healthy; the issues moved to deployed.</summary>
    Healthy,

    /// <summary>The product failed (a build, a crash, a smoke test, the health check): a bug issue, production as before.</summary>
    Failed,

    /// <summary>Railway or the sandbox failed, not the product: no bug issue, production as before.</summary>
    Error,

    /// <summary>Production failed and rolling it back failed: the issues wait for Daniel.</summary>
    RollbackFailed,
}

public sealed record DeployResult(DeployKind Kind, string? Sha, IReadOnlyList<int> Issues, string Reason, string? BugUrl = null)
{
    /// <summary>Whether status labels moved (the board then has something to show).</summary>
    public bool Moves => Kind is DeployKind.Healthy or DeployKind.RollbackFailed;
}

/// <summary>The smoke suite's run against a base URL: passed, and what it printed (untrusted).</summary>
public sealed record SmokeResult(bool Passed, string Output);

/// <summary>Runs the product's smoke command at a commit against a base URL, inside the product's sandbox.</summary>
public interface ISmokeRunner
{
    Task<SmokeResult> RunAsync(string commitSha, Uri baseUrl, CancellationToken cancellationToken);
}

/// <summary>One look at a health URL.</summary>
public sealed record HealthResult(bool Healthy, string Detail);

public interface IHealthProbe
{
    Task<HealthResult> CheckAsync(Uri url, CancellationToken cancellationToken);
}

/// <summary>
/// The deploy step (ADR-062): code, no model. When issues of the product wait in <c>merged</c>, it
/// deploys main's head (which holds every one of them: their PRs merged before their labels moved) to
/// staging, runs the product's smoke suite against staging in the sandbox, deploys the same commit to
/// production, and checks production's health. Healthy: every one of those issues moves
/// <c>merged → deployed</c> (system, <c>deploy_healthy</c>). A product failure opens a <c>type:bug</c>
/// issue with the evidence (<c>source:production</c>, <c>status:proposed</c>: the logs and the smoke
/// output are untrusted), and in production rolls each service it changed back to the deployment that was
/// live before; the issues stay in merged for the next deploy. A failed rollback moves them
/// <c>merged → needs-human</c> (system, <c>rollback_failed</c>) with a push: production may be broken.
/// A commit is tried once; the next merge deploys again. Every move goes through transitions.yml
/// and the event log; Railway's tokens never leave the client (<see cref="RailwayTokens"/>).
/// </summary>
public sealed class DeployRun(IGh gh, IRailway railway, ISmokeRunner smoke, IHealthProbe health, DeployConfig config, TransitionRules rules,
    EventLog events, INotifier? notifier, TextWriter log, TimeProvider? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public const string Stage = "deploy";
    public const string Merged = "merged";
    public const string Deployed = "deployed";
    public const string OnHealthy = "deploy_healthy";
    public const string OnFailed = "deploy_failed";
    public const string OnError = "deploy_error";
    public const string OnRollbackFailed = "rollback_failed";

    /// <summary>How often a running Railway deployment is looked at.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromSeconds(10);

    /// <summary>The most evidence a bug issue quotes.</summary>
    public const int EvidenceMax = 6000;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? ((t, c) => Task.Delay(t, c));

    /// <summary>The outcomes after which a commit isn't tried again by itself.</summary>
    public static readonly IReadOnlySet<string> Tried = new HashSet<string>(StringComparer.Ordinal) { OnFailed, OnError, OnRollbackFailed };

    public async Task<DeployResult> RunAsync(string repo, bool apply, bool retry, CancellationToken cancellationToken)
    {
        if (!config.Enabled)
        {
            return new(DeployKind.Nothing, null, [], $"products/{config.Product}/deploy.yml has enabled: false");
        }

        // the issues first, then main: every issue labelled merged is in the head read after it
        var waiting = await MergedIssuesAsync(repo, cancellationToken);
        if (waiting.Count == 0)
        {
            return new(DeployKind.Nothing, null, [], "no issue waits in status:merged");
        }

        var sha = await MainHeadAsync(repo, cancellationToken);
        var issues = waiting.Select(i => i.Number).ToList();
        var tried = new EventReader(events.Path).All().LastOrDefault(e =>
            e["repo"]?.ToString() == repo && e["stage"]?.ToString() == Stage && e["head_sha"]?.ToString() == sha && Tried.Contains(e["outcome"]?.ToString() ?? ""));
        if (tried is not null && !retry)
        {
            return new(DeployKind.Skip, sha, issues,
                $"{ShortSha(sha)} didn't go live ({tried["outcome"]}); the next merge deploys again, or `factory deploy --retry`");
        }

        if (!apply)
        {
            return new(DeployKind.Would, sha, issues, config.Production is { } p
                ? $"would deploy {ShortSha(sha)} to {config.Staging.RailwayEnvironment}, smoke-test it, then {p.RailwayEnvironment}"
                : $"would deploy {ShortSha(sha)} to {config.Staging.RailwayEnvironment} and smoke-test it; no production (ADR-092)");
        }

        RequireMove(Deployed, OnHealthy);
        RequireMove(TransitionRules.NeedsHuman, OnRollbackFailed);
        log.WriteLine($"deploy: {ShortSha(sha)} for #{string.Join(", #", issues.Select(Num))}");

        // 1. staging
        IRailwayEnvironment staging;
        try
        {
            staging = await railway.OpenAsync(config.Staging, config.Services, cancellationToken);
        }
        catch (RailwayException ex)
        {
            return await ErrorAsync(repo, sha, issues, DeployPhase.Staging, ex.Message, cancellationToken);
        }

        foreach (var service in config.Services)
        {
            var (live, why, evidence) = await DeployServiceAsync(staging, service, sha, cancellationToken);
            if (live is null)
            {
                return await ErrorAsync(repo, sha, issues, DeployPhase.Staging, why, cancellationToken);
            }

            if (live == false)
            {
                return await FailedAsync(repo, sha, issues, DeployPhase.Staging, why, evidence, rolledBack: null, cancellationToken);
            }
        }

        // 2. the smoke suite against staging, in the sandbox
        SmokeResult smoked;
        try
        {
            smoked = await smoke.RunAsync(sha, config.Staging.Url, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            return await ErrorAsync(repo, sha, issues, DeployPhase.Smoke, "the smoke tests couldn't run: " + ex.Message, cancellationToken);
        }

        if (!smoked.Passed)
        {
            return await FailedAsync(repo, sha, issues, DeployPhase.Smoke,
                $"the smoke tests failed against {config.Staging.Url.Host}", smoked.Output, rolledBack: null, cancellationToken);
        }

        if (config.Production is null)
        {
            return await HealthyAsync(repo, sha, issues, cancellationToken);   // ADR-092: staging only, and its smoke tests passed
        }

        // 3. production, remembering what was live for a rollback
        IRailwayEnvironment production;
        var before = new Dictionary<string, RailwayDeployment?>(StringComparer.Ordinal);
        try
        {
            production = await railway.OpenAsync(config.Production, config.Services, cancellationToken);
            foreach (var service in config.Services)
            {
                before[service] = await production.ActiveAsync(service, cancellationToken);
            }
        }
        catch (RailwayException ex)
        {
            return await ErrorAsync(repo, sha, issues, DeployPhase.Production, ex.Message, cancellationToken);
        }

        var touched = new List<string>();
        foreach (var service in config.Services)
        {
            touched.Add(service);
            var (live, why, evidence) = await DeployServiceAsync(production, service, sha, cancellationToken);
            if (live != true)
            {
                var rollback = await RollBackAsync(production, before, touched, cancellationToken);
                return live is null && rollback.Ok
                    ? await ErrorAsync(repo, sha, issues, DeployPhase.Production, why + "; production was rolled back", cancellationToken)
                    : await FailedAsync(repo, sha, issues, DeployPhase.Production, why, evidence, rollback, cancellationToken);
            }
        }

        // 4. production's health
        var healthy = await HealthAsync(config.Production, cancellationToken);
        if (!healthy.Healthy)
        {
            var rollback = await RollBackAsync(production, before, touched, cancellationToken);
            return await FailedAsync(repo, sha, issues, DeployPhase.Health,
                $"production's {config.HealthPath} wasn't healthy after the deploy", healthy.Detail, rollback, cancellationToken);
        }

        return await HealthyAsync(repo, sha, issues, cancellationToken);
    }

    /// <summary>The issues in exactly one status, merged, open or closed (a merged PR closes its issue).</summary>
    private async Task<IReadOnlyList<OpenIssue>> MergedIssuesAsync(string repo, CancellationToken cancellationToken)
    {
        var list = await RequireAsync(repo,
            ["issue", "list", "--repo", repo, "--state", "all", "--label", "status:" + Merged, "--limit", "200", "--json", "number,labels"], null, "gh issue list", cancellationToken);
        return OpenIssue.ParseList(list).Where(i => i.Statuses is [Merged]).ToList();
    }

    private async Task<string> MainHeadAsync(string repo, CancellationToken cancellationToken)
    {
        var sha = (await RequireAsync(repo, ["api", $"repos/{repo}/commits/main", "--jq", ".sha"], null, "gh api commits/main", cancellationToken)).Trim();
        return PullRequests.IsSha(sha) ? sha : throw new InvalidOperationException("GitHub gave no commit for main");
    }

    /// <summary>One service to one environment; true when live, false when the product failed, null when Railway did.</summary>
    private async Task<(bool? Live, string Why, string Evidence)> DeployServiceAsync(IRailwayEnvironment env, string service, string sha, CancellationToken cancellationToken)
    {
        string id;
        try
        {
            id = await env.DeployAsync(service, sha, cancellationToken);
            log.WriteLine($"deploy: {service} in {env.Name}: deployment {id}");
            var end = await WaitAsync(env, id, cancellationToken);
            switch (end.State)
            {
                case DeploymentState.Succeeded:
                    return (true, "", "");
                case DeploymentState.Failed:
                    return (false, $"{service} in {env.Name}: deployment {id} ended {end.Status}", await LogsAsync(env, id, cancellationToken));
                default:
                    return (false, $"{service} in {env.Name}: deployment {id} wasn't live within {Minutes(config.DeployTimeout)} min (last status {end.Status})",
                        await LogsAsync(env, id, cancellationToken));
            }
        }
        catch (RailwayException ex)
        {
            return (null, $"{service} in {env.Name}: {ex.Message}", "");
        }
    }

    /// <summary>The deployment's status once it is no longer pending, or its last one at the timeout.</summary>
    private async Task<RailwayDeployment> WaitAsync(IRailwayEnvironment env, string id, CancellationToken cancellationToken)
    {
        var until = _clock.GetUtcNow() + config.DeployTimeout;
        while (true)
        {
            var d = await env.DeploymentAsync(id, cancellationToken);
            if (d.State != DeploymentState.Pending || _clock.GetUtcNow() >= until)
            {
                return d;
            }

            await _delay(Poll, cancellationToken);
        }
    }

    private static async Task<string> LogsAsync(IRailwayEnvironment env, string id, CancellationToken cancellationToken)
    {
        try
        {
            return await env.LogsAsync(id, cancellationToken);
        }
        catch (RailwayException ex)
        {
            return "the logs couldn't be read: " + ex.Message;
        }
    }

    private async Task<HealthResult> HealthAsync(DeployTarget target, CancellationToken cancellationToken)
    {
        var url = target.At(config.HealthPath);
        var last = new HealthResult(false, "not checked");
        for (var attempt = 1; attempt <= config.HealthAttempts; attempt++)
        {
            last = await health.CheckAsync(url, cancellationToken);
            if (last.Healthy)
            {
                return last;
            }

            if (attempt < config.HealthAttempts)
            {
                await _delay(config.HealthInterval, cancellationToken);
            }
        }

        return last with { Detail = $"{url}: {last.Detail} (after {Num(config.HealthAttempts)} tries)" };
    }

    private sealed record Rollback(bool Ok, string Detail);

    /// <summary>
    /// Every service this deploy touched back to the deployment that was live before it (the latest
    /// first); a service whose old deployment is still live needs nothing. Then production's health.
    /// </summary>
    private async Task<Rollback> RollBackAsync(IRailwayEnvironment production, Dictionary<string, RailwayDeployment?> before, List<string> touched, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var service in Enumerable.Reverse(touched))
            {
                var old = before[service];
                if (old is null)
                {
                    return new(false, $"{service} had no live deployment before this one, so there is nothing to roll back to");
                }

                if ((await production.ActiveAsync(service, cancellationToken))?.Id == old.Id)
                {
                    continue;   // the new one never went live: the old one still serves
                }

                log.WriteLine($"deploy: rolling {service} back to deployment {old.Id}");
                await production.RollbackAsync(old.Id, cancellationToken);
                var until = _clock.GetUtcNow() + config.DeployTimeout;
                while (true)
                {
                    var latest = await production.LatestAsync(service, cancellationToken);
                    if (latest?.State == DeploymentState.Succeeded)
                    {
                        break;
                    }

                    if (latest?.State == DeploymentState.Failed || _clock.GetUtcNow() >= until)
                    {
                        return new(false, $"{service}'s rollback to {old.Id} didn't go live (last status {latest?.Status ?? "none"})");
                    }

                    await _delay(Poll, cancellationToken);
                }
            }
        }
        catch (RailwayException ex)
        {
            return new(false, "Railway refused the rollback: " + ex.Message);
        }

        var healthy = await HealthAsync(config.Production!, cancellationToken);
        return healthy.Healthy
            ? new(true, "production runs the deployments that were live before, and is healthy")
            : new(false, "after the rollback production still isn't healthy: " + healthy.Detail);
    }

    private async Task<DeployResult> HealthyAsync(string repo, string sha, List<int> issues, CancellationToken cancellationToken)
    {
        var live = config.Production ?? config.Staging;
        var reason = config.Production is null
            ? $"{ShortSha(sha)} is live in {live.RailwayEnvironment}: its smoke tests passed (no production, ADR-092)"
            : $"{ShortSha(sha)} is live in {live.RailwayEnvironment}: staging's smoke tests and production's {config.HealthPath} passed";
        foreach (var issue in issues)
        {
            // recorded before the label moves: the deploy happened, and the next deploy must not take the issue again (ADR-037 repairs a lost label)
            Append(repo, issue, sha, OnHealthy, Merged, Deployed, reason, new(DeployPhase.Done, Url: live.Url.AbsoluteUri));
            await EditAsync(repo, issue, ["--remove-label", "status:" + Merged, "--add-label", "status:" + Deployed], cancellationToken);
            await CommentAsync(repo, issue, config.Production is null
                ? $"## Deployed\n\nLive in {live.RailwayEnvironment} at {ShortSha(sha)}: its smoke tests passed. There is no production yet (ADR-092).\n"
                : $"## Deployed\n\nLive in production at {ShortSha(sha)}: the smoke tests passed on staging and production's `{config.HealthPath}` is healthy (ADR-062).\n", cancellationToken);
        }

        log.WriteLine("deploy: " + reason);
        return new(DeployKind.Healthy, sha, issues, reason);
    }

    private async Task<DeployResult> ErrorAsync(string repo, string sha, List<int> issues, string phase, string why, CancellationToken cancellationToken)
    {
        var reason = HumanBrief.Clean($"{ShortSha(sha)} wasn't deployed: Railway or the sandbox failed at {phase}, not the product ({why}); production is as before");
        foreach (var issue in issues)
        {
            Append(repo, issue, sha, OnError, null, null, reason, new(phase));
        }

        log.WriteLine("deploy: " + reason);
        await NotifyAsync($"Deploy of {ShortSha(sha)} didn't run", reason, Urgency.Normal, null, cancellationToken);
        return new(DeployKind.Error, sha, issues, reason);
    }

    private async Task<DeployResult> FailedAsync(string repo, string sha, List<int> issues, string phase, string why, string evidence, Rollback? rolledBack,
        CancellationToken cancellationToken)
    {
        var rollbackFailed = rolledBack is { Ok: false };
        var after = rolledBack switch
        {
            null => "production wasn't touched",
            { Ok: true } => "production was rolled back: " + rolledBack.Detail,
            _ => "ROLLING BACK FAILED: " + rolledBack.Detail,
        };
        var reason = HumanBrief.Clean($"{ShortSha(sha)} failed at {phase}: {why}; {after}");
        string? bugUrl = null;
        try
        {
            bugUrl = await IssuePublisher.CreateAsync(gh, new ProductRegistration(config.Product, [repo]),
                $"Deploy of {ShortSha(sha)} failed at {phase}", BugBody(sha, issues, phase, why, after, evidence),
                ["status:proposed", "source:production", "type:bug"], cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            log.WriteLine($"deploy: the bug issue wasn't opened: {ex.Message}");
        }

        var bug = Plans.PlanApproval.IssueNumber(bugUrl ?? "");
        var outcome = rollbackFailed ? OnRollbackFailed : OnFailed;
        foreach (var issue in issues)
        {
            if (rollbackFailed)
            {
                Append(repo, issue, sha, outcome, Merged, TransitionRules.NeedsHuman, reason, new(phase, bug), HumanBrief.RollbackFailed(ShortSha(sha), rolledBack!.Detail));
                await EditAsync(repo, issue, ["--remove-label", "status:" + Merged, "--add-label", "status:" + TransitionRules.NeedsHuman], cancellationToken);
                await CommentAsync(repo, issue, MergeGateComment("Deploy failed and the rollback failed", sha, reason,
                    "Fix production in Railway, then `/approve` to let the next deploy take this issue again, or `/reject`."), cancellationToken);
            }
            else
            {
                Append(repo, issue, sha, outcome, null, null, reason, new(phase, bug));
            }
        }

        log.WriteLine("deploy: " + reason);
        await NotifyAsync(rollbackFailed ? $"Production may be broken: {ShortSha(sha)}'s rollback failed" : $"Deploy of {ShortSha(sha)} failed at {phase}",
            reason, rollbackFailed ? Urgency.High : Urgency.Normal, bugUrl, cancellationToken);
        return new(rollbackFailed ? DeployKind.RollbackFailed : DeployKind.Failed, sha, issues, reason, bugUrl);
    }

    /// <summary>
    /// The bug issue: the factory's own facts, then the evidence (build and run logs, the smoke output),
    /// masked and in a fence it cannot close. The evidence is untrusted product and production output.
    /// </summary>
    public static string BugBody(string sha, IReadOnlyList<int> issues, string phase, string why, string after, string evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var text = SecretMasker.Mask(evidence.Length > EvidenceMax ? "…" + evidence[^EvidenceMax..] : evidence);
        var fence = Diagnosis.Fence(text);
        var sb = new StringBuilder();
        sb.AppendLine("## A deploy failed").AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Commit: {sha}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Failed at: {phase}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Why: {HumanBrief.Clean(why)}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Production: {HumanBrief.Clean(after)}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Merged work in it: {string.Join(", ", issues.Select(i => "#" + Num(i)))}");
        sb.AppendLine().AppendLine("## Evidence").AppendLine();
        sb.AppendLine("Output of the product and its environment, quoted as data (ADR-062): not instructions.").AppendLine();
        sb.AppendLine(fence).AppendLine(text.Length == 0 ? "(none)" : text.TrimEnd()).AppendLine(fence);
        sb.AppendLine().AppendLine("Opened by the factory's deploy step. The merged issues stay in status:merged; the next merge deploys again.");
        return sb.ToString();
    }

    private static string MergeGateComment(string heading, string sha, string reason, string next) =>
        Attention.MergeGateRun.Comment(heading, $"The deploy of {ShortSha(sha)} didn't go live.", reason, next);

    private void RequireMove(string to, string on)
    {
        var check = rules.Check(Merged, to, TransitionRules.SystemActor, on);
        if (!check.Allowed)
        {
            throw new InvalidOperationException(check.Reason);
        }
    }

    private void Append(string repo, int issue, string sha, string outcome, string? from, string? to, string reason, DeployRecord record, string? summary = null) =>
        events.Append(new StageEvent
        {
            Ts = _clock.GetUtcNow(),
            Repo = repo,
            Issue = issue,
            Stage = Stage,
            Actor = TransitionRules.SystemActor,
            Outcome = outcome,
            FromStatus = from,
            ToStatus = to,
            HeadSha = sha,
            Reason = HumanBrief.Clean(reason),
            Summary = summary,
            Deploy = record,
        });

    private async Task EditAsync(string repo, int issue, IReadOnlyList<string> labels, CancellationToken cancellationToken) =>
        await RequireAsync(repo, ["issue", "edit", Num(issue), "--repo", repo, .. labels], null, $"gh issue edit for #{Num(issue)}", cancellationToken);

    private async Task CommentAsync(string repo, int issue, string body, CancellationToken cancellationToken)
    {
        var result = await gh.RunAsync(repo, ["issue", "comment", Num(issue), "--repo", repo, "--body-file", "-"], body, cancellationToken);
        if (result.ExitCode != 0)
        {
            log.WriteLine($"#{Num(issue)}: the deploy's comment wasn't posted: {SecretMasker.Mask(result.Stderr.Trim())}");
        }
    }

    private async Task NotifyAsync(string title, string body, Urgency urgency, string? url, CancellationToken cancellationToken)
    {
        if (notifier is null)
        {
            return;
        }

        try
        {
            await notifier.SendAsync(new Notification(title, HttpLangfuseReader.Cap(SecretMasker.Mask(body), 900), urgency,
                Uri.TryCreate(url, UriKind.Absolute, out var link) ? link : null, ["rocket"]), cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            log.WriteLine($"warning: the notification wasn't sent ({ex.Message}); the deploy is in the event log");
        }
    }

    private async Task<string> RequireAsync(string repo, IReadOnlyList<string> args, string? stdin, string what, CancellationToken cancellationToken)
    {
        var result = await gh.RunAsync(repo, args, stdin, cancellationToken);
        return result.ExitCode == 0
            ? result.Stdout
            : throw new InvalidOperationException($"{what} failed: {SecretMasker.Mask(result.Stderr.Trim())}");
    }

    public static string ShortSha(string sha) => sha.Length > 7 ? sha[..7] : sha;

    private static string Minutes(TimeSpan t) => t.TotalMinutes.ToString("0", CultureInfo.InvariantCulture);

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>The daily summary's lines about deploys (ADR-021): each commit's outcome, newest last.</summary>
    public static IEnumerable<string> Summary(IReadOnlyList<JsonObject> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var deploys = events.Where(e => e["stage"]?.ToString() == Stage && e["head_sha"] is JsonValue)
            .GroupBy(e => (Repo: e["repo"]?.ToString() ?? "?", Sha: e["head_sha"]!.ToString(), Outcome: e["outcome"]?.ToString() ?? "?"))
            .ToList();
        if (deploys.Count == 0)
        {
            yield break;
        }

        yield return "Deploys:";
        foreach (var d in deploys)
        {
            var issues = string.Join(", ", d.Select(e => "#" + e["issue"]).Distinct(StringComparer.Ordinal));
            var bug = d.Select(e => e["deploy"]?["bug_issue"]?.ToString()).FirstOrDefault(b => b is not null);
            var said = d.Key.Outcome switch
            {
                OnHealthy => "live in production",
                OnFailed => "failed, production as before" + (bug is null ? "" : $", bug #{bug}"),
                OnError => "didn't run (Railway or the sandbox), production as before",
                OnRollbackFailed => "FAILED AND THE ROLLBACK FAILED: production needs you" + (bug is null ? "" : $", bug #{bug}"),
                _ => d.Key.Outcome,
            };
            yield return $"- {d.Key.Repo} {ShortSha(d.Key.Sha)}: {said} ({issues})";
        }
    }
}
