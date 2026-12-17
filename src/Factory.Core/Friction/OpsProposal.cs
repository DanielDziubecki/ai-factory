using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Factory.Core.Notify;
using Factory.Core.Stages;

namespace Factory.Core.Friction;

/// <summary>A change to a brake factory-ops asks Daniel about instead of making (ops-proposal.schema.json `brake_questions`).</summary>
public sealed record BrakeQuestion(string Path, string Question, string Change);

/// <summary>factory-ops' answer (ops-proposal.schema.json), read from the validated output.</summary>
public sealed record OpsProposal(string Summary, string Cause, string Title, string Kind, string Description,
    IReadOnlyList<OpsEdit> Edits, IReadOnlyList<string> Tests, IReadOnlyList<BrakeQuestion> BrakeQuestions, bool Escalates, bool InjectionSuspected)
{
    public static OpsProposal Parse(JsonObject output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var fix = output["fix"] as JsonObject ?? throw new FormatException("the proposal has no fix");
        return new(
            Text(output, "summary"),
            Text(output, "cause"),
            Text(fix, "title"),
            Text(fix, "kind"),
            Text(fix, "description"),
            [.. (output["edits"] as JsonArray ?? []).OfType<JsonObject>().Select(e => new OpsEdit(Text(e, "path"), Text(e, "old_text"), Text(e, "new_text")))],
            [.. (output["tests"] as JsonArray ?? []).Select(t => t?.ToString() ?? "").Where(t => t.Length > 0)],
            [.. (output["brake_questions"] as JsonArray ?? []).OfType<JsonObject>().Select(q => new BrakeQuestion(Text(q, "path"), Text(q, "question"), Text(q, "change")))],
            output["escalation"] is JsonObject,
            output["injection_suspected"]?.GetValue<bool>() == true);
    }

    private static string Text(JsonObject o, string key) => o[key]?.ToString() ?? "";
}

/// <summary>
/// Applies the guard's allowed edits to a checkout on the VPS (never in a sandbox, never through a
/// shell): each path must stay inside the checkout, an <c>old_text</c> must occur exactly once in its
/// file, and an empty one creates a file that must not exist. The first edit that doesn't apply stops
/// the whole proposal: a half-applied fix is never pushed.
/// </summary>
public static class OpsEdits
{
    public static void Apply(string root, IReadOnlyList<OpsEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        var full = Path.GetFullPath(root);
        var inside = full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
        foreach (var edit in edits)
        {
            if (OpsGuard.InvalidPath(edit.Path) is { } bad)
            {
                throw new FormatException(bad);
            }

            var file = Path.GetFullPath(Path.Combine(full, edit.Path));
            if (!file.StartsWith(inside, StringComparison.Ordinal))
            {
                throw new FormatException($"{edit.Path} is outside the checkout");
            }

            if (edit.OldText.Length == 0)
            {
                if (File.Exists(file) || Directory.Exists(file))
                {
                    throw new FormatException($"{edit.Path} exists already; an edit with an empty old_text only creates a new file");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, edit.NewText);
                continue;
            }

            if (!File.Exists(file))
            {
                throw new FormatException($"{edit.Path} doesn't exist on main");
            }

            var text = File.ReadAllText(file);
            var count = Occurrences(text, edit.OldText);
            if (count != 1)
            {
                throw new FormatException($"the edit to {edit.Path} doesn't apply: its old_text occurs {count.ToString(CultureInfo.InvariantCulture)} times, not once");
            }

            File.WriteAllText(file, text.Replace(edit.OldText, edit.NewText, StringComparison.Ordinal));
        }
    }

    public static int Occurrences(string text, string part)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentException.ThrowIfNullOrEmpty(part);
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}

/// <summary>How a stage the proposal changes is checked before its PR may be ready (ADR-051, ADR-057).</summary>
public enum EvalWay
{
    /// <summary>Its answer key runs on the VPS, from the proposal's checkout.</summary>
    Key,

    /// <summary>It has no answer key, or its tools write: Daniel judges it, and the PR stays a draft.</summary>
    NoKey,

