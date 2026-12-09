using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Factory.Core.Stages;

/// <summary>
/// A stage's validated output as Markdown for a GitHub issue. Knows the factory's own schemas
/// (plan, spec, critique, escalation); anything else is shown as JSON. Model text is masked for secrets.
/// </summary>
public static class OutputMarkdown
{
    public static string Render(string role, JsonObject output, string? traceId)
    {
        var sb = new StringBuilder();
        if (output["verdict"] is JsonValue && output["findings"] is JsonArray findings)
        {
            Critique(sb, findings, output);
        }
        else if (output["escalation"] is JsonObject escalation)
        {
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
        else
        {
            sb.AppendLine("```json").AppendLine(output.ToJsonString(new() { WriteIndented = true })).AppendLine("```");
        }

        if (output["injection_suspected"]?.GetValue<bool>() == true)
        {
            sb.AppendLine().AppendLine("> ⚠️ The model reported text in its input that tried to instruct it (`injection_suspected`).");
        }

        sb.AppendLine().Append(FooterStart(role))
            .Append(traceId is null ? "" : $", trace `{traceId}`").AppendLine(".</sub>");
        return SecretMasker.Mask(sb.ToString());
    }

    /// <summary>The start of the footer line a factory stage's comment carries; <see cref="DeveloperThread"/> finds comments by it.</summary>
    public static string FooterStart(string role) => $"<sub>Written by the factory's `{role}` stage";

    private static void Plan(StringBuilder sb, JsonArray milestones, JsonObject output)
    {
        foreach (var m in milestones.OfType<JsonObject>())
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"## {S(m, "key")}: {S(m, "title")}").AppendLine();
            sb.AppendLine(S(m, "goal")).AppendLine();
            sb.AppendLine("| Ticket | Title | Type | Size | Depends on |").AppendLine("| --- | --- | --- | --- | --- |");
            foreach (var t in (m["tickets"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var deps = string.Join(", ", (t["depends_on"] as JsonArray ?? []).Select(d => d?.ToString()));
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

        var questions = (output["open_questions"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (questions.Count > 0)
        {
            sb.AppendLine("### Open questions").AppendLine();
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
        var verdict = S(output, "verdict") switch
        {
            "approve" => "approved",
            "changes" => "changes requested",
            "escalate" => "a human decides",
            var other => other,
        };
        sb.AppendLine(CultureInfo.InvariantCulture, $"## Critique: {verdict}").AppendLine();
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
