using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Factory.Core.Stages;

/// <summary>
/// A stage's validated output as Markdown for a GitHub issue. Knows the factory's own schemas
/// (plan, spec, critique, review, escalation); anything else is shown as JSON. Model text is masked for secrets.
/// </summary>
public static class OutputMarkdown
{
    public static string Render(string role, JsonObject output, string? traceId)
    {
        if (output["standards_findings"] is JsonArray)
        {
            return Review(role, output, traceId);
        }

        var sb = new StringBuilder();
        if (output["verdict"] is JsonValue && output["findings"] is JsonArray findings)
        {
            Critique(sb, findings, output);
        }
        else if (output["escalation"] is JsonObject escalation)
        {
            Brief(sb, output);
            Escalation(sb, escalation);
        }
        else if (output["milestones"] is JsonArray milestones)
        {
            Plan(sb, milestones, output);
        }
        else if (output["acceptance_criteria"] is JsonArray criteria)
        {
            Spec(sb, criteria, output);
        }
        else if (output["decision"] is JsonValue decision)
        {
            Triage(sb, decision.ToString(), output);
        }
        else
        {
            sb.AppendLine("```json").AppendLine(output.ToJsonString(new() { WriteIndented = true })).AppendLine("```");
        }

        if (output["injection_suspected"]?.GetValue<bool>() == true)
        {
            sb.AppendLine().AppendLine("> ⚠️ The model reported text in its input that tried to instruct it (`injection_suspected`).");
        }

        Footer(sb, role, traceId);
        return SecretMasker.Mask(sb.ToString());
    }