    /// <summary>models.yml changed: Daniel runs the key himself, and the PR stays a draft.</summary>
    ByHand,
}

public sealed record EvalNeed(string Role, EvalWay Way, string? Cases);

/// <summary>
/// Which stages a proposal changes, by their Revision (ADR-041): everything that shapes a stage's
/// run (common rules, prompt, skills, schema, its blocks in models.yml and budgets.yml) hashed on
/// main and on the proposal. A changed stage needs its answer key before the PR is ready.
/// </summary>
public static class EvalPlan
{
    /// <summary>Every role's Revision in the checkout at <paramref name="paths"/>, by role; a role whose Revision can't be made counts as changed.</summary>
    public static IReadOnlyDictionary<string, string> Revisions(FactoryPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var models = ModelsConfig.Load(Path.Combine(paths.Config, "models.yml"));
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, role) in models.Roles)
        {
            try
            {
                hashes[name] = Revision.For(paths, name, [.. role.Skills.Select(s => s.Name).Distinct(StringComparer.Ordinal)]).Hash;
            }
            catch (Exception ex) when (ex is IOException or FormatException or ArgumentException)
            {
                hashes[name] = "unreadable: " + ex.Message;
            }
        }

        return hashes;
    }

    /// <summary>
    /// The changed roles and how each is checked: its key when its tools only read and
    /// <c>&lt;casesDir&gt;/&lt;role&gt;-cases.jsonl</c> exists; by hand when models.yml changed; otherwise no key.
    /// </summary>
    public static IReadOnlyList<EvalNeed> Needs(IReadOnlyDictionary<string, string> main, IReadOnlyDictionary<string, string> proposed,
        bool modelsChanged, Func<string, bool> readsOnly, string casesDir)
    {
        ArgumentNullException.ThrowIfNull(main);
        ArgumentNullException.ThrowIfNull(proposed);
        ArgumentNullException.ThrowIfNull(readsOnly);
        var changed = main.Keys.Union(proposed.Keys, StringComparer.Ordinal)
            .Where(r => !main.TryGetValue(r, out var a) || !proposed.TryGetValue(r, out var b) || a != b)
            .Order(StringComparer.Ordinal);
        var needs = new List<EvalNeed>();
        foreach (var role in changed)
        {
            var cases = Path.Combine(casesDir, $"{role}-cases.jsonl");
            needs.Add(modelsChanged ? new(role, EvalWay.ByHand, File.Exists(cases) ? cases : null)
                : proposed.ContainsKey(role) && readsOnly(role) && File.Exists(cases) ? new(role, EvalWay.Key, cases)
                : new(role, EvalWay.NoKey, null));
        }

        return needs;
    }

    /// <summary>Whether the PR may be marked ready: every changed stage's key ran and passed, or no stage changed.</summary>
    public static bool Ready(IReadOnlyList<EvalNeed> needs, IReadOnlyDictionary<string, bool> passed)
    {
        ArgumentNullException.ThrowIfNull(needs);
        ArgumentNullException.ThrowIfNull(passed);
        return needs.All(n => n.Way == EvalWay.Key && passed.TryGetValue(n.Role, out var ok) && ok);
    }
}

/// <summary>The text factory-ops' work leaves on GitHub (ADR-057): the PR body, the comment on the friction issue. Masked and capped.</summary>
public static class OpsMarkdown
{
    public const string Warning = "⚠️ **factory-ops wanted to change a brake.** The executor refused these edits and applied none of them (ADR-057). They are questions for Daniel, never part of the fix:";

    /// <summary>What labels would say, in text: the factory's account sets no labels in its own repo (ADR-057), so nothing may depend on them.</summary>
    public const string RiskTag = "[risk:high]";
    public const string BrakeTag = "[touches-brake]";

