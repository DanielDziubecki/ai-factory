using System.Globalization;
using Factory.Core.Attention;
using Factory.Core.Friction;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using OpenTelemetry.Trace;

namespace Factory.Cli;

/// <summary>
/// factory ops --issue N [--apply] [--no-evals] [--started-by WHO] [--root DIR]
///
/// The factory-ops role (ADR-057) on friction issue N of the factory's own repo (friction.yml
/// `repo`), one the judge opened. The evidence comes from the event log, rebuilt by the judge's
/// detectors, never from the issue's text; the role reads it as untrusted data after the injection
/// gate, in a read-only checkout of the factory's main in a borrowed sandbox, and holds no token or
/// Langfuse key. Its edits are checked by <see cref="OpsGuard"/> (never a brake) and applied by code to
/// a clone on the VPS. Without --apply: everything up to the PR, printed, nothing pushed or posted.
/// With --apply: a draft PR to the factory's repo titled [risk:high] and labelled risk:high (labels are extra: nothing depends on them), a comment on the friction
/// issue, then each changed judging stage's answer key (ADR-051) unless --no-evals; the PR is marked
/// ready only when every changed stage's key passed. Never merged by the factory. Exit 0, or 1 when
/// the role gave no usable proposal.
/// </summary>
public static class OpsCommand
{
    public const string Role = "factory_ops";
    public const string PrOpened = "pr_opened";

    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var paths = FactoryPaths.Discover(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var config = FrictionConfig.Load(Path.Combine(paths.Config, "friction.yml"));
        var budgets = BudgetsConfig.Load(Path.Combine(paths.Config, "budgets.yml"));
        var models = ModelsConfig.Load(Path.Combine(paths.Config, "models.yml"));
        var (roleConfig, _, model) = models.Resolve(Role);
        if (roleConfig.Input != RoleConfig.FrictionInput)
        {
            throw new FormatException($"models.yml: the {Role} role must have input: friction");
        }

        var issue = int.TryParse(Program.Require(o, "issue"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
            ? n
            : throw new ArgumentException("--issue must be a positive issue number");
        var apply = o.ContainsKey("apply");
        var repo = config.Repo;
        var headRepo = config.Ops.HeadRepo.Length > 0 ? config.Ops.HeadRepo : repo;
        var now = DateTimeOffset.UtcNow;
        var events = new EventLog(FactoryState.EventsPath()).For(EventLog.Job(o.GetValueOrDefault("job")), EventLog.Starter(o.GetValueOrDefault("started-by"), EventLog.ByHuman));
        var tokens = FactoryState.GitHub()
            ?? throw new InvalidOperationException($"factory-ops needs the factory's GitHub token in {FactoryState.GitHubEnvPath()} (bash scripts/setup-github.sh)");
        var gh = new GhCli(tokens);

        using var issueLock = IssueLock.TryTake(FactoryState.IssueLocksPath(), repo, issue);
        if (issueLock is null)
        {
            Console.Error.WriteLine($"another factory run works on {repo}#{issue}; this one does nothing");
            return StageCommand.Waits;
        }

        // the friction issue: the factory's own, open, with the judge's marker
        var view = await gh.RunAsync(repo, ["issue", "view", Num(issue), "--repo", repo, "--json", "number,title,state,author,body,comments"], null, cancellationToken);
        var target = view.ExitCode == 0
            ? FrictionTarget.Parse(view.Stdout, tokens.Login)
            : throw new InvalidOperationException($"gh issue view failed: {SecretMasker.Mask(view.Stderr.Trim())}");

        // the finding as the judge sees it now, from the event log
        var all = new EventReader(events.Path).All();
        var world = JudgeWorld.Empty;
        if (target.Fingerprint.StartsWith("stuck:", StringComparison.Ordinal) && StuckRepo(target.Fingerprint) is { } stuckRepo)
        {
            var list = await gh.RunAsync(stuckRepo, ["issue", "list", "--repo", stuckRepo, "--state", "open", "--limit", "1000", "--json", "number,labels,createdAt"], null, cancellationToken);
            var open = list.ExitCode == 0 ? OpenIssue.ParseList(list.Stdout) : [];
            world = new JudgeWorld(new Dictionary<string, IReadOnlyList<OpenIssue>>(StringComparer.Ordinal) { [stuckRepo] = open },
                Tick.StageStatuses(TransitionRules.Load(paths), models));
        }

        world = world with { Repos = JudgeWorld.RegisteredRepos(paths, config.Repo) };
        var finding = Detectors.Find(all, config, budgets, world, now).FirstOrDefault(f => f.Fingerprint == target.Fingerprint);
        if (finding is null || finding.Count == 0)
        {
            Console.WriteLine($"#{issue} ({target.Fingerprint}): the judge finds no event of it in the last {config.WindowDays} days; nothing to fix. Close the issue if it is over.");
            return 0;
        }

        // the inputs: the finding, diagnoses of its newest runs, and what people with write access commented
        using var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ai-factory-ops");
        var inputs = new List<StageInput>
        {
            new($"friction #{Num(issue)}: {finding.Fingerprint} (factory judge, from events.jsonl)",
                FrictionIssues.Body(new FrictionStep(finding, FrictionAction.Unchanged, issue, finding.Count, null), config, now)),
        };
        inputs.AddRange(await DiagnosesAsync(finding, all, config.Ops.Diagnoses, http, cancellationToken));
        var writers = await RepoWriters.AmongAsync(gh, repo, target.Comments.Select(c => c.Author), cancellationToken);
        inputs.AddRange(target.Comments.Where(c => writers.Contains(c.Author))
            .Select(c => new StageInput($"comment by {c.Author} (write access) on #{Num(issue)}", c.Body, Trusted: true)));

        // the day's limits, before any model runs
        if (!new EventReader(events.Path).WithinDailyRuns(budgets.RateLimits.StageRunsPerDay, now))
        {
            throw new InvalidOperationException($"the daily limit of {budgets.RateLimits.StageRunsPerDay} stage runs (budgets.yml rate_limits.stage_runs_per_day) is reached; factory-ops didn't run");
        }

        var opsToday = all.Count(e => e["stage"]?.ToString() == Role && e["model"] is not null && Spend.Ts(e) >= new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero));
        if (opsToday >= budgets.RateLimits.OpsRunsPerDay)
        {
            throw new InvalidOperationException($"factory-ops ran {opsToday} time(s) today, the limit of budgets.yml rate_limits.ops_runs_per_day; it didn't run");
        }

        // where the PR will go: checked before the model runs, so a missing permission costs no run
        if (apply)
        {
            await RequireAccessAsync(gh, repo, headRepo, cancellationToken);
        }

        // ADR-024: Jev reads everything untrusted the model would read, before it runs
        var openRouterKey = FactoryState.OpenRouterKey()
            ?? throw new InvalidOperationException($"factory-ops needs the injection gate's OpenRouter key in {FactoryState.OpenRouterEnvPath()} (bash scripts/setup-jev.sh)");
        var attention = AttentionConfig.Load(Path.Combine(paths.Config, "attention.yml"));
        var verdict = await new InjectionGate(new OpenRouterJev(http, attention, openRouterKey), attention).CheckAsync(inputs, cancellationToken);
        events.Append(new StageEvent
        {
            Ts = DateTimeOffset.UtcNow,
            Repo = repo,
            Issue = issue,
            Stage = InjectionGate.EventStage,
            Actor = TransitionRules.SystemActor,
            Outcome = verdict.Outcome.ToString().ToLowerInvariant(),
            Error = verdict.Model is null ? verdict.Reason : $"{verdict.Reason} [{verdict.Model}]",
        });
        switch (verdict.Outcome)
        {
            case GateOutcome.Unavailable:
                throw new InvalidOperationException($"the injection gate couldn't ask Jev ({verdict.Reason}); no model ran");
            case GateOutcome.Suspected:
                Console.Error.WriteLine($"injection gate: {verdict.Reason}; factory-ops didn't run");
                if (apply)
                {
                    await CommentAsync(gh, repo, issue, $"**factory-ops didn't run:** the injection gate suspected the evidence ({SecretMasker.Mask(verdict.Reason)}). Daniel looks at the events listed above.", cancellationToken);
                }

                return 1;
            default:
                Console.Error.WriteLine($"injection gate: {verdict.Reason}");
                break;
        }

        // ADR-042's read-only checkout of main, here of the factory's repo, in the sandbox it borrows
        var product = new ProductRegistration(config.Ops.Sandbox, [repo]);
        var sandbox = new IncusSandbox();
        var work = Workspace.For(product, issue, target.Title);
        await EnsureCloneAsync(sandbox, product, work, cancellationToken);
        var mainSha = await new MainCheckoutWorkspace(sandbox).PrepareAsync(product, work, cancellationToken);
        Console.Error.WriteLine($"worktree: {work.Worktree} in {product.Sandbox} at {repo} main {mainSha[..12]}, read-only");

        using var tracing = Telemetry.Start(Console.Error);
        var request = new StageRequest(Role, product, issue, inputs, work.Worktree, Title: target.Title);
        var result = await new StageRunner(paths, models, budgets, new SchemaValidator(paths.Schemas), new IncusAgentRunner(), events, runFiles: new RunFiles(FactoryState.RunsPath()))
            .RunAsync(request, cancellationToken);
        tracing?.ForceFlush();
        Console.Error.WriteLine(result.Summary(Role, product.Name));
        if (result.Output is null)
        {
            Console.Error.WriteLine($"no usable proposal: {result.Error}");
            if (apply)
            {
                await CommentAsync(gh, repo, issue, $"**factory-ops gave no usable proposal.**\n\n{Diagnosis.FromResult(request, result, model).ToMarkdown()}", cancellationToken);
            }

            return 1;
        }

        var proposal = OpsProposal.Parse(result.Output);
        var guard = OpsGuard.Check(proposal.Edits);
        if (proposal.Escalates || guard.Allowed.Count == 0)
        {
            var why = proposal.Escalates
                ? "It asks Daniel a question instead:\n\n" + OutputMarkdown.Render(Role, result.Output, result.TraceId)
                : guard.TouchedBrake ? "Every edit it proposed touched a brake, so none was applied." : "It proposed no edit.";
            return await NoPrAsync(gh, repo, issue, proposal, guard, why, apply, cancellationToken);
        }

        // the edits, applied by code to the VPS clone on a fresh branch from main
        var branch = $"{config.Ops.BranchPrefix}{Num(issue)}-{Workspace.Slug(proposal.Title)}";
        var checkout = new OpsCheckout(new LocalGit(), Path.Combine(Path.GetDirectoryName(FactoryState.EventsPath())!, "ops", product.RepoFolder), repo);
        await checkout.PrepareAsync(branch, cancellationToken);
        var clonePaths = new FactoryPaths(checkout.Dir);
        var mainRevisions = EvalPlan.Revisions(clonePaths);
        var modelsPath = Path.Combine(clonePaths.Config, "models.yml");
        var mainModels = await File.ReadAllTextAsync(modelsPath, cancellationToken);
        try
        {
            OpsEdits.Apply(checkout.Dir, guard.Allowed);
        }
        catch (FormatException ex)
        {
            return await NoPrAsync(gh, repo, issue, proposal, guard, $"Its edits didn't apply to main: {ex.Message}", apply, cancellationToken);
        }

        // models.yml may change a model or a prompt, never a role's tools, the harness or the workspace
        var modelsBrakes = OpsGuard.ModelsBrakes(mainModels, await File.ReadAllTextAsync(modelsPath, cancellationToken));
        if (modelsBrakes.Count > 0)
        {
            await checkout.RestoreAsync("factory/config/models.yml", cancellationToken);
            guard = new GuardVerdict(
                [.. guard.Allowed.Where(e => e.Path != "factory/config/models.yml")],
                [.. guard.Refused, .. guard.Allowed.Where(e => e.Path == "factory/config/models.yml").Select(e => new RefusedEdit(e, string.Join("; ", modelsBrakes)))]);
        }

        var changed = await checkout.StageAsync(cancellationToken);
        if (changed.FirstOrDefault(OpsGuard.IsBrakePath) is { } brake)
        {
            // the guard already refused these; a brake in the staged change means something slipped past it
            throw new InvalidOperationException($"the staged change touches the brake {brake}; nothing is pushed");
        }

        if (changed.Count == 0)
        {
            return await NoPrAsync(gh, repo, issue, proposal, guard, "Its edits change nothing on main.", apply, cancellationToken);
        }

        var needs = EvalPlan.Needs(mainRevisions, EvalPlan.Revisions(clonePaths), changed.Contains("factory/config/models.yml"),
            role => models.Roles.TryGetValue(role, out var r) && r.Tools is { } set && models.Tools[set].All(RoleConfig.ReadOnlyTools.Contains),
            ExpandHome(config.Ops.EvalCasesDir));
        var body = OpsMarkdown.PrBody(proposal, repo, issue, target.Fingerprint, guard, needs, result.TraceId);
        Console.WriteLine(await checkout.DiffStatAsync(cancellationToken));
        if (!apply)
        {
            Console.WriteLine($"---- would open a draft PR to {repo} from {headRepo}:{branch}: {OpsMarkdown.PrTitle(proposal, guard)}");
            Console.WriteLine(body);
            Console.Error.WriteLine($"nothing pushed or posted; the change is staged in {checkout.Dir}; --apply opens the PR");
            return 0;
        }

        var commit = await checkout.CommitAsync(tokens.Login, OpsMarkdown.PrTitle(proposal, guard), $"Proposed by factory-ops for friction #{Num(issue)} ({target.Fingerprint}).", cancellationToken);
        await checkout.PushAsync(headRepo, commit, branch, await tokens.TokenAsync(headRepo, cancellationToken), cancellationToken);
        var (prNumber, prUrl) = await OpenPrAsync(gh, repo, headRepo, tokens.Login, branch, OpsMarkdown.PrTitle(proposal, guard), body, cancellationToken);
        var labels = new List<string>(config.Ops.Labels);
        if (OpsMarkdown.TouchesBrake(proposal, guard))
        {
            labels.Add(config.Ops.BrakeLabel);
        }

        await LabelAsync(gh, repo, prNumber, labels, cancellationToken);
        events.Append(new StageEvent
        {
            Ts = DateTimeOffset.UtcNow,
            Repo = repo,
            Issue = issue,
            Pr = prNumber,
            Stage = Role,
            Actor = TransitionRules.SystemActor,
            Outcome = PrOpened,
            HeadSha = commit,
            Reason = $"{target.Fingerprint}: {Detectors.OneLine(proposal.Title, 100)}",
        });
        await CommentAsync(gh, repo, issue, OpsMarkdown.IssueComment(proposal, prUrl, guard, null), cancellationToken);
        Console.WriteLine(prUrl);

        // ADR-051: each changed judging stage's answer key, from the proposal's checkout; ready only when all passed
        var passed = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (!o.ContainsKey("no-evals"))
        {
            foreach (var need in needs.Where(x => x.Way == EvalWay.Key))
            {
                var exit = await StageEvalCommand.RunAsync(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["product"] = config.Ops.EvalProduct,
                    ["role"] = need.Role,
                    ["cases"] = need.Cases!,
                    ["k"] = Num(config.Ops.EvalK),
                    ["root"] = checkout.Dir,
                }, cancellationToken);
                passed[need.Role] = exit == 0;
            }
        }

        if (needs.Count > 0)
        {
            // only pass or fail per stage: the cases are private and never leave the VPS (ADR-014)
            var lines = needs.Select(x => $"- `{x.Role}`: " + (passed.TryGetValue(x.Role, out var ok) ? ok ? $"its answer key passed (pass^{Num(config.Ops.EvalK)})" : "its answer key FAILED" : "not run"));
            await PrCommentAsync(gh, repo, prNumber, "**Answer keys (ADR-051)**\n\n" + string.Join("\n", lines), cancellationToken);
        }

        if (EvalPlan.Ready(needs, passed))
        {
            var ready = await gh.RunAsync(repo, ["pr", "ready", Num(prNumber), "--repo", repo], null, cancellationToken);
            Console.Error.WriteLine(ready.ExitCode == 0 ? "the PR is ready for Daniel's review" : $"warning: gh pr ready failed: {SecretMasker.Mask(ready.Stderr.Trim())}");
        }
        else
        {
            Console.Error.WriteLine("the PR stays a draft: a changed stage's answer key didn't pass, didn't run, or doesn't exist");
        }

        return 0;
    }

