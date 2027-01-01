using System.Globalization;
using Factory.Core.Attention;
using Factory.Core.Commands;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using OpenTelemetry.Trace;

namespace Factory.Cli;

/// <summary>
/// factory stage &lt;role&gt; --product &lt;name&gt; [--issue N] [--post] [--dry-run] [--started-by tick|human|command] [--job ID] [--as-status S] [--root DIR]
///
/// Runs one stage of the factory for a product (ADR-017): on the VPS, outside the sandbox; the
/// model work inside the product's sandbox. --dry-run prints the prompt and Pi's arguments and
/// runs nothing. A role with `input: plan` reads the product plan, and --post publishes its
/// result as a GitHub issue. A role with `input: issue` works on --issue N, only while the issue
/// is in a status the role moves from (transitions.yml); --post comments the result there and
/// moves the label. A role with `input: pr` (the reviewer, ADR-030) works on the issue's open PR by
/// the factory, in a worktree at the PR's head; --post comments the review on the PR and the issue.
/// Its events share one job id (--job, else a new one) and say who started it (--started-by, else human; ADR-041).
/// --as-status S runs the role on the issue as if it were in status S, without --post only: a trial of a
/// role on a real ticket that comments, pushes and moves nothing (ADR-063).
/// Exit 0 for a valid output (including a question for Daniel), 1 when a human
/// has to look.
/// </summary>
public static class StageCommand
{
    /// <summary>The exit code of a stage that didn't run yet and asks to be tried again soon: a review whose PR's CI still runs (ADR-036).</summary>
    public const int Waits = 3;

