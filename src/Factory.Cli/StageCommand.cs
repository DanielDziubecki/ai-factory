using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Plans;
using Factory.Core.Stages;
using OpenTelemetry.Trace;

namespace Factory.Cli;

/// <summary>
/// factory stage &lt;role&gt; --product &lt;name&gt; [--issue N] [--post] [--dry-run] [--root DIR]
///
/// Runs one stage of the factory for a product (ADR-017): on the VPS, outside the sandbox; the
/// model work inside the product's sandbox. --dry-run prints the prompt and Pi's arguments and
/// runs nothing. --post publishes the result as a GitHub issue. Exit 0 for a valid output
/// (including a question for Daniel), 1 when a human has to look.
/// </summary>
public static class StageCommand
{
    public static async Task<int> RunAsync(string role, Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var paths = FactoryPaths.Discover(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var models = ModelsConfig.Load(Path.Combine(paths.Config, "models.yml"));
        var budgets = BudgetsConfig.Load(Path.Combine(paths.Config, "budgets.yml"));
        var product = ProductRegistration.Load(paths, Program.Require(o, "product"));
        var (roleConfig, provider, model) = models.Resolve(role);
        var schemas = new SchemaValidator(paths.Schemas);

        using var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ai-factory-stage-executor");
        IReadOnlyList<StageInput> inputs = roleConfig.Input switch
        {
            "plan" => [await new ProductSources(http).PlanAsync(product, cancellationToken)],
            _ => throw new ArgumentException($"role {role} reads an issue; issue input arrives in Phase 2 step 3"),
        };

        if (o.ContainsKey("dry-run"))
        {
            var common = await File.ReadAllTextAsync(Path.Combine(paths.Prompts, "_common.md"), cancellationToken);
            var rolePrompt = await File.ReadAllTextAsync(Path.Combine(paths.Prompts, roleConfig.Prompt), cancellationToken);
            var prompt = PromptBuilder.Build(common, rolePrompt, roleConfig.Schema is null ? null : schemas.Text(roleConfig.Schema), inputs);
            var args = PiArguments.For(models.Harness, provider, model, tools: false, "<prompt>");
            Console.WriteLine($"sandbox: {product.Sandbox}\nmodel:   {model}\ntimeout: {budgets.Timeout(roleConfig.Budget)}\npi {string.Join(' ', args)}\n\n{prompt}");
            return 0;
        }

        var events = new EventLog(FactoryState.EventsPath());
        var runner = new IncusAgentRunner();
        var issue = o.TryGetValue("issue", out var n) ? int.Parse(n, System.Globalization.CultureInfo.InvariantCulture) : 0;
        var notifier = FactoryState.Notifier(http, Console.Error);
        var request = new StageRequest(role, product, issue, inputs);
        // --post needs the factory's GitHub token (ADR-022); checked before any model runs
        IGh? gh = null;
        if (o.ContainsKey("post"))
        {
            var tokens = FactoryState.GitHub()
                ?? throw new InvalidOperationException($"--post needs the factory's GitHub token in {FactoryState.GitHubEnvPath()} (bash scripts/setup-github.sh)");
            gh = new GhCli(tokens);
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

        using var tracing = Telemetry.Start(Console.Error);
        var result = await new StageRunner(paths, models, budgets, schemas, runner, events)
            .RunAsync(request, cancellationToken);
        tracing?.ForceFlush();

        Console.Error.WriteLine(result.Summary(role, product.Name));
        Console.Error.WriteLine($"event: {events.Path}" + (result.TraceId is null ? "" : $", trace {result.TraceId}"));
        if (result.Output is null)
        {
            Console.Error.WriteLine($"needs a human: {result.Error}");
            // the diagnosis comes from the executor's own result: instant, and it doesn't wait for
            // Langfuse to ingest the trace (ADR-020); `factory diagnose --trace` reads Langfuse later
            await FactoryState.NotifyAsync(notifier, Diagnosis.FromResult(request, result, model).ToNotification(null), Console.Error, cancellationToken);
            return 1;
        }

        var body = OutputMarkdown.Render(role, result.Output, result.TraceId);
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
                        ? new[] { "status:needs-human", "source:agent", "flag:injection-suspected" }
                        : new[] { "status:needs-human", "source:agent" })
                : ($"{role} proposal for {product.Name}", new[] { "status:proposed", "source:agent" });
        var url = await IssuePublisher.CreateAsync(gh, product, title, body, labels, cancellationToken);
        Console.WriteLine(url);
        if (plan is not null)
        {
            var number = PlanApproval.IssueNumber(url)
                ?? throw new InvalidOperationException("the plan was posted, but gh's answer had no issue number, so /approve can't build it");
            new PlanStore(FactoryState.PlansPath()).Create(product.MainRepo, number, result.Output);
            Console.Error.WriteLine($"plan recorded: /approve on issue {number} creates its {plan.TicketCount} tickets");
        }
        if (result.Outcome == StageOutcome.Escalate && Uri.TryCreate(url.Split('\n')[^1].Trim(), UriKind.Absolute, out var link))
        {
            await FactoryState.NotifyAsync(notifier, Diagnosis.FromResult(request, result, model).ToNotification(link), Console.Error, cancellationToken);
        }

        return 0;
    }
}