    /// <summary>The repo of a stuck finding's fingerprint (stuck:owner/name#N:status).</summary>
    private static string? StuckRepo(string fingerprint)
    {
        var rest = fingerprint["stuck:".Length..];
        var hash = rest.IndexOf('#', StringComparison.Ordinal);
        return hash > 0 ? rest[..hash] : null;
    }

    /// <summary>Diagnoses of the finding's newest runs with a trace (ADR-020): the event, and its observations when a Viewer key is there.</summary>
    private static async Task<IReadOnlyList<StageInput>> DiagnosesAsync(Finding finding, IReadOnlyList<System.Text.Json.Nodes.JsonObject> all, int max,
        HttpClient http, CancellationToken cancellationToken)
    {
        var picked = finding.Evidence.Where(e => e.TraceId is not null).TakeLast(max).ToList();
        if (picked.Count == 0)
        {
            return [];
        }

        var reader = FactoryState.LangfuseViewer(http, Console.Error);
        var inputs = new List<StageInput>();
        foreach (var e in picked)
        {
            var line = all.LastOrDefault(x => x["trace_id"]?.ToString() == e.TraceId);
            if (line is null)
            {
                continue;
            }

            IReadOnlyList<ObservationSummary> observations = [];
            if (reader is not null)
            {
                try
                {
                    observations = await reader.ObservationsAsync(e.TraceId!, e.Ts, cancellationToken);
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException)
                {
                    Console.Error.WriteLine($"warning: couldn't read trace {e.TraceId} from Langfuse ({ex.Message}); using the event only");
                }
            }

            inputs.Add(new StageInput($"diagnosis of run {e.Id} (factory diagnose --trace {e.TraceId})", Diagnosis.FromEvent(line, observations).ToMarkdown()));
        }

        return inputs;
    }