    public static async Task<int> RunAsync(string role, Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var paths = FactoryPaths.Discover(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var models = ModelsConfig.Load(Path.Combine(paths.Config, "models.yml"));
        var budgets = BudgetsConfig.Load(Path.Combine(paths.Config, "budgets.yml"));
        var product = ProductRegistration.Load(paths, Program.Require(o, "product"));
        var (roleConfig, provider, model) = models.Resolve(role);
        var schemas = new SchemaValidator(paths.Schemas);
        var issue = o.TryGetValue("issue", out var n)
            ? int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
                ? number
                : throw new ArgumentException("--issue must be a positive issue number")
            : 0;
        // ADR-041: one job id for every event of this run; the tick passes its own, so its crash record joins them
        var events = new EventLog(FactoryState.EventsPath()).For(EventLog.Job(o.GetValueOrDefault("job")), EventLog.Starter(o.GetValueOrDefault("started-by"), EventLog.ByHuman));

        // ADR-047: one stage at a time on an issue, whoever started it; the other one does nothing and waits
        using var issueLock = issue > 0 ? IssueLock.TryTake(FactoryState.IssueLocksPath(), product.MainRepo, issue) : null;
        if (issue > 0 && issueLock is null)
        {
            Console.Error.WriteLine($"another factory stage runs on {product.MainRepo}#{issue}; this one does nothing");
            return Waits;
        }

        using var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ai-factory-stage-executor");
        var sources = new ProductSources(http);

        // the factory's GitHub token (ADR-022): to read an issue, and for --post; checked before any model runs
        IGh? gh = null;
        IGitHubTokenSource? tokens = null;
        if (o.ContainsKey("post") || roleConfig.ReadsIssue)
        {
            tokens = FactoryState.GitHub()
                ?? throw new InvalidOperationException($"this needs the factory's GitHub token in {FactoryState.GitHubEnvPath()} (bash scripts/setup-github.sh)");
            gh = new GhCli(tokens);
        }

        // a role with tools that write changes code, with the workspace checks (ADR-026); a PR's
        // reviewer (ADR-030) and an issue role with read-only tools (ADR-042) only read
        var reviews = roleConfig.Input == RoleConfig.PrInput;
        var space = models.WorkspaceOf(roleConfig);
        var develops = space == StageWorkspace.Development;
        var readsMain = space == StageWorkspace.MainCheckout;
        var designs = space == StageWorkspace.Design;

        // the injection gate's key (ADR-024): an issue stage never runs without the gate
        string? openRouterKey = null;
        if (roleConfig.ReadsIssue && !o.ContainsKey("dry-run"))
        {
            openRouterKey = FactoryState.OpenRouterKey()
                ?? throw new InvalidOperationException($"an issue stage needs the injection gate's OpenRouter key in {FactoryState.OpenRouterEnvPath()} (bash scripts/setup-jev.sh)");
        }

        IssueStage? issueStage = null;
        string? status = null;
        string issueTitle = "";
        PullRequestSnapshot? pr = null;
        IReadOnlyList<string> issueLabels = [];
        IReadOnlyList<int> dependsOn = [];
        List<StageInput> inputs;
        string? stageRules = null;
        switch (roleConfig.Input)
        {
            case "plan":
                inputs = [await sources.PlanAsync(product, cancellationToken)];
                break;
            case RoleConfig.IssueInput or RoleConfig.PrInput:
                if (issue == 0)
                {
                    throw new ArgumentException($"the {role} works on an issue: give --issue N");
                }

                issueStage = new IssueStage(TransitionRules.Load(paths), budgets.Loops, gh!, events, factoryLogin: tokens!.Login, stage: product.Stage);
                var snapshot = await issueStage.ReadAsync(product.MainRepo, issue, cancellationToken);
                status = o.TryGetValue("as-status", out var trial)
                    ? issueStage.TrialStatus(role, trial, o.ContainsKey("post"))
                    : issueStage.RequireStatus(snapshot, role);
                issueTitle = snapshot.Title;
                issueLabels = snapshot.Labels;
                if (develops)
                {
                    // ADR-155: what the developer builds on, its ADR-079 waits and its plan dependencies
                    dependsOn = [.. OpenIssue.Dependencies(snapshot.Title, snapshot.Body), .. PlanDependencies.For(new PlanStore(FactoryState.PlansPath()), product.MainRepo, issue)];
                }

                // ADR-061: an idea's planner plans again, so the plan /approve would build is forgotten first
                if (IdeaPlan.Plans(roleConfig) && o.ContainsKey("post")
                    && new PlanStore(FactoryState.PlansPath()).RemoveIdea(product.MainRepo, issue))
                {
                    Console.Error.WriteLine($"{product.MainRepo}#{issue}: the earlier plan's record is gone; this round records the new one");
                }

                // ADR-027: what accounts with write access wrote goes to the model, not to the injection gate
                var writers = await RepoWriters.AmongAsync(gh!, product.MainRepo, [snapshot.Author, .. snapshot.Comments.Select(c => c.Author)], cancellationToken);
                // ADR-031: the developer reads the latest spec and what answers it, not every spec round
                // ADR-143: an idea's planner and critic read the latest plans and critique and every decision, not every round
                var thread = develops ? DeveloperThread.Comments(snapshot, writers) : PlanThread.Comments(role, snapshot, writers);
                inputs = [.. IssueStage.Inputs(product.MainRepo, issue, snapshot, writers, thread), await sources.PlanAsync(product, cancellationToken)];
                if (MilestoneContext.For(new PlanStore(FactoryState.PlansPath()), product.MainRepo, issue) is { } milestone)
                {
                    inputs.Add(milestone);
                }

                inputs.AddRange(await sources.GuidesAsync(product, cancellationToken));   // ADR-145: its rules and the index of its knowledge base

                inputs.Add(await sources.FileListAsync(product, cancellationToken));
                stageRules = product.StageRules();   // ADR-097, ADR-117: an MVP's judges keep a round for what breaks the main path, security or data
                if (reviews)
                {
                    // ADR-030: the one open PR the factory opened for the issue, its diff and its comments
                    pr = await PullRequests.FindAsync(gh!, product.MainRepo, issue, tokens!.Login, cancellationToken);
                    var diff = await PullRequests.DiffAsync(gh!, product.MainRepo, pr.Number, cancellationToken);
                    var prWriters = await RepoWriters.AmongAsync(gh!, product.MainRepo, [pr.Author, .. pr.Comments.Select(c => c.Author)], cancellationToken);
                    inputs.AddRange(PullRequests.Inputs(product.MainRepo, pr, diff, prWriters));
                    // ADR-135: a later round reads what changed since the last review, and after two rounds of changes, looks for their cause
                    var rounds = ReviewRounds.Read(snapshot.Comments, tokens!.Login);
                    var previous = ReviewRounds.Previous(rounds, pr.HeadSha);
                    var since = previous is null ? null : await ReviewRounds.SinceAsync(gh!, product.MainRepo, previous.Sha, pr.HeadSha, cancellationToken);
                    inputs.AddRange(ReviewRounds.Inputs(product.MainRepo, pr.Number, ReviewRounds.Mode(rounds, pr.HeadSha), previous, pr.HeadSha, since));
                }

                break;
            case RoleConfig.FrictionInput:
                throw new ArgumentException($"the {role} works on a friction issue in the factory's repo: run `factory ops --issue N` (ADR-057)");
            default:
                throw new FormatException($"models.yml: role {role} has unknown input '{roleConfig.Input}' (plan, issue or pr)");
        }

        if (o.ContainsKey("dry-run"))
        {
            var common = await File.ReadAllTextAsync(Path.Combine(paths.Prompts, "_common.md"), cancellationToken);
            var rolePrompt = await File.ReadAllTextAsync(Path.Combine(paths.Prompts, roleConfig.Prompt), cancellationToken);
            if (stageRules is { Length: > 0 })
            {
                rolePrompt = rolePrompt.TrimEnd() + "\n\n" + stageRules;
            }

            rolePrompt = PromptBuilder.WithTimeLimit(rolePrompt, budgets.Timeout(roleConfig.Budget));
            var skills = SkillLibrary.For(paths.Skills, roleConfig, issueLabels);
            var prompt = PromptBuilder.Build(common, rolePrompt, roleConfig.Schema is null ? null : schemas.Text(roleConfig.Schema), inputs, skills: skills);
            var args = PiArguments.For(models.Harness, provider, model, roleConfig.Tools is { } set ? models.Tools[set] : null, "<prompt>", models.McpToolsOf(roleConfig), roleConfig.Thinking);
            var where = designs ? $"\nworktree: {DesignFiles.Work(product, issue).Worktree} on {DesignFiles.Work(product, issue).Branch}, from main; the design in {DesignFiles.Dir(issue)}/, where an earlier one from that branch is put back first"
                : develops ? $"\nworktree: {Workspace.For(product, issue, issueTitle).Worktree} on {Workspace.For(product, issue, issueTitle).Branch}"
                : pr is not null ? $"\nworktree: {Workspace.For(product, issue, issueTitle).Worktree} at {pr.Url} head {pr.HeadSha}"
                : readsMain ? $"\nworktree: {Workspace.For(product, issue, issueTitle).Worktree} at origin/main, read-only" : "";
            Console.WriteLine($"sandbox: {product.Sandbox}\nmodel:   {model}\ntimeout: {budgets.Timeout(roleConfig.Budget)}\nskills:  {(skills.Count == 0 ? "none" : string.Join(", ", skills.Select(s => s.Name)))}{where}\npi {string.Join(' ', args)}\n\n{prompt}");
            return 0;
        }

        // ADR-155: a developer doesn't start, and doesn't escalate, while an issue it builds on is open and unmerged
        if (develops && await DependencyGate.BlockerAsync(gh!, product.MainRepo, issue, dependsOn, cancellationToken) is { } blocker)
        {
            Console.Error.WriteLine($"{product.MainRepo}#{issue}: {Tick.WaitReason(blocker)}; the developer didn't run (ADR-155)");
            return Waits;
        }

        var runner = new IncusAgentRunner();
        // a trial (--as-status) tells no phone: nothing in it waits for Daniel (ADR-063)
        var notifier = o.ContainsKey("as-status") ? null : FactoryState.Notifier(http, Console.Error, paths);
        // ADR-107: the developer may run on any provider of its pool, so the PR's author is the provider it last ran on
        var authorProvider = reviews
            ? ProviderBalance.LastProvider(models, new EventReader(events.Path).All(), product.MainRepo, issue, DeveloperThread.Developer)
                ?? (models.Roles.TryGetValue(DeveloperThread.Developer, out var author) ? author.Provider : null)
            : null;
        var request = new StageRequest(role, product, issue, inputs, Labels: issueLabels, Title: issueTitle, Avoid: authorProvider, Rules: stageRules);

        // ADR-040: a ticket whose stages reached budgets.yml per_ticket_usd goes to a human before any gate or model runs
        if (issueStage is not null && budgets.PerTicketUsd > 0)
        {
            var spent = Spend.Ticket(new EventReader(events.Path).All(), product.MainRepo, issue);
            if (spent >= budgets.PerTicketUsd)
            {
                return await StopForBudgetAsync(issueStage, request, status!, spent, budgets.PerTicketUsd, o.ContainsKey("post"), notifier, cancellationToken);
            }
        }

        // ADR-036: red CI goes back to the developer without a model run; ADR-151: the review may run beside checks still going
        if (pr is not null)
        {
            var checks = await PullRequestChecks.ReadAsync(gh!, product.MainRepo, pr.HeadSha, cancellationToken);
            switch (PullRequestChecks.State(checks))
            {
                case CiState.Pending:
                    var gate = AttentionConfig.Load(Path.Combine(paths.Config, "attention.yml"));
                    var onChanges = issueStage!.Decide(product.MainRepo, issue, status!, role, PullRequestChecks.ChangesResult()).To;
                    if (PullRequestChecks.ReviewsBeside(checks, gate.AutoMerge.EnabledFor(product.Name), onChanges, gate.Jev.SendAfterChecks))
                    {
                        Console.Error.WriteLine($"{pr.Url}: CI still runs on the PR; the {role} reads it meanwhile, and the merge gate waits for CI (ADR-151)");
                        break;
                    }

                    Console.Error.WriteLine($"{pr.Url}: CI still runs on the PR; the {role} waits for it");
                    return Waits;
                case CiState.Failed:
                    return await SendBackForCiAsync(issueStage!, gh!, request, status!, pr, checks, o.ContainsKey("post"), notifier, events.Path, tokens!.Login, cancellationToken);
                default:
                    break;
            }
        }

        // budgets.yml rate_limits.stage_runs_per_day: checked before any model runs (ADR-010)
        var limit = budgets.RateLimits.StageRunsPerDay;
        if (!new EventReader(events.Path).WithinDailyRuns(limit, DateTimeOffset.UtcNow))
        {
            var error = $"the daily limit of {limit} stage runs (budgets.yml rate_limits.stage_runs_per_day) is reached; the stage didn't run";
            events.Append(new StageEvent
            {
                Ts = DateTimeOffset.UtcNow,
                Repo = product.MainRepo,
                Issue = issue,
                Stage = role,
                Actor = "system",
                Model = model,
                Outcome = "budget_exceeded",
                Error = error,
            });
            Console.Error.WriteLine(error);
            var refused = new Diagnosis(product.Name, product.MainRepo, role, "budget_exceeded", null, model, error, null, null, null, null, []);
            await FactoryState.NotifyAsync(notifier, refused.ToNotification(null), Console.Error, cancellationToken);
            return 1;
        }

        // ADR-178: a run cut off without a word (the VPS went down, the stage crashed) left its work in the worktree, which
        // this stage is about to clear
        var unfinished = new UnfinishedWork(new IncusSandbox());
        if ((develops || readsMain) && await unfinished.RescueAsync(product.Sandbox, Workspace.For(product, issue, issueTitle), cancellationToken) is { } rescued)
        {
            Console.Error.WriteLine(rescued);
        }

        // ADR-149: what a run that was cut off left, read by the gate below like any untrusted input
        var resumes = false;
        if (develops && await unfinished.InputAsync(product.Sandbox, Workspace.For(product, issue, issueTitle), cancellationToken) is { } left)
        {
            request = request with { Inputs = [.. request.Inputs, left] };
            resumes = true;
            Console.Error.WriteLine($"input: {left.Source}");
        }

        // ADR-024: Jev reads everything the model would read, before it runs
        if (issueStage is not null)
        {
            var attention = AttentionConfig.Load(Path.Combine(paths.Config, "attention.yml"));
            var verdict = await new InjectionGate(new OpenRouterJev(http, attention, openRouterKey!), attention).CheckAsync(request.Inputs, cancellationToken);
            events.Append(new StageEvent
            {
                Ts = DateTimeOffset.UtcNow,
                Repo = product.MainRepo,
                Issue = issue,
                Stage = InjectionGate.EventStage,
                Actor = TransitionRules.SystemActor,
                Outcome = verdict.Outcome.ToString().ToLowerInvariant(),
                Error = verdict.Model is null ? verdict.Reason : $"{verdict.Reason} [{verdict.Model}]",
            });
            switch (verdict.Outcome)
            {
                case GateOutcome.Unavailable:
                    throw new InvalidOperationException($"the injection gate couldn't ask Jev ({verdict.Reason}); no model ran and nothing moved");
                case GateOutcome.Suspected:
                    if (develops && o.ContainsKey("post"))
                    {
                        // Daniel can't edit it, so kept it could stop the ticket again after every answer
                        await unfinished.DiscardAsync(product.Sandbox, Workspace.For(product, issue, issueTitle), cancellationToken);
                    }

                    return await StopIssueAsync(issueStage, request, status!, verdict, o.ContainsKey("post"), notifier, cancellationToken);
                default:
                    Console.Error.WriteLine($"injection gate: {verdict.Reason}");
                    break;
            }
        }

        // ADR-026: a fresh worktree from main in the sandbox, where the model works with its tools
        DevelopmentWorkspace? workspace = null;
        Workspace? work = null;
        string? baseSha = null;
        if (develops)
        {
            workspace = new DevelopmentWorkspace(new IncusSandbox(), new LocalGit(), models.Workspace.Required(), FactoryState.ReposPath());
            work = Workspace.For(product, issue, issueTitle);
            baseSha = await workspace.PrepareAsync(product, work, tokens!.Login, cancellationToken);
            request = request with { WorkingDirectory = work.Worktree };
            Console.Error.WriteLine($"worktree: {work.Worktree} on {work.Branch}, from main at {baseSha[..12]}");
        }

        // ADR-063: the developer builds on the design Daniel approved, its commit first on the branch
        string? startSha = null;
        if (develops && new EventReader(events.Path).DesignOf(product.MainRepo, issue) is { Commit: { } design })
        {
            startSha = await workspace!.ApplyDesignAsync(product, work!, issue, design, cancellationToken);
            Console.Error.WriteLine($"design: the approved design {design[..12]} is the branch's first commit");
        }

        // ADR-166: after a conflict with main the approved PR is merged in, and the developer only resolves it. Not over
        // unfinished work, whose patch already holds what the stopped run made of it
        var carried = false;
        if (develops && !resumes && new EventReader(events.Path).ConflictOf(product.MainRepo, issue) is { } conflict)
        {
            var approved = conflict.Sha;
            var start = startSha ?? baseSha!;
            var failure = await workspace!.CarryAsync(product, work!, start, approved, cancellationToken);
            carried = failure is null;
            if (carried)
            {
                request = request with { Inputs = [.. request.Inputs, CarriedWork.Input(product.MainRepo, issue, approved, start, conflict.Answered)] };
            }

            Console.Error.WriteLine(carried
                ? $"carried: the approved {approved[..12]} is merged onto main, the developer resolves the conflicts (ADR-166)"
                : $"carried: nothing, the developer builds from main: {failure}");
        }

        // ADR-173: a ticket with an approved design changes a screen, so its developer gets the camera. "Before" is main, so
        // pictures from the round that saw it stay when this worktree already holds the change
        AppCamera? camera = null;
        if (startSha is not null)
        {
            var made = new AppCamera(new IncusSandbox(), new LocalGit(), Path.Combine(paths.Root, "factory", "design"), FactoryState.ReposPath());
            var problem = await made.PrepareAsync(product.Sandbox, work!, carried || resumes, cancellationToken);
            camera = problem is null ? made : null;
            Console.Error.WriteLine(problem is null ? "camera: ready, for the PR's screens before and after" : $"camera: none, the PR gets no pictures: {problem}");
        }

        // ADR-063: the designer's worktree on factory/N-design from main, its pinned tools and its MCP config
        DesignTools? designTools = null;
        EarlierDesign? earlier = null;
        if (designs)
        {
            workspace = new DevelopmentWorkspace(new IncusSandbox(), new LocalGit(), models.Workspace.Required(), FactoryState.ReposPath());
            work = DesignFiles.Work(product, issue);
            baseSha = await workspace.PrepareAsync(product, work, tokens!.Login, cancellationToken);
            // ADR-185: after /answer the designer edits its earlier design instead of drawing it again
            earlier = await workspace.RestoreDesignAsync(product, work, issue, cancellationToken);
            Console.Error.WriteLine(earlier.Commit is null ? $"design: no earlier one to edit: {earlier.Reason}" : $"design: a redesign, {earlier.Reason}");
            designTools = new DesignTools(new IncusSandbox(), Path.Combine(paths.Root, "factory", "design"));
            await designTools.PrepareAsync(product.Sandbox, models, roleConfig, cancellationToken);
            request = request with { WorkingDirectory = work.Worktree };
            Console.Error.WriteLine($"worktree: {work.Worktree} on {work.Branch}, from main at {baseSha[..12]}; design tools ready");
        }

        // ADR-030: the issue's worktree rebuilt at the PR's head, where the reviewer reads with its tools
        if (pr is not null)
        {
            work = Workspace.For(product, issue, issueTitle);
            await new ReviewWorkspace(new IncusSandbox()).PrepareAsync(product, work, pr, cancellationToken);
            request = request with { WorkingDirectory = work.Worktree };
            Console.Error.WriteLine($"worktree: {work.Worktree} at {pr.Url} head {pr.HeadSha[..12]}");
        }

        // ADR-042: the issue's worktree rebuilt at main, where a spec stage reads the code with its read-only tools
        if (readsMain)
        {
            work = Workspace.For(product, issue, issueTitle);
            var mainSha = await new MainCheckoutWorkspace(new IncusSandbox()).PrepareAsync(product, work, cancellationToken);
            request = request with { WorkingDirectory = work.Worktree };
            Console.Error.WriteLine($"worktree: {work.Worktree} at main {mainSha[..12]}, read-only");
        }

        if (develops && await unfinished.BeginAsync(product.Sandbox, work!, startSha ?? baseSha!, cancellationToken) is { } unmarked)
        {
            Console.Error.WriteLine(unmarked);
        }

        using var tracing = Telemetry.Start(Console.Error);
        var result = await new StageRunner(paths, models, budgets, schemas, runner, events, runFiles: new RunFiles(FactoryState.RunsPath()))
            .RunAsync(request, cancellationToken);
        tracing?.ForceFlush();

        Console.Error.WriteLine(result.Summary(role, product.Name));
        Console.Error.WriteLine($"event: {events.Path}" + (result.TraceId is null ? "" : $", trace {result.TraceId}"));
        // ADR-178: whatever stopped it (the time limit, the provider, a broken answer), its work goes to the next run
        if (develops && result.Output is null && await unfinished.RescueAsync(product.Sandbox, work!, cancellationToken) is { } kept)
        {
            Console.Error.WriteLine(kept);
        }
        else if (develops && result.Outcome == StageOutcome.Escalate)
        {
            await unfinished.EndAsync(product.Sandbox, work!, cancellationToken);
        }

        if (result.Output is null)
        {
            Console.Error.WriteLine($"needs a human: {result.Error}");
            // ADR-179: the sandbox went down under the run, so it failed for no reason of its own: like a crash it runs again
            // after the pause (ADR-038), and it uses up neither its one retry nor a push, which the tick sends for the product
            if (o.ContainsKey("post") && issueStage is not null && !Tick.IsThrottledError(result.Error)
                && await new SandboxProbe(new IncusSandbox()).ProblemAsync(product.Sandbox, cancellationToken) is { } down)
            {
                events.Append(SandboxProbe.CutOff(product.MainRepo, issue, role, down, DateTimeOffset.UtcNow));
                Console.Error.WriteLine($"{product.MainRepo}#{issue}: {role} was cut off, {down}; the tick runs it again after the pause (ADR-179)");
                return 1;
            }

            // ADR-046: a run with no valid output takes the issue to needs-human with a comment, so it
            // doesn't sit in its status; a 429 doesn't, it retries by itself after the pause (ADR-038)
            if (issueStage is not null && status is not null && !Tick.IsThrottledError(result.Error))
            {
                // ADR-053: the first no-output since a human answered retries once by itself, without a push
                if (o.ContainsKey("post") && issueStage.RetryOnce(request.Product.MainRepo, request.Issue, role, result.Error))
                {
                    Console.Error.WriteLine($"{request.Product.MainRepo}#{request.Issue}: no valid output; the next tick runs the {role} once more before it asks a human (ADR-053)");
                    return 1;
                }

                await StopForNoOutputAsync(issueStage, request, status, result.Error, o.ContainsKey("post"), cancellationToken);
            }

            // ADR-127: a usage limit retries by itself after the pause (ADR-038): no push, nothing for Daniel to do
            if (Tick.IsThrottledError(result.Error))
            {
                Console.Error.WriteLine($"{request.Product.MainRepo}#{request.Issue}: {role} stopped at a usage limit; the tick retries it after the pause, no push");
                return 1;
            }

            // the diagnosis comes from the executor's own result: instant, and it doesn't wait for
            // Langfuse to ingest the trace (ADR-020); `factory diagnose --trace` reads Langfuse later
            await FactoryState.NotifyAsync(notifier, Diagnosis.FromResult(request, result, model).ToNotification(
                request.Issue > 0 ? new Uri($"https://github.com/{request.Product.MainRepo}/issues/{request.Issue.ToString(CultureInfo.InvariantCulture)}") : null,
                request.Issue > 0 ? request.Issue : null, request.Title), Console.Error, cancellationToken);
            return 1;
        }

        var body = OutputMarkdown.Render(role, result.Output, result.TraceId);
        if (designTools is not null && result.Outcome == StageOutcome.Done)
        {
            var designRun = new DesignRun(TransitionRules.Load(paths), issueStage!, new IncusSandbox(), tokens, workspace!, designTools, work!, baseSha!, redesign: earlier?.Commit is not null);
            return await FinishDesignAsync(designRun, request, result, status!, o.ContainsKey("post"), notifier, model, cancellationToken);
        }

        if (develops && workspace is not null && result.Outcome == StageOutcome.Done)
        {
            var mergeGate = AttentionConfig.Load(Path.Combine(paths.Config, "attention.yml")).AutoMerge.EnabledFor(product.Name);
            var development = new DevelopmentRun(TransitionRules.Load(paths), issueStage!, gh!, tokens!, workspace, work!, baseSha!, budgets.Timeout("check"), startSha, mergeGate, carried, camera);
            var code = await FinishDevelopmentAsync(development, request, result, status!, o.ContainsKey("post"), notifier, model, cancellationToken);
            // only now: a sandbox that stops during the checks throws above, and the finished commits are still to be saved (ADR-178)
            await unfinished.EndAsync(product.Sandbox, work!, cancellationToken);
            if (o.ContainsKey("post"))
            {
                await unfinished.DiscardAsync(product.Sandbox, work!, cancellationToken);
            }

            return code;
        }

        if (pr is not null)
        {
            var review = new ReviewRun(issueStage!, gh!, events, tokens!.Login, authorProvider: authorProvider);
            return await FinishReviewAsync(review, request, result, status!, pr, o.ContainsKey("post"), notifier, model, MvpDefault(paths, gh!, request, events), cancellationToken);
        }

        // ADR-061: a plan /approve couldn't build (a cycle, a key twice) stops at a human like no output
        if (issueStage is not null && IdeaPlan.Plans(roleConfig) && result.Outcome == StageOutcome.Done && IdeaPlan.Unbuildable(result.Output) is { } unbuildable)
        {
            await StopForNoOutputAsync(issueStage, request, status!, $"the plan can't be built: {unbuildable}", o.ContainsKey("post"), cancellationToken);
            return 1;
        }

        if (issueStage is not null)
        {
            return await FinishIssueAsync(issueStage, request, result, status!, body, o.ContainsKey("post"), notifier, model, IdeaPlan.Plans(roleConfig), MvpDefault(paths, gh, request, events), cancellationToken);
        }

        if (gh is null)
        {
            Console.WriteLine(body);
            return 0;
        }

        // a plan waits for /approve, which builds it from the factory's record (src/Factory.Core/Plans);
        // one /approve couldn't build is posted as a plain proposal instead
        ApprovablePlan? plan = null;
        if (result.Outcome != StageOutcome.Escalate && ApprovablePlan.IsPlan(result.Output))
        {
            try
            {
                plan = ApprovablePlan.Parse(result.Output);
            }
            catch (FormatException ex)
            {
                Console.Error.WriteLine($"warning: the plan can't be approved ({ex.Message}), so it is posted as a proposal");
            }
        }

        var (title, labels) = result.Outcome == StageOutcome.Escalate
            ? ($"Question from the {role}", new[] { "status:needs-human" })
            : plan is not null
                ? ($"Plan for {product.Name}: {string.Join(", ", plan.Milestones.Select(m => m.Key))}",
                    plan.InjectionSuspected
                        ? new[] { "status:needs-human", "source:agent", IssueStage.InjectionLabel }
                        : new[] { "status:needs-human", "source:agent" })
                : ($"{role} proposal for {product.Name}", new[] { "status:proposed", "source:agent" });
        var url = await IssuePublisher.CreateAsync(gh, product, title, body, labels, cancellationToken);
        Console.WriteLine(url);
        if (plan is not null)
        {
            var planIssue = PlanApproval.IssueNumber(url)
                ?? throw new InvalidOperationException("the plan was posted, but gh's answer had no issue number, so /approve can't build it");
            new PlanStore(FactoryState.PlansPath()).Create(product.MainRepo, planIssue, result.Output);
            Console.Error.WriteLine($"plan recorded: /approve on issue {planIssue} creates its {plan.TicketCount} tickets");
        }

        if (result.Outcome == StageOutcome.Escalate && Uri.TryCreate(url.Split('\n')[^1].Trim(), UriKind.Absolute, out var link))
        {
            await FactoryState.NotifyAsync(notifier, Diagnosis.FromResult(request, result, model).ToNotification(link), Console.Error, cancellationToken);
        }

        return 0;
    }

    /// <summary>
    /// The gate stopped the stage (ADR-024): shown (without --post), or a comment that says why
    /// without quoting the input, the move to needs-human by system with the flag, and a push.
    /// </summary>
    private static async Task<int> StopIssueAsync(IssueStage stage, StageRequest request, string from, GateVerdict verdict,
        bool post, INotifier? notifier, CancellationToken cancellationToken)
    {
        var repo = request.Product.MainRepo;
        var decision = stage.Stopped(from, verdict.Reason);
        if (decision.To is not { } to)
        {
            throw new InvalidOperationException($"the injection gate stopped the {request.Role}, but transitions.yml has no move for it: {decision.Reason}");
        }

        Console.Error.WriteLine($"injection gate: {verdict.Reason}; the {request.Role} didn't run");
        if (!post)
        {
            Console.Error.WriteLine($"with --post: comment on {repo}#{request.Issue}, status:{from} → status:{to} +{IssueStage.InjectionLabel}");
            return 0;
        }

        await stage.ApplyAsync(repo, request.Issue, request.Role, from, decision, IssueStage.StoppedComment(request.Role, verdict.Reason), cancellationToken, actor: TransitionRules.SystemActor);
        Console.Error.WriteLine($"{repo}#{request.Issue}: commented, status:{from} → status:{to} +{IssueStage.InjectionLabel}");
        var link = new Uri($"https://github.com/{repo}/issues/{request.Issue.ToString(CultureInfo.InvariantCulture)}");
        var stopped = new Diagnosis(request.Product.Name, repo, request.Role, IssueStage.InjectionOutcome, null, verdict.Model ?? "jev", verdict.Reason, null, null, null, null, []);
        await FactoryState.NotifyAsync(notifier, stopped.ToNotification(link, request.Issue, request.Title), Console.Error, cancellationToken);
        return 0;
    }

    /// <summary>
    /// A stage gave no valid output (ADR-046): shown (without --post), or a comment with the executor's
    /// error and the move to needs-human by <c>system</c>. The push goes out from the caller.
    /// </summary>
    private static async Task StopForNoOutputAsync(IssueStage stage, StageRequest request, string from, string? error,
        bool post, CancellationToken cancellationToken)
    {
        var repo = request.Product.MainRepo;
        var decision = stage.NoOutput(from, request.Role, error);
        if (decision.To is not { } to)
        {
            Console.Error.WriteLine($"no valid output, but transitions.yml has no move for it: {decision.Reason}");
            return;
        }

        if (!post)
        {
            Console.Error.WriteLine($"with --post: comment on {repo}#{request.Issue}, status:{from} → status:{to}");
            return;
        }

        await stage.ApplyAsync(repo, request.Issue, request.Role, from, decision, IssueStage.NoOutputComment(request.Role, error), cancellationToken, actor: TransitionRules.SystemActor);
        Console.Error.WriteLine($"{repo}#{request.Issue}: commented, status:{from} → status:{to}");
    }

    /// <summary>
    /// The ticket reached budgets.yml per_ticket_usd (ADR-040): shown (without --post), or a comment
    /// with the spend, the move to needs-human by system with <c>flag:budget-exceeded</c>, and a push.
    /// </summary>
    private static async Task<int> StopForBudgetAsync(IssueStage stage, StageRequest request, string from, double spent, double limit,
        bool post, INotifier? notifier, CancellationToken cancellationToken)
    {
        var repo = request.Product.MainRepo;
        var decision = stage.OverBudget(from, spent, limit, request.Role);
        if (decision.To is not { } to)
        {
            throw new InvalidOperationException($"the ticket's budget is used up, but transitions.yml has no move for it: {decision.Reason}");
        }

        Console.Error.WriteLine($"budget: {decision.Reason}; the {request.Role} didn't run");
        if (!post)
        {
            Console.Error.WriteLine($"with --post: comment on {repo}#{request.Issue}, status:{from} → status:{to} +{IssueStage.BudgetLabel}");
            return 0;
        }

        await stage.ApplyAsync(repo, request.Issue, request.Role, from, decision, IssueStage.OverBudgetComment(request.Role, spent, limit), cancellationToken, actor: TransitionRules.SystemActor);
        Console.Error.WriteLine($"{repo}#{request.Issue}: commented, status:{from} → status:{to} +{IssueStage.BudgetLabel}");
        var link = new Uri($"https://github.com/{repo}/issues/{request.Issue.ToString(CultureInfo.InvariantCulture)}");
        var stopped = new Diagnosis(request.Product.Name, repo, request.Role, Spend.TicketOutcome, null, "none", decision.Reason, null, null, null, null, []);
        await FactoryState.NotifyAsync(notifier, stopped.ToNotification(link, request.Issue, request.Title), Console.Error, cancellationToken);
        return 0;
    }

    /// <summary>
    /// A designer run's end (ADR-063): the executor's checks, the screenshots, the push of the design
    /// branch and the question to Daniel; without --post only the checks, and what --post would do.
    /// </summary>
    private static async Task<int> FinishDesignAsync(DesignRun design, StageRequest request, StageResult result, string from,
        bool post, INotifier? notifier, string model, CancellationToken cancellationToken)
    {
        var repo = request.Product.MainRepo;
        var outcome = await design.FinishAsync(request, result, from, post, cancellationToken);
        var move = outcome.Decision.To is { } to ? $"status:{from} → status:{to}" : $"no move ({outcome.Decision.Reason})";
        Console.Error.WriteLine($"factory checks: {(outcome.Check.Passed ? "passed" : "failed")}, {outcome.Check.Reason}");
        if (!post)
        {
            Console.WriteLine(outcome.Comment);
            Console.Error.WriteLine(outcome.Check.Passed
                ? $"with --post: push {DesignFiles.Branch(request.Issue)} at {outcome.Check.Head![..12]}, comment on {repo}#{request.Issue}, {move}"
                : $"with --post: comment on {repo}#{request.Issue}, {move}");
            return outcome.Check.Passed ? 0 : 1;
        }

        Console.Error.WriteLine($"{repo}#{request.Issue}: design pushed and commented, {move}");
        var link = new Uri($"https://github.com/{repo}/issues/{request.Issue.ToString(CultureInfo.InvariantCulture)}");
        var why = outcome.Check.Passed ? result : result with { Error = outcome.Check.Reason };
        await FactoryState.NotifyAsync(notifier, Diagnosis.FromResult(request, why, model).ToNotification(link, request.Issue, request.Title), Console.Error, cancellationToken);
        return 0;
    }

    /// <summary>
    /// A developer run's end (ADR-026): the executor's checks, then the push, the PR and the move;
    /// without --post only the checks, and what --post would do. A failed check is a push to the phone.
    /// </summary>
    private static async Task<int> FinishDevelopmentAsync(DevelopmentRun development, StageRequest request, StageResult result, string from,
        bool post, INotifier? notifier, string model, CancellationToken cancellationToken)
    {
        var repo = request.Product.MainRepo;
        var outcome = await development.FinishAsync(request, result, from, post, cancellationToken);
        var move = outcome.Decision.To is { } to ? $"status:{from} → status:{to}" : $"no move ({outcome.Decision.Reason})";
        Console.Error.WriteLine($"factory checks: {(outcome.Check.Passed ? "passed" : "failed")}, {outcome.Check.Reason}");
        if (!post)
        {
            Console.WriteLine(outcome.Comment);
            Console.Error.WriteLine(outcome.Check.Passed
                ? $"with --post: push the branch, open the PR, {move}"
                : $"with --post: comment on {repo}#{request.Issue}, {move}");
            return outcome.Check.Passed ? 0 : 1;
        }

        Console.Error.WriteLine(outcome.PrUrl is { } url ? $"{repo}#{request.Issue}: {url}, {move}" : $"{repo}#{request.Issue}: commented, {move}");
        if (!outcome.Check.Passed && !outcome.Retried)
        {
            var link = new Uri($"https://github.com/{repo}/issues/{request.Issue.ToString(CultureInfo.InvariantCulture)}");
            var failed = new Diagnosis(request.Product.Name, repo, request.Role, DevelopmentRun.ChecksFailed, result.Attempts, model, outcome.Check.Reason, null, null, null, result.TraceId, []);
            await FactoryState.NotifyAsync(notifier, failed.ToNotification(link, request.Issue, request.Title), Console.Error, cancellationToken);
        }

        return 0;
    }

    /// <summary>
    /// A review's end (ADR-030): shown (without --post), or commented on the PR and the issue with the
    /// move transitions.yml gives for the verdict; an approval moves nothing and waits for a human's
    /// merge. A push when it now waits for a human.
    /// </summary>
    /// <summary>
    /// Red CI on the factory's PR (ADR-036): the failed jobs' log tails go on the PR and the issue as the
    /// latest review, and the issue moves back to in-dev like a review's <c>changes</c>, bounded by
    /// review_rounds. No model runs, so it isn't a stage run against the daily limit.
    /// </summary>
    private static async Task<int> SendBackForCiAsync(IssueStage stage, IGh gh, StageRequest request, string from, PullRequestSnapshot pr,
        IReadOnlyList<CiCheck> checks, bool post, INotifier? notifier, string eventsPath, string factoryLogin, CancellationToken cancellationToken)
    {
        var repo = request.Product.MainRepo;
        var failed = PullRequestChecks.Failed(checks);
        var tails = await PullRequestChecks.TailsAsync(gh, repo, failed, cancellationToken);
        var comment = PullRequestChecks.SendBack(pr, failed, tails, request.Role);
        var result = PullRequestChecks.ChangesResult();
        var decision = stage.Decide(repo, request.Issue, from, request.Role, result);
        if (decision.To is not { } to)
        {
            throw new InvalidOperationException($"transitions.yml has no move for a review's changes: {decision.Reason}");
        }

        var move = $"status:{from} → status:{to}{string.Concat(decision.Flags.Select(f => $" +{f}"))}";
        if (!post)
        {
            Console.WriteLine(comment);
            Console.Error.WriteLine($"CI failed; with --post: comment on {pr.Url} and {repo}#{request.Issue}, {move}");
            return 0;
        }

        // a retry in the same turn edits this comment instead of posting it again (ADR-040)
        var turn = PostedComment.Turn(new EventReader(eventsPath).All(), repo, request.Issue);
        await PostedComment.PostAsync(gh, repo, "pr", pr.Number, comment, PostedComment.Marker($"{request.Role}-ci", request.Issue, turn), pr.Comments, factoryLogin, cancellationToken);
        await stage.ApplyAsync(repo, request.Issue, request.Role, from, decision, comment, cancellationToken);
        Console.Error.WriteLine($"{pr.Url}: CI failed, sent back; {repo}#{request.Issue}: {move}");
        if (to == TransitionRules.NeedsHuman)
        {
            var link = new Uri($"https://github.com/{repo}/issues/{request.Issue.ToString(CultureInfo.InvariantCulture)}");
            var why = result with { Error = decision.Reason };
            await FactoryState.NotifyAsync(notifier, Diagnosis.FromResult(request, why, "none").ToNotification(link, request.Issue, request.Title), Console.Error, cancellationToken);
        }

        return 0;
    }

    private static async Task<int> FinishReviewAsync(ReviewRun review, StageRequest request, StageResult result, string from, PullRequestSnapshot pr,
        bool post, INotifier? notifier, string model, Func<StageResult, CancellationToken, Task<bool>>? takeDefault, CancellationToken cancellationToken)
    {
        var repo = request.Product.MainRepo;
        var outcome = await review.FinishAsync(request, result, from, pr, post, cancellationToken);
        var decision = outcome.Decision;
        var move = decision.To is { } to
            ? $"status:{from} → status:{to}{string.Concat(decision.Flags.Select(f => $" +{f}"))}"
            : $"no move: {decision.Reason}";
        if (!post)
        {
            Console.WriteLine(outcome.Comment);
            Console.Error.WriteLine($"with --post: comment on {pr.Url} and {repo}#{request.Issue}, {move}");
            return 0;
        }

        Console.Error.WriteLine($"{pr.Url}: review posted; {repo}#{request.Issue}: {move}");
        if (decision.To == TransitionRules.NeedsHuman && decision.On == "escalate" && takeDefault is not null && await takeDefault(result, cancellationToken))
        {
            return 0;
        }

        if (decision.To == TransitionRules.NeedsHuman)
        {
            var link = new Uri($"https://github.com/{repo}/issues/{request.Issue.ToString(CultureInfo.InvariantCulture)}");
            var why = decision.Note is null ? result : result with { Error = decision.Reason };
            await FactoryState.NotifyAsync(notifier, Diagnosis.FromResult(request, why, model).ToNotification(link, request.Issue, request.Title), Console.Error, cancellationToken);
        }

        return 0;
    }

    /// <summary>
    /// ADR-112: in an MVP, right after a stage escalated, the factory takes the recommended option of a question the
    /// stage marked non-critical, by the same command path as Daniel's /pick. True when it was applied: no push then.
    /// Null for a production product or without a GitHub client.
    /// </summary>
    private static Func<StageResult, CancellationToken, Task<bool>>? MvpDefault(FactoryPaths paths, IGh? gh, StageRequest request, EventLog events)
    {
        if (gh is null || request.Product.Stage != ProductStage.Mvp)
        {
            return null;
        }

        return async (result, cancellationToken) =>
        {
            var repo = request.Product.MainRepo;
            if (MvpDefaults.Pick(result.Output) is not { } pick || !MvpDefaults.Allowed(new EventReader(events.Path).All(), repo, request.Issue))
            {
                return false;
            }

            var handler = new CommandHandler(TransitionRules.Load(paths), new HashSet<string>(), events, gh, plans: new PlanStore(FactoryState.PlansPath()));
            var decided = await handler.HandleAsync(MvpDefaults.Request(repo, request.Issue, result.Output!, pick), apply: true, cancellationToken);
            Console.Error.WriteLine($"{repo}#{request.Issue}: MVP default (ADR-112): /pick {pick.ToString(CultureInfo.InvariantCulture)} {decided.Status}, {decided.Reason}");
            return decided.Status == CommandStatus.Applied;
        };
    }

    /// <summary>
    /// An issue stage's result: shown (without --post), or commented on the issue with its label
    /// moved the way transitions.yml says, and a push when it now waits for a human.
    /// </summary>
    private static async Task<int> FinishIssueAsync(IssueStage stage, StageRequest request, StageResult result, string from, string body,
        bool post, INotifier? notifier, string model, bool ideaPlan, Func<StageResult, CancellationToken, Task<bool>>? takeDefault, CancellationToken cancellationToken)
    {
        var repo = request.Product.MainRepo;
        var decision = stage.Decide(repo, request.Issue, from, request.Role, result);
        if (decision.To is not { } to)
        {
            throw new InvalidOperationException($"transitions.yml has no move for this result: {decision.Reason}");
        }

        var flags = string.Concat(decision.Flags.Select(f => $" +{f}"));
        if (!post)
        {
            Console.WriteLine(body);
            Console.Error.WriteLine($"with --post: comment on {repo}#{request.Issue}, status:{from} → status:{to}{flags} ({decision.Reason})");
            return 0;
        }

        // ADR-061: the plan the critic reviews is the one /approve builds, from the factory's record
        if (ideaPlan && to == IdeaPlan.ReviewStatus && result.Output is { } plan)
        {
            new PlanStore(FactoryState.PlansPath()).Create(repo, request.Issue, plan, idea: true);
            Console.Error.WriteLine($"plan recorded: once the critic approves, /approve on #{request.Issue} creates its tickets");
        }

        // ADR-075: the critic's findings on its approval go into the tickets they name, for the refiner
        if (request.Role == IdeaPlan.CriticRole && IdeaPlan.ReviewNotes(result.Output) is { Count: > 0 } notes
            && new PlanStore(FactoryState.PlansPath()).SetReviewNotes(repo, request.Issue, notes))
        {
            Console.Error.WriteLine($"plan review: {notes.Count} finding(s) go into the tickets they name on /approve");
        }

        await stage.ApplyAsync(repo, request.Issue, request.Role, from, decision, body, cancellationToken);
        Console.Error.WriteLine($"{repo}#{request.Issue}: commented, status:{from} → status:{to}{flags} ({decision.Reason})");
        if (to == TransitionRules.NeedsHuman && decision.On == "escalate" && takeDefault is not null && await takeDefault(result, cancellationToken))
        {
            return 0;
        }

        if (to == TransitionRules.NeedsHuman)
        {
            var link = new Uri($"https://github.com/{repo}/issues/{request.Issue.ToString(CultureInfo.InvariantCulture)}");
            var why = decision.Note is null ? result : result with { Error = decision.Reason };
            await FactoryState.NotifyAsync(notifier, Diagnosis.FromResult(request, why, model).ToNotification(link, request.Issue, request.Title), Console.Error, cancellationToken);
        }

        return 0;
    }
}
