using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Factory.Core.Stages;

public enum StageOutcome
{
    /// <summary>A valid output.</summary>
    Done,

    /// <summary>A valid output that asks a human one question.</summary>
    Escalate,

    /// <summary>No valid output (invalid twice, timeout, Pi failed): a human has to look.</summary>
    NeedsHuman,
}

public sealed record StageResult(StageOutcome Outcome, JsonObject? Output, int Attempts, PiOutput? LastPi, string? Error, string? TraceId)
{
    /// <summary>The provider whose usage limit sent the run to its fallback (ADR-085).</summary>
    public string? FallbackFrom { get; init; }

    /// <summary>The models.yml provider the run went on with (ADR-100): a review on another family than its author's counts.</summary>
    public string? FallbackTo { get; init; }

    /// <summary>The author's provider judged the work, on the role's other model for it (ADR-137): the approval counts.</summary>
    public bool OnAuthorModel { get; init; }

    /// <summary>The run was stopped at its time limit (budgets.yml timeouts_minutes).</summary>
    public bool TimedOut { get; init; }

    public bool InjectionSuspected => Output?["injection_suspected"]?.GetValue<bool>() == true;

    /// <summary>The one-line summary for the terminal; Pi's model and tokens only when Pi ran.</summary>
    public string Summary(string role, string product) =>
        $"{role} for {product}: {StageRunner.Label(Outcome)} after {Attempts} attempt(s)" + (LastPi is null ? "" : $", {LastPi}");
}

/// <summary>
/// Everything one stage run needs, resolved from the factory's config and the product. A run
/// moves no status: whoever moves the label records the move (IssueStage, CommandHandler), so the
/// log never claims a move GitHub didn't make. A role with a tool set runs in <c>WorkingDirectory</c>, a
/// path inside the sandbox (the developer's worktree, ADR-026). <c>Labels</c>: the issue's labels when the run
/// started, which choose the role's conditional skills (ADR-028).
/// </summary>
public sealed record StageRequest(string Role, ProductRegistration Product, int Issue, IReadOnlyList<StageInput> Inputs, string? WorkingDirectory = null,
    IReadOnlyCollection<string>? Labels = null, string? Title = null, string? Avoid = null, string? Rules = null);