    /// <summary>
    /// The factory's account must be able to push the branch: to the repo itself (write access) or to its
    /// own fork of it (friction.yml ops.head_repo). Without it nothing runs; docs/SETUP.md says what Daniel grants.
    /// </summary>
    private static async Task RequireAccessAsync(GhCli gh, string repo, string headRepo, CancellationToken cancellationToken)
    {
        if (headRepo == repo)
        {
            var perm = await gh.RunAsync(repo, ["api", $"repos/{repo}", "--jq", ".permissions.push"], null, cancellationToken);
            if (perm.ExitCode != 0 || perm.Stdout.Trim() != "true")
            {
                throw new InvalidOperationException($"the factory's account can't push to {repo}; give it write access or a fork in friction.yml ops.head_repo (docs/SETUP.md §19)");
            }

            return;
        }

        var fork = await gh.RunAsync(headRepo, ["api", $"repos/{headRepo}", "--jq", ".parent.full_name + \" \" + (.permissions.push|tostring)"], null, cancellationToken);
        if (fork.ExitCode != 0 || !string.Equals(fork.Stdout.Trim(), $"{repo} true", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{headRepo} isn't a fork of {repo} the factory's account can push to (docs/SETUP.md, factory-ops)");
        }
    }

    /// <summary>The factory's repo, public, cloned into the borrowed sandbox once, without credentials (as scripts/sandbox.sh clones a product).</summary>
    private static async Task EnsureCloneAsync(IncusSandbox sandbox, ProductRegistration product, Workspace work, CancellationToken cancellationToken)
    {
        var has = await sandbox.ExecAsync(product.Sandbox, ["git", "-C", work.RepoDir, "rev-parse", "--git-dir"], IncusAgentRunner.AgentHome, TimeSpan.FromMinutes(1), cancellationToken);
        if (has.ExitCode == 0)
        {
            return;
        }

        // the proxy settings live in /etc/environment; the URL and folder go in as arguments, never into the script
        var clone = await sandbox.ExecAsync(product.Sandbox,
            ["sh", "-c", "set -a; . /etc/environment; set +a; exec git clone -q --no-tags \"$0\" \"$1\"", OpsCheckout.PublicUrl(product.MainRepo), work.RepoDir],
            IncusAgentRunner.AgentHome, TimeSpan.FromMinutes(5), cancellationToken);
        if (clone.ExitCode != 0)
        {
            throw new InvalidOperationException($"cloning {product.MainRepo} into {product.Sandbox} failed: {SecretMasker.Mask(clone.Stderr.Trim())}");
        }
    }

    private static async Task<(int Number, string Url)> OpenPrAsync(GhCli gh, string repo, string headRepo, string login, string branch, string title, string body, CancellationToken cancellationToken)
    {
        var head = headRepo == repo ? branch : $"{headRepo[..headRepo.IndexOf('/', StringComparison.Ordinal)]}:{branch}";
        // only the factory's own PR: anyone may open a PR from a branch of the same name in a fork of their own
        var list = await gh.RunAsync(repo, ["pr", "list", "--repo", repo, "--head", branch, "--author", login, "--state", "open", "--json", "number,url", "--jq", ".[0] | select(.) | \"\\(.number) \\(.url)\""], null, cancellationToken);
        var existing = list.ExitCode == 0 ? list.Stdout.Trim() : "";
        if (existing.Length == 0)
        {
            var create = await gh.RunAsync(repo, ["pr", "create", "--repo", repo, "--base", "main", "--head", head, "--draft", "--title", title, "--body-file", "-"], body, cancellationToken);
            if (create.ExitCode != 0)
            {
                throw new InvalidOperationException($"the branch is pushed, but gh pr create failed: {SecretMasker.Mask(create.Stderr.Trim())}");
            }

            var url = create.Stdout.Trim().Split('\n')[^1].Trim();
            return (Number(url), url);
        }

        var parts = existing.Split(' ', 2);
        var edit = await gh.RunAsync(repo, ["pr", "edit", parts[0], "--repo", repo, "--title", title, "--body-file", "-"], body, cancellationToken);
        if (edit.ExitCode != 0)
        {
            Console.Error.WriteLine($"warning: gh pr edit failed: {SecretMasker.Mask(edit.Stderr.Trim())}");
        }

        return (Number(parts[1]), parts[1]);
    }

    /// <summary>Labels the PR; a label the account may not set (write revoked, fork path) is a warning: the title and the body's top still say [risk:high].</summary>
    private static async Task LabelAsync(GhCli gh, string repo, int pr, IReadOnlyList<string> labels, CancellationToken cancellationToken)
    {
        var args = new List<string> { "pr", "edit", Num(pr), "--repo", repo };
        foreach (var label in labels)
        {
            args.Add("--add-label");
            args.Add(label);
        }

        var result = await gh.RunAsync(repo, args, null, cancellationToken);
        if (result.ExitCode != 0)
        {
            Console.Error.WriteLine($"warning: couldn't label PR #{Num(pr)} {string.Join(", ", labels)} ({SecretMasker.Mask(result.Stderr.Trim())}); the title still says it");
        }
    }

    private static async Task<int> NoPrAsync(GhCli gh, string repo, int issue, OpsProposal proposal, GuardVerdict guard, string why, bool apply, CancellationToken cancellationToken)
    {
        var comment = OpsMarkdown.IssueComment(proposal, null, guard, why);
        Console.WriteLine(comment);
        if (apply)
        {
            await CommentAsync(gh, repo, issue, comment, cancellationToken);
        }

        return 0;
    }

    private static async Task CommentAsync(GhCli gh, string repo, int issue, string body, CancellationToken cancellationToken)
    {
        var result = await gh.RunAsync(repo, ["issue", "comment", Num(issue), "--repo", repo, "--body-file", "-"], SecretMasker.Mask(body), cancellationToken);
        if (result.ExitCode != 0)
        {
            Console.Error.WriteLine($"warning: couldn't comment on #{Num(issue)}: {SecretMasker.Mask(result.Stderr.Trim())}");
        }
    }

    private static async Task PrCommentAsync(GhCli gh, string repo, int pr, string body, CancellationToken cancellationToken)
    {
        var result = await gh.RunAsync(repo, ["pr", "comment", Num(pr), "--repo", repo, "--body-file", "-"], body, cancellationToken);
        if (result.ExitCode != 0)
        {
            Console.Error.WriteLine($"warning: couldn't comment on PR #{Num(pr)}: {SecretMasker.Mask(result.Stderr.Trim())}");
        }
    }

    private static int Number(string url) =>
        int.TryParse(url[(url.LastIndexOf('/') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new InvalidOperationException("gh's answer had no PR number");

    private static string ExpandHome(string path) =>
        path == "~" || path.StartsWith("~/", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.TrimStart('~', '/'))
            : path;

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}
