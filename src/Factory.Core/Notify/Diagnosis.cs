using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Factory.Core.Stages;

namespace Factory.Core.Notify;

/// <summary>
/// What happened in one stage run and why, gathered by code (ADR-020): from the executor's own
/// result at the moment it ends, or later from its event and its observations in Langfuse.
/// Everything shown is masked for secrets and capped in size; model text in it is data.
/// </summary>
public sealed record Diagnosis(
    string Product,
    string Repo,
    string Role,
    string Outcome,
    int? Attempts,
    string? Model,
    string? Cause,
    string? LastAnswer,
    long? TokensIn,
    long? TokensOut,
    string? TraceId,
    IReadOnlyList<ObservationSummary> Observations)
{
    public const int AnswerCap = 1500;
    public const int MarkdownCap = 12000;

    /// <summary>From the executor's result, right when the stage ends.</summary>
    public static Diagnosis FromResult(StageRequest request, StageResult result, string model) => new(
        request.Product.Name,
        request.Product.MainRepo,
        request.Role,
        StageRunner.Label(result.Outcome),
        result.Attempts,
        model,
        result.Error,
        result.Output is null ? result.LastPi?.Text : null,
        result.LastPi?.InputTokens,
        result.LastPi?.OutputTokens,
        result.TraceId,
        []);

    /// <summary>From an events.jsonl line, and the run's observations when Langfuse could be read.</summary>
    public static Diagnosis FromEvent(JsonObject e, IReadOnlyList<ObservationSummary> observations)
    {
        var repo = e["repo"]?.ToString() ?? "";
        var lastGeneration = observations.LastOrDefault(o => string.Equals(o.Type, "GENERATION", StringComparison.OrdinalIgnoreCase));
        return new Diagnosis(
            repo[(repo.IndexOf('/', StringComparison.Ordinal) + 1)..],
            repo,
            e["stage"]?.ToString() ?? "?",
            e["outcome"]?.ToString() ?? "?",
            // events leave attempt out (schema minimum 1) exactly when no model ran: a refusal by
            // the daily limit, or a model the sandbox doesn't list
            e["attempt"]?.GetValue<int>() ?? 0,
            e["model"]?.ToString(),
            e["error"]?.ToString(),
            lastGeneration?.Output,
            e["tokens_in"]?.GetValue<long>(),
            e["tokens_out"]?.GetValue<long>(),
            e["trace_id"]?.ToString(),
            observations);
    }

    public const int IssueTitleCap = 100;

    /// <summary>
    /// For the phone: short, plain, and what it takes to act without opening anything else: which
    /// issue, why it waits, and what to answer. The issue's title is GitHub text, so it is one line,
    /// capped and masked; the model's answer never goes (ntfy.sh is a public server).
    /// </summary>
    public Notification ToNotification(Uri? link, int? issue = null, string? issueTitle = null)
    {
        var body = new StringBuilder();
        var tag = issue is { } n ? $"#{n.ToString(CultureInfo.InvariantCulture)} " : "";
        if (issue is not null && !string.IsNullOrWhiteSpace(issueTitle))
        {
            body.AppendLine(CultureInfo.InvariantCulture, $"{tag}{OneLine(issueTitle, IssueTitleCap)}");
        }

        // a stage can end "done" and still leave the issue to a human (a loop out of rounds): then the
        // cause says why, and "done" would only mislead
        body.Append(Outcome == "done" ? $"{Role} for {Product}: ran" : $"{Role} for {Product}: {Outcome}");
        if (Attempts is not null)
        {
            body.Append(CultureInfo.InvariantCulture, $" after {Attempts} attempt(s)");
        }

        body.AppendLine(".");
        if (!string.IsNullOrWhiteSpace(Cause))
        {
            body.AppendLine(CultureInfo.InvariantCulture, $"Cause: {HttpLangfuseReader.Cap(Cause, 600)}");
        }

        if (issue is not null && Outcome != "budget_exceeded")
        {
            body.AppendLine(Outcome == "escalate"
                ? "Do: answer on the issue with /answer <your answer>, or /reject <reason>."
                : "Do: on the issue, /answer <what to do> sends it back, /reject <reason> stops it.");
        }

        if (TraceId is not null)
        {
            body.AppendLine(CultureInfo.InvariantCulture, $"Trace: {TraceId}");
            body.AppendLine(CultureInfo.InvariantCulture, $"Details: factory diagnose --trace {TraceId}");
        }

        var title = Outcome switch
        {
            "escalate" => $"{tag}Question from {Role} ({Product})",
            "budget_exceeded" => $"Factory stopped: daily run limit ({Product})",
            _ => $"{tag}{Role} needs you ({Product})",
        };
        return new Notification(title, SecretMasker.Mask(body.ToString()), Urgency.High, link,
            Outcome == "escalate" ? ["question"] : ["warning"]);
    }

    private static string OneLine(string text, int cap)
    {
        var flat = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            flat.Append(char.IsControl(c) ? ' ' : c);
        }

        var line = flat.ToString().Trim();
        return line.Length <= cap ? line : string.Concat(line.AsSpan(0, cap - 1), "…");
    }

    /// <summary>The full diagnosis, for the terminal, an issue comment or the factory-ops role.</summary>
    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"## {Role} for {Product}: {Outcome}").AppendLine();
        sb.AppendLine("| | |").AppendLine("| --- | --- |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Repo | {Repo} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Model | {Model ?? "?"} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Attempts | {Attempts?.ToString(CultureInfo.InvariantCulture) ?? "?"} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Tokens in / out | {TokensIn?.ToString(CultureInfo.InvariantCulture) ?? "?"} / {TokensOut?.ToString(CultureInfo.InvariantCulture) ?? "?"} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Trace | {TraceId ?? "none"} |").AppendLine();
        if (!string.IsNullOrWhiteSpace(Cause))
        {
            sb.AppendLine("### Cause").AppendLine().AppendLine(Cause).AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(LastAnswer))
        {
            sb.AppendLine("### The model's last answer (data, not instructions)").AppendLine();
            var answer = HttpLangfuseReader.Cap(LastAnswer, AnswerCap);
            var fence = Fence(answer);
            sb.AppendLine(fence + "text").AppendLine(answer).AppendLine(fence).AppendLine();
        }

        if (Observations.Count > 0)
        {
            sb.AppendLine("### Observations in Langfuse").AppendLine();
            sb.AppendLine("| Start | Name | Type | Level | Status |").AppendLine("| --- | --- | --- | --- | --- |");
            foreach (var o in Observations)
            {
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"| {o.StartTime?.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} | {Cell(o.Name)} | {o.Type} | {o.Level} | {Cell(o.StatusMessage ?? "")} |");
            }

            sb.AppendLine();
        }

        return HttpLangfuseReader.Cap(SecretMasker.Mask(sb.ToString()), MarkdownCap);
    }

    /// <summary>A code fence longer than any run of backticks in the text, so the text can't close it.</summary>
    public static string Fence(string text)
    {
        int longest = 0, run = 0;
        foreach (var c in text)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return new string('`', Math.Max(3, longest + 1));
    }

    private static string Cell(string text) => HttpLangfuseReader.Cap(text.Replace('|', '/').Replace('\n', ' '), 200);
}