/// <summary>
/// Runs one stage: prompt, model, validation, one retry, event, trace. Generic: the role's
/// prompt, schema, model and timeout come from config; it knows no role or product by name.
/// </summary>
public sealed class StageRunner(FactoryPaths paths, ModelsConfig models, BudgetsConfig budgets, SchemaValidator schemas, IAgentRunner runner, EventLog events, TimeProvider? clock = null,
    RunFiles? runFiles = null)
{
    public static readonly ActivitySource Source = new("Factory.Stage");

    /// <summary>How much of a first rejection's schema errors the run's event keeps (event.schema.json `rejected`, ADR-132).</summary>
    public const int RejectedMax = 600;

    /// <summary>How the error of a run stopped at its time limit starts.</summary>
    public const string TimedOutError = "timed out after ";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private static readonly System.Text.Json.JsonSerializerOptions Indented = new() { WriteIndented = true };

    public async Task<StageResult> RunAsync(StageRequest request, CancellationToken cancellationToken)
    {
        var (role, provider, model) = models.Resolve(request.Role);
        var tried = new HashSet<string>(StringComparer.Ordinal);
        List<string> fallbacks = [.. provider.Fallback];
        var log = new Notify.EventReader(events.Path).All();
        var now = _clock.GetUtcNow();
        var resets = LimitResets.Known(log, now);
        var timeout = budgets.Timeout(role.Budget);
        var common = await File.ReadAllTextAsync(Path.Combine(paths.Prompts, "_common.md"), cancellationToken);
        var rolePrompt = await File.ReadAllTextAsync(Path.Combine(paths.Prompts, role.Prompt), cancellationToken);
        // ADR-117: the product's stage rules are the factory's own instructions, after the role's
        if (request.Rules is { Length: > 0 } rules)
        {
            rolePrompt = rolePrompt.TrimEnd() + "\n\n" + rules;
        }

        rolePrompt = PromptBuilder.WithTimeLimit(rolePrompt, timeout);

        var schemaText = role.Schema is null ? null : schemas.Text(role.Schema);
        IReadOnlyList<string>? tools = role.Tools is { } set ? models.Tools[set] : null;
        var skills = SkillLibrary.For(paths.Skills, role, request.Labels ?? []);
        var record = new RunRecord(events.JobId, events.StartedBy, RevisionOf(request.Role, skills), FactoryVersion.Sha(paths.Root),
            await runner.PiVersionAsync(request.Product.Sandbox, cancellationToken));

        using var stage = Source.StartActivity($"stage {request.Role}", ActivityKind.Internal);
        stage?.SetTag("langfuse.trace.name", $"{request.Product.Name} {request.Role}");
        stage?.SetTag("langfuse.session.id", request.Product.Name);
        stage?.SetTag("langfuse.trace.metadata.product", request.Product.Name);
        stage?.SetTag("langfuse.trace.metadata.role", request.Role);
        stage?.SetTag("langfuse.trace.metadata.issue", request.Issue);
        stage?.SetTag("langfuse.trace.metadata.skills", string.Join(",", skills.Select(s => s.Name)));
        // ADR-041: which revision of the factory ran, and who started it
        stage?.SetTag("langfuse.trace.metadata.revision", record.Revision);
        stage?.SetTag("langfuse.trace.metadata.factory_sha", record.FactorySha);
        stage?.SetTag("langfuse.trace.metadata.pi_version", record.PiVersion);
        stage?.SetTag("langfuse.trace.metadata.job_id", record.JobId);
        stage?.SetTag("langfuse.trace.metadata.started_by", record.StartedBy);
        var traceId = stage?.TraceId.ToString();

        // ADR-107: a role with a pool runs on its least loaded provider the sandbox lists; the rest of the pool
        // comes before the provider's own fallbacks when that one hits its limit
        if (role.Pool.Count > 0)
        {
            var order = LimitResets.Last(models, ProviderBalance.Order(models, role.Pool, log, now, request.Avoid), resets, now);
            foreach (var (name, index) in order.Select((n, i) => (n, i)))
            {
                var (_, candidate, candidateModel) = models.Resolve(request.Role, name);
                if (PiArguments.Listed(await runner.ListModelsAsync(request.Product.Sandbox, PiArguments.ListModels(models.Harness, candidate), cancellationToken), candidateModel))
                {
                    (provider, model) = (candidate, candidateModel);
                    tried.Add(name);
                    fallbacks = [.. order.Skip(index + 1).Concat(candidate.Fallback).Distinct(StringComparer.Ordinal)];
                    Console.Error.WriteLine($"{request.Role}: runs on {name} ({model}), the least loaded of its pool (ADR-107)");
                    break;
                }

                Console.Error.WriteLine($"{request.Role}: {candidateModel} isn't listed in sandbox {request.Product.Sandbox}; skipped");
            }
        }

        // ADR-137: with every other provider at its limit, the author's own judges the work on another model
        var authorModel = request.Avoid is { } writer && role.AuthorModel.TryGetValue(writer, out var other) ? other : null;
        if (authorModel is not null)
        {
            fallbacks = [.. fallbacks.Where(f => f != request.Avoid), request.Avoid!];
        }

        // ADR-152: a provider that said when its limit resets is asked after every other one until then
        fallbacks = [.. LimitResets.Last(models, fallbacks, resets, now)];
        foreach (var (family, reset) in resets.Where(r => r.Value.GoesLast(now)))
        {
            Console.Error.WriteLine($"{request.Role}: {family} is at its limit until {reset.Until.UtcDateTime.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)} UTC, so it comes last (ADR-152)");
        }

        var listArguments = PiArguments.ListModels(models.Harness, provider);
        var listed = await runner.ListModelsAsync(request.Product.Sandbox, listArguments, cancellationToken);
        if (!PiArguments.Listed(listed, model))
        {
            return Finish(request, record, provider, model, 0, null, StageOutcome.NeedsHuman, null, stage, traceId,
                $"model {model} isn't listed by `pi {string.Join(' ', listArguments)}` in sandbox {request.Product.Sandbox}; fix the provider's model or extensions in models.yml");
        }

        var prompt = PromptBuilder.Build(common, rolePrompt, schemaText, request.Inputs, skills: skills);
        var attempts = 1 + Math.Max(0, budgets.Loops.OutputRetries);
        PiOutput? pi = null;
        string? error = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            var call = new AgentCall(request.Product.Sandbox, PiArguments.For(models.Harness, provider, model, tools, prompt, models.McpToolsOf(role), role.Thinking), timeout, request.WorkingDirectory,
                StartStream(request, record, model, attempt, traceId));
            using var generation = Source.StartActivity("model", ActivityKind.Client);
            generation?.SetTag("langfuse.observation.type", "generation");
            generation?.SetTag("gen_ai.request.model", model);
            generation?.SetTag("gen_ai.prompt", SecretMasker.Mask(prompt));
            generation?.SetTag("attempt", attempt);

            AgentResult result;
            try
            {
                result = await runner.RunAsync(call, cancellationToken);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                // Pi never started (a missing binary, E2BIG): record it, so the tick waits for a human
                // instead of trying every 15 minutes
                generation?.SetStatus(ActivityStatusCode.Error, "start failed");
                return Finish(request, record, provider, model, attempt, pi, StageOutcome.NeedsHuman, null, stage, traceId,
                    $"couldn't start pi: {Tail(SecretMasker.Mask(ex.Message))}");
            }

            if (result.TimedOut)
            {
                record = record.Using(PiOutput.UsageOf(result.Stdout));
                generation?.SetStatus(ActivityStatusCode.Error, "timeout");
                var stopped = Finish(request, record, provider, model, attempt, pi, StageOutcome.NeedsHuman, null, stage, traceId,
                    $"{TimedOutError}{timeout.TotalMinutes} min (budgets.yml timeouts_minutes.{role.Budget})");
                return stopped with { TimedOut = true };
            }

            if (result.ExitCode != 0)
            {
                record = record.Using(PiOutput.UsageOf(result.Stdout));
                generation?.SetStatus(ActivityStatusCode.Error, $"exit {result.ExitCode}");
                return Finish(request, record, provider, model, attempt, pi, StageOutcome.NeedsHuman, null, stage, traceId,
                    $"pi exited {result.ExitCode}: {Tail(SecretMasker.Mask(result.Stderr))}");
            }

            try
            {
                pi = PiOutput.Parse(result.Stdout);
                record = record.Using(pi.Usage);
            }
            catch (FormatException ex)
            {
                return Finish(request, record, provider, model, attempt, pi, StageOutcome.NeedsHuman, null, stage, traceId, ex.Message);
            }

            generation?.SetTag("gen_ai.response.model", pi.Model);
            generation?.SetTag("gen_ai.completion", SecretMasker.Mask(pi.Text));
            generation?.SetTag("gen_ai.usage.input_tokens", pi.InputTokens);   // cached included, as OTel counts it
            generation?.SetTag("gen_ai.usage.cache_read.input_tokens", pi.CacheReadTokens);
            generation?.SetTag("gen_ai.usage.cache_creation.input_tokens", pi.CacheWriteTokens);
            generation?.SetTag("gen_ai.usage.output_tokens", pi.OutputTokens);
            generation?.SetTag("gen_ai.usage.cost", pi.CostUsd);
            if (pi.StopReason is not null)
            {
                generation?.SetTag("gen_ai.response.finish_reasons", new[] { pi.StopReason });
            }

            // the provider failed (pi exits 0 anyway): report its error, don't retry an answer that never came
            if (pi.ProviderFailed)
            {
                var reason = $"pi's provider stopped with {pi.StopReason}: {Tail(SecretMasker.Mask(pi.ErrorMessage ?? "no error message"))}";
                if (Tick.IsThrottledError(reason) && LimitResets.Read(pi.ErrorMessage, _clock.GetUtcNow()) is { } until)
                {
                    record = record.WithReset(provider.Provider, until);
                }

                // ADR-085, ADR-100: its usage limit, and fallbacks in models.yml: the same attempt again on the next one
                // the sandbox lists (one without a login isn't), each tried once
                if (Tick.IsThrottledError(reason) && fallbacks.FirstOrDefault(f => !tried.Contains(f)) is not null)
                {
                    var from = record.FallbackFrom ?? provider.Provider;
                    string? next = null;
                    foreach (var name in fallbacks.Where(f => !tried.Contains(f)))
                    {
                        tried.Add(name);
                        var candidate = models.Providers[name];
                        var candidateModel = $"{candidate.Provider}/{(name == request.Avoid && authorModel is not null ? authorModel : candidate.Model)}";
                        if (PiArguments.Listed(await runner.ListModelsAsync(request.Product.Sandbox, PiArguments.ListModels(models.Harness, candidate), cancellationToken), candidateModel))
                        {
                            next = name;
                            break;
                        }

                        Console.Error.WriteLine($"{request.Role}: the fallback {candidateModel} isn't listed in sandbox {request.Product.Sandbox}; skipped");
                    }

                    if (next is null)
                    {
                        return Finish(request, record, provider, model, attempt, pi, StageOutcome.NeedsHuman, null, stage, traceId,
                            $"{provider.Provider} hit its limit and no fallback in models.yml is listed in sandbox {request.Product.Sandbox}: {reason}");
                    }

                    var hit = provider.Provider;
                    provider = models.Providers[next];
                    model = $"{provider.Provider}/{(next == request.Avoid && authorModel is not null ? authorModel : provider.Model)}";
                    record = record with { FallbackFrom = from, FallbackTo = next, LoadElsewhere = record.Used.Load ?? 0 };
                    generation?.SetTag("fallback_from", from);
                    Console.Error.WriteLine($"{request.Role}: {hit} hit its limit; this run goes on with {model} (ADR-085)");
                    attempt--;
                    continue;
                }

                generation?.SetTag("error.message", reason);
                generation?.SetStatus(ActivityStatusCode.Error, "provider error");
                return Finish(request, record, provider, model, attempt, pi, StageOutcome.NeedsHuman, null, stage, traceId, reason);
            }

            var output = JsonOutput.Extract(pi.Text);
            IReadOnlyList<string> errors = output is null
                ? [pi.StopReason is null or "stop" ? "the answer contains no JSON object" : $"the answer contains no JSON object (stop reason: {pi.StopReason})"]
                : role.Schema is null ? [] : schemas.ValidateAnswer(role.Schema, output);
            if (errors.Count == 0)
            {
                var outcome = AsksAHuman(output!) ? StageOutcome.Escalate : StageOutcome.Done;
                return Finish(request, record, provider, model, attempt, pi, outcome, output, stage, traceId, null);
            }

            error = string.Join("; ", errors.Take(5));
            record = record.Rejected is null ? record with { Rejected = Friction.Detectors.OneLine(SecretMasker.Mask(error), RejectedMax) } : record;
            generation?.SetStatus(ActivityStatusCode.Error, "invalid output");
            prompt += PromptBuilder.RetryNote(PromptBuilder.WithLengths(errors, output), output?.ToJsonString(Indented));
        }

        return Finish(request, record, provider, model, attempts, pi, StageOutcome.NeedsHuman, null, stage, traceId,
            $"no valid output after {attempts} attempts: {error}");
    }

    private StageResult Finish(StageRequest request, RunRecord record, ProviderConfig provider, string model, int attempts, PiOutput? pi,
        StageOutcome outcome, JsonObject? output, Activity? stage, string? traceId, string? error)
    {
        var result = new StageResult(outcome, output, attempts, pi, error, traceId)
        {
            FallbackFrom = record.FallbackFrom,
            FallbackTo = record.FallbackTo,
            OnAuthorModel = record.FallbackTo is { } to && to == request.Avoid && models.Roles[request.Role].AuthorModel.ContainsKey(to),
        };
        stage?.SetTag("langfuse.trace.metadata.outcome", Label(outcome));
        if (outcome == StageOutcome.NeedsHuman)
        {
            stage?.SetStatus(ActivityStatusCode.Error, error);
        }

        events.Append(new StageEvent
        {
            Ts = _clock.GetUtcNow(),
            Repo = request.Product.MainRepo,
            Issue = request.Issue,
            Stage = request.Role,
            Attempt = attempts == 0 ? null : attempts,
            Actor = request.Role,
            Family = provider.Provider,
            FallbackFrom = record.FallbackFrom,
            LimitResets = record.LimitResets,
            Model = model,
            Outcome = Label(outcome),
            TokensIn = record.Used.InputTokens,
            TokensOut = record.Used.OutputTokens,
            CostUsd = record.Used.CostUsd,
            Load = record.Used.Load - record.LoadElsewhere,
            DurationMs = stage is null ? null : (long)(_clock.GetUtcNow().UtcDateTime - stage.StartTimeUtc).TotalMilliseconds,
            TraceId = traceId,
            InjectionSuspected = result.InjectionSuspected,
            Error = error is null ? null : SecretMasker.Mask(error),
            Revision = record.Revision,
            FactorySha = record.FactorySha,
            PiVersion = record.PiVersion,
            Rejected = record.Rejected,
        });
        return result;
    }

    /// <summary>
    /// An output asks a human when it holds an `escalation` (the common path, _common.md) or an
    /// `open_questions` entry that isn't `non_critical`. Questions the model marked non-critical take
    /// its recommended option and the work goes on; the spec shows them as decided (ADR-087).
    /// </summary>
    public static bool AsksAHuman(JsonObject output) =>
        output["escalation"] is JsonObject
        || (output["open_questions"] as JsonArray ?? []).OfType<JsonObject>().Any(q => !IsNonCritical(q));

    /// <summary>A question whose author said Daniel's silence may mean its recommended option (ADR-087).</summary>
    public static bool IsNonCritical(JsonObject question) =>
        question?["non_critical"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    public static string Label(StageOutcome outcome) => outcome switch
    {
        StageOutcome.Done => "done",
        StageOutcome.Escalate => "escalate",
        _ => "needs_human",
    };

    /// <summary>The run's file for `factory watch`; a failure to make it only means no window onto this run.</summary>
    private string? StartStream(StageRequest request, RunRecord record, string model, int attempt, string? traceId)
    {
        try
        {
            return runFiles?.Start(request.Product.Name, request.Issue, request.Role, model, attempt, traceId, record);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The run's Revision (ADR-041); null when it can't be made: a missing record never stops a run.</summary>
    private string? RevisionOf(string role, IReadOnlyList<Skill> skills)
    {
        try
        {
            return Revision.For(paths, role, [.. skills.Select(s => s.Name)]).Hash;
        }
        catch (Exception ex) when (ex is FormatException or IOException or ArgumentException or YamlDotNet.Core.YamlException)
        {
            return null;
        }
    }

    private static string Tail(string text) => text.Length <= 500 ? text.Trim() : text[^500..].Trim();
}