    /// <summary>Triage's decision on a proposal (ADR-073): accepted with its type and risk, or a duplicate of which issue.</summary>
    private static void Triage(StringBuilder sb, string decision, JsonObject output)
    {
        var duplicateOf = output["duplicate_of"] is JsonValue n && n.TryGetValue<int>(out var number) ? number : (int?)null;
        sb.AppendLine(decision switch
        {
            "accept" => "## Triage: accepted",
            "duplicate" => duplicateOf is { } of ? $"## Triage: duplicate of #{of.ToString(CultureInfo.InvariantCulture)}" : "## Triage: duplicate",
            _ => $"## Triage: {decision}",
        }).AppendLine();
        if (output["reason"]?.ToString() is { Length: > 0 } reason)
        {
            sb.AppendLine(reason).AppendLine();
        }

        if (output["proposed_type"]?.ToString() is { Length: > 0 } type)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"**Type:** {type}");
        }

        if (output["proposed_risk"]?.ToString() is { Length: > 0 } risk)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"**Proposed risk:** {risk}");
        }
    }

    private static void Footer(StringBuilder sb, string role, string? traceId) =>
        sb.AppendLine().Append(FooterStart(role))
            .Append(traceId is null ? "" : $", trace `{traceId}`").AppendLine(".</sub>");

    /// <summary>The start of the footer line a factory stage's comment carries; <see cref="DeveloperThread"/> finds comments by it.</summary>
    public static string FooterStart(string role) => $"<sub>Written by the factory's `{role}` stage";

    /// <summary>
    /// A review (review.schema.json, ADR-030): its verdict as the first line (`## Review: …`, which the
    /// developer's next round looks for), the commit it read, the summary, each acceptance criterion
    /// with its evidence, and the two axes' findings, worst first.
    /// </summary>
    public static string Review(string role, JsonObject output, string? traceId, PullRequestSnapshot? pr = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"## Review: {VerdictText(S(output, "verdict"))}").AppendLine();
        Brief(sb, output);
        Card(sb, ReviewCard.Of(output));
        if (pr is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Reviewed {pr.Url} at `{pr.HeadSha}`.").AppendLine();
        }

        sb.AppendLine(S(output, "summary").Trim()).AppendLine();
        var checks = (output["acceptance_check"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (checks.Count > 0)
        {
            sb.AppendLine("### Acceptance criteria").AppendLine().AppendLine("| Criterion | Status | Evidence |").AppendLine("| --- | --- | --- |");
            foreach (var c in checks)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"| {Cell(S(c, "id"))} | {Cell(S(c, "status"))} | {Cell(S(c, "evidence"))} |");
            }

            sb.AppendLine();
        }

        Findings(sb, "Spec", output["spec_findings"] as JsonArray);
        Findings(sb, "Standards", output["standards_findings"] as JsonArray);
        if (output["risk_raise"] is JsonValue)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"**Risk raised to:** {S(output, "risk_raise")}").AppendLine();
        }

        if (output["escalation"] is JsonObject escalation)
        {
            sb.AppendLine("Answer with `/answer <text>` (or `/pick <n>`).").AppendLine();
            Escalation(sb, escalation);
            sb.AppendLine();
        }

        var proposals = (output["proposals"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (proposals.Count > 0)
        {
            sb.AppendLine("### Proposals (not part of this PR)").AppendLine();
            foreach (var p in proposals)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- **{S(p, "title")}**: {S(p, "why")} ({S(p, "scope_note")})");
            }

            sb.AppendLine();
        }

        if (output["injection_suspected"]?.GetValue<bool>() == true)
        {
            sb.AppendLine("> ⚠️ The model reported text in its input that tried to instruct it (`injection_suspected`).");
        }

        Footer(sb, role, traceId);
        return SecretMasker.Mask(sb.ToString());
    }

    private static readonly string[] ReviewSeverities = ["blocker", "major", "minor", "nit"];

    private static void Findings(StringBuilder sb, string axis, JsonArray? findings)
    {
        var all = (findings ?? []).OfType<JsonObject>()
            .OrderBy(f => Array.IndexOf(ReviewSeverities, S(f, "severity")) is var i and >= 0 ? i : ReviewSeverities.Length)
            .ToList();
        sb.AppendLine(CultureInfo.InvariantCulture, $"### {axis}").AppendLine();
        if (all.Count == 0)
        {
            sb.AppendLine("No findings.").AppendLine();
            return;
        }

        sb.AppendLine("| Severity | Where | Finding | Suggestion |").AppendLine("| --- | --- | --- | --- |");
        foreach (var f in all)
        {
            var file = S(f, "file").Replace("`", "", StringComparison.Ordinal);
            var where = file.Length == 0 ? "" : f["line"] is JsonValue line && line.TryGetValue<int>(out var n) ? $"`{file}:{n.ToString(CultureInfo.InvariantCulture)}`" : $"`{file}`";
            sb.AppendLine(CultureInfo.InvariantCulture, $"| {Cell(S(f, "severity"))} | {Cell(where)} | {Cell(S(f, "issue"))} | {Cell(S(f, "suggestion"))} |");
        }

        sb.AppendLine();
    }

    private static string VerdictText(string verdict) => verdict switch
    {
        "approve" => "approved",
        "changes" => "changes requested",
        "escalate" => "a human decides",
        var other => other,
    };

    private static void Plan(StringBuilder sb, JsonArray milestones, JsonObject output)
    {
        foreach (var m in milestones.OfType<JsonObject>())
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"## {S(m, "key")}: {S(m, "title")}").AppendLine();
            sb.AppendLine(S(m, "goal")).AppendLine();
            sb.AppendLine("| Ticket | Title | Type | Size | Depends on |").AppendLine("| --- | --- | --- | --- | --- |");
            foreach (var t in (m["tickets"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var deps = string.Join(", ", (t["depends_on"] as JsonArray ?? []).Select(d => d?.ToString())
                    .Concat((t["waits_for"] as JsonArray ?? []).Select(w => "#" + w)));
                sb.AppendLine(CultureInfo.InvariantCulture, $"| {S(t, "key")} | {Cell(S(t, "title"))} | {S(t, "type")} | {S(t, "size")} | {deps} |");
            }

            sb.AppendLine();
            foreach (var t in (m["tickets"] as JsonArray ?? []).OfType<JsonObject>())
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"### {S(t, "key")}: {S(t, "title")}").AppendLine();
                sb.AppendLine(S(t, "summary")).AppendLine();
                sb.AppendLine(CultureInfo.InvariantCulture, $"**Acceptance:** {S(t, "acceptance_hint")}").AppendLine();
            }
        }

        List(sb, "Assumptions", output["assumptions"] as JsonArray);
        List(sb, "Out of scope", output["out_of_scope"] as JsonArray);
    }

    /// <summary>A refined spec (refined-spec.schema.json): what the developer builds and the critic checks.</summary>
    private static void Spec(StringBuilder sb, JsonArray criteria, JsonObject output)
    {
        sb.AppendLine("## Spec").AppendLine();
        sb.AppendLine("### Problem").AppendLine().AppendLine(S(output, "problem")).AppendLine();
        List(sb, "Assumptions", output["assumptions"] as JsonArray, level: "###");
        sb.AppendLine("### Acceptance criteria").AppendLine();
        foreach (var ac in criteria.OfType<JsonObject>())
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"- **{S(ac, "id")}** Given {S(ac, "given")}, when {S(ac, "when")}, then {S(ac, "then")}");
        }

        sb.AppendLine().AppendLine("### Test plan").AppendLine();
        sb.AppendLine("| Covers | Kind | Test |").AppendLine("| --- | --- | --- |");
        foreach (var t in (output["test_plan"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var covers = string.Join(", ", (t["covers"] as JsonArray ?? []).Select(c => c?.ToString()));
            sb.AppendLine(CultureInfo.InvariantCulture, $"| {Cell(covers)} | {S(t, "kind")} | {Cell(S(t, "description"))} |");
        }

        sb.AppendLine();
        List(sb, "Affected areas", output["affected_areas"] as JsonArray, level: "###");
        List(sb, "Non-goals", output["non_goals"] as JsonArray, level: "###");
        sb.AppendLine(CultureInfo.InvariantCulture, $"**Proposed risk:** {S(output, "proposed_risk")}").AppendLine();
        if (output["touches_ui"]?.GetValue<bool>() == true)
        {
            sb.AppendLine("**Touches the UI:** yes, so the UX designer drafts the screens for approval before development (`area:ui`, ADR-063).").AppendLine();
        }


        var questions = (output["open_questions"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (questions.Count > 0 && questions.All(StageRunner.IsNonCritical))
        {
            // ADR-087: nothing here needed Daniel, so the recommended options were taken and the work went on
            sb.AppendLine("### Decided without you").AppendLine();
            sb.AppendLine("These choices didn't need to stop the work, so the factory took the recommended option. To change one, say so in a comment before development starts.").AppendLine();
            foreach (var q in questions)
            {
                var options = (q["options"] as JsonArray ?? []).Select(o => o?.ToString() ?? "").ToList();
                var pick = q["recommended"] is JsonValue rv && rv.TryGetValue<int>(out var n) && n >= 1 && n <= options.Count ? options[n - 1] : "the recommended option";
                sb.AppendLine(CultureInfo.InvariantCulture, $"- **{S(q, "question")}** Taken: {pick}. {S(q, "why_it_matters")}");
            }

            sb.AppendLine();
        }
        else if (questions.Count > 0)
        {
            sb.AppendLine("### Open questions").AppendLine();
            Brief(sb, output);
            sb.AppendLine("Answer with `/answer <text>` (or `/pick <n>` when there is one question).").AppendLine();
            foreach (var q in questions)
            {
                Escalation(sb, q);
                sb.AppendLine();
            }
        }

        var proposals = (output["proposals"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (proposals.Count > 0)
        {
            sb.AppendLine("### Proposals (not part of this ticket)").AppendLine();
            foreach (var p in proposals)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- **{S(p, "title")}**: {S(p, "why")} ({S(p, "scope_note")})");
            }

            sb.AppendLine();
        }
    }

    private static readonly string[] Severities = ["blocker", "major", "minor"];

    /// <summary>A critic's verdict (critique.schema.json): its findings, worst first, and the one question when it escalates.</summary>
    private static void Critique(StringBuilder sb, JsonArray findings, JsonObject output)
    {
        sb.AppendLine(CultureInfo.InvariantCulture, $"## Critique: {VerdictText(S(output, "verdict"))}").AppendLine();
        Brief(sb, output);
        var all = findings.OfType<JsonObject>()
            .OrderBy(f => Array.IndexOf(Severities, S(f, "severity")) is var i and >= 0 ? i : Severities.Length)
            .ToList();
        if (all.Count == 0)
        {
            sb.AppendLine("No findings.").AppendLine();
        }
        else
        {
            sb.AppendLine("| Severity | Finding | Suggestion |").AppendLine("| --- | --- | --- |");
            foreach (var f in all)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"| {Cell(S(f, "severity"))} | {Cell(S(f, "issue"))} | {Cell(S(f, "suggestion"))} |");
            }

            sb.AppendLine();
        }

        if (output["risk_raise"] is JsonValue)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"**Risk raised to:** {S(output, "risk_raise")}").AppendLine();
        }

        if (output["escalation"] is JsonObject escalation)
        {
            sb.AppendLine("Answer with `/answer <text>` (or `/pick <n>`).").AppendLine();
            Escalation(sb, escalation);
        }
    }

    /// <summary>The output's <c>brief</c> (ADR-052), on one line under the heading: the crux before the tables.</summary>
    private static void Brief(StringBuilder sb, JsonObject output)
    {
        if (S(output, "brief").Trim() is { Length: > 0 } brief)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"> **In short:** {brief.ReplaceLineEndings(" ")}").AppendLine();
        }
    }

    /// <summary>The decision card (ADR-141): the same words the panel shows, without the empty parts.</summary>
    private static void Card(StringBuilder sb, ReviewCard? card)
    {
        if (card is null)
        {
            return;
        }

        void Line(string label, string? text)
        {
            if (text is not null)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- **{label}:** {text}");
            }
        }

        void Lines(string label, IReadOnlyList<string> items) => Line(label, items.Count == 0 ? null : string.Join(" / ", items));

        sb.AppendLine("### To decide").AppendLine();
        Line("Recommendation", $"{card.Recommendation}. {card.Why}");
        Line("What changes", card.Change);
        Lines("Not in the spec", card.Departures);
        Lines("Watch out", card.Dangers);
        Lines("Doesn't work yet", card.NotWorkingYet);
        Line("Before", card.Before);
        Line("After", card.After);
        Line("Undo", card.Undo);
        sb.AppendLine();
    }

    private static void Escalation(StringBuilder sb, JsonObject e)
    {
        sb.AppendLine(CultureInfo.InvariantCulture, $"## Question: {S(e, "question")}").AppendLine();
        var recommended = e["recommended"]?.GetValue<int>() ?? 0;
        var i = 1;
        foreach (var option in (e["options"] as JsonArray ?? []))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{i}. {option}{(i == recommended ? " **(recommended)**" : "")}");
            i++;
        }

        sb.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"**Why it matters:** {S(e, "why_it_matters")}");
    }

    private static void List(StringBuilder sb, string title, JsonArray? items, string level = "##")
    {
        if (items is null || items.Count == 0)
        {
            return;
        }

        sb.AppendLine(CultureInfo.InvariantCulture, $"{level} {title}").AppendLine();
        foreach (var item in items)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"- {item}");
        }

        sb.AppendLine();
    }

    private static string S(JsonObject o, string name) => o[name]?.ToString() ?? "";

    private static string Cell(string text) => text.Replace('|', '/').Replace('\n', ' ');
}