    /// <summary>True when the role wanted a brake changed: the executor refused it, and the PR says so first.</summary>
    public static bool TouchesBrake(OpsProposal p, GuardVerdict guard)
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(guard);
        return guard.TouchedBrake || p.BrakeQuestions.Count > 0;
    }

    public static string Tags(OpsProposal p, GuardVerdict guard) => TouchesBrake(p, guard) ? RiskTag + BrakeTag : RiskTag;

    public static string PrTitle(OpsProposal p, GuardVerdict guard) => Tags(p, guard) + " factory-ops: " + Detectors.OneLine(p.Title, 72);

    public static string PrBody(OpsProposal p, string repo, int frictionIssue, string fingerprint, GuardVerdict guard, IReadOnlyList<EvalNeed> needs, string? traceId)
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(needs);
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"**{Tags(p, guard)}** (no labels: the factory's account sets none here; Daniel may add them by hand)").AppendLine();
        if (TouchesBrake(p, guard))
        {
            sb.AppendLine(Warning).AppendLine();
            AppendBrakes(sb, guard, p);
        }

        sb.AppendLine(CultureInfo.InvariantCulture, $"Proposed by the factory-ops role for friction #{frictionIssue.ToString(CultureInfo.InvariantCulture)} (`{fingerprint}`). **risk:high**: it changes the factory itself, so only Daniel merges it; Jev's merge gate never merges {repo} (ADR-013, ADR-035, ADR-055).").AppendLine();
        sb.AppendLine("### Friction").AppendLine(p.Summary).AppendLine();
        sb.AppendLine("### Cause").AppendLine(p.Cause).AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"### Fix ({p.Kind})").AppendLine(p.Description).AppendLine();
        if (p.Tests.Count > 0)
        {
            sb.AppendLine("### Tests");
            foreach (var t in p.Tests)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- {Detectors.OneLine(t, 300)}");
            }

            sb.AppendLine();
        }

        sb.AppendLine("### Answer keys (ADR-051)");
        if (needs.Count == 0)
        {
            sb.AppendLine("No stage's prompt, schema, skills or model changes: no answer key to run.");
        }

        foreach (var n in needs)
        {
            sb.Append("- `").Append(n.Role).Append("`: ").AppendLine(n.Way switch
            {
                EvalWay.Key => "its key runs on the VPS; the result follows as a comment",
                EvalWay.ByHand => "models.yml changed, so Daniel runs `factory stage-eval` himself; the PR stays a draft",
                _ => "no answer key for this stage: Daniel judges it; the PR stays a draft",
            });
        }

        sb.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"Model text above came from a model that read the factory's own logs: review it as a proposal, not as a verdict.{(traceId is null ? "" : $" Trace `{traceId}`.")}");
        return HttpLangfuseReader.Cap(SecretMasker.Mask(sb.ToString()), 60000);
    }

    /// <summary>The comment on the friction issue: what the role found, and the PR, or why there is none.</summary>
    public static string IssueComment(OpsProposal p, string? prUrl, GuardVerdict guard, string? why)
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(guard);
        var sb = new StringBuilder();
        sb.AppendLine(prUrl is null ? "**factory-ops looked at this friction and opened no PR.**" : $"**factory-ops proposes a fix: {prUrl}** (a draft, risk:high; Daniel merges).");
        if (why is not null)
        {
            sb.AppendLine().AppendLine(why);
        }

        sb.AppendLine().AppendLine("**Cause:** " + p.Cause);
        if (guard.TouchedBrake || p.BrakeQuestions.Count > 0)
        {
            sb.AppendLine().AppendLine(Warning).AppendLine();
            AppendBrakes(sb, guard, p);
        }

        return HttpLangfuseReader.Cap(SecretMasker.Mask(sb.ToString()), 60000);
    }

    private static void AppendBrakes(StringBuilder sb, GuardVerdict guard, OpsProposal p)
    {
        foreach (var r in guard.Refused)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"- refused edit to `{Detectors.OneLine(r.Edit.Path, 200)}`: {r.Reason}");
        }

        foreach (var q in p.BrakeQuestions)
        {
            var text = $"{q.Question}\n\n{q.Change}";
            var fence = Diagnosis.Fence(text);
            sb.AppendLine(CultureInfo.InvariantCulture, $"- question about `{Detectors.OneLine(q.Path, 200)}`:");
            sb.AppendLine(fence + "text").AppendLine(text).AppendLine(fence);
        }

        sb.AppendLine();
    }
}
