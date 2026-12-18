using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Core.GitHub;
using Factory.Core.Stages;

namespace Factory.Core.Plans;

/// <summary>A step of an approval that failed; what was created before it stays recorded.</summary>
public sealed class PlanApprovalException(string message, int created, int total) : InvalidOperationException(message)
{
    public int Created { get; } = created;
    public int Total { get; } = total;
}

/// <summary>
/// Turns an approved plan into GitHub objects, as the factory (ADR-022): each milestone, then each
/// ticket as an issue with `status:planned`, `source:plan` and its `type:*` label, in the plan's
/// order. Every created object is recorded at once, so an approval that stops halfway continues
/// where it stopped and never creates a ticket twice. Titles and bodies come from the record and
/// reach `gh` as single arguments or stdin, never through a shell.
/// </summary>
public sealed partial class PlanApproval(IGh gh, PlanStore store)
{
    public async Task ApplyAsync(PlanRecord record, ApprovablePlan plan, CancellationToken cancellationToken)
    {
        var total = plan.TicketCount;
        foreach (var milestone in plan.Milestones)
        {
            if (!record.Milestones.ContainsKey(milestone.Key))
            {
                record.Milestones[milestone.Key] = await MilestoneAsync(record.Repo, milestone, record.Tickets.Count, total, cancellationToken);
                store.Save(record);
            }

            foreach (var ticket in milestone.Tickets)
            {
                if (record.Tickets.ContainsKey(ticket.Key))
                {
                    continue;
                }

                var body = SecretMasker.Mask(Body(record, milestone, ticket));
                var created = await gh.RunAsync(record.Repo,
                [
                    "issue", "create", "--repo", record.Repo, "--title=" + SecretMasker.Mask(ticket.Title), "--body-file", "-",
                    "--label", "status:planned", "--label", "source:plan", "--label", "type:" + ticket.Type,
                    "--milestone=" + SecretMasker.Mask(milestone.GitHubTitle),
                ], body, cancellationToken);
                var number = created.ExitCode == 0 ? IssueNumber(created.Stdout) : null;
                if (number is null)
                {
                    throw new PlanApprovalException(
                        $"gh issue create failed for {ticket.Key}: {SecretMasker.Mask(created.Stderr.Trim())}", record.Tickets.Count, total);
                }

                record.Tickets[ticket.Key] = number.Value;
                store.Save(record);
            }
        }
    }

    /// <summary>Creates the milestone, or finds it when an earlier attempt created it but didn't record it.</summary>
    private async Task<int> MilestoneAsync(string repo, PlanMilestone milestone, int created, int total, CancellationToken cancellationToken)
    {
        var title = SecretMasker.Mask(milestone.GitHubTitle);
        var input = new JsonObject { ["title"] = title, ["description"] = SecretMasker.Mask(milestone.Goal) }.ToJsonString();
        var made = await gh.RunAsync(repo, ["api", "-X", "POST", $"repos/{repo}/milestones", "--input", "-"], input, cancellationToken);
        if (made.ExitCode == 0 && Number(made.Stdout) is { } number)
        {
            return number;
        }

        var list = await gh.RunAsync(repo, ["api", $"repos/{repo}/milestones?state=all&per_page=100"], null, cancellationToken);
        if (list.ExitCode == 0 && Existing(list.Stdout, title) is { } existing)
        {
            return existing;
        }

        throw new PlanApprovalException($"creating milestone {milestone.Key} failed: {SecretMasker.Mask(made.Stderr.Trim())}", created, total);
    }

    private static string Body(PlanRecord record, PlanMilestone milestone, PlanTicket ticket)
    {
        var deps = ticket.DependsOn.Select(d => record.Tickets.TryGetValue(d, out var n) ? $"#{n.ToString(CultureInfo.InvariantCulture)} ({d})" : d).ToList();
        var sb = new StringBuilder();
        sb.AppendLine(ticket.Summary).AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"**Acceptance:** {ticket.AcceptanceHint}").AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"**Depends on:** {(deps.Count == 0 ? "nothing" : string.Join(", ", deps))}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"**Size:** {ticket.Size}").AppendLine();
        var notes = NotesFor(record.ReviewNotes, ticket.Key);
        if (notes.Count > 0)
        {
            sb.AppendLine("**From the plan review** (settle these in the spec):");
            foreach (var note in notes)
            {
                sb.Append("- ").AppendLine(note);
            }

            sb.AppendLine();
        }

        sb.AppendLine(CultureInfo.InvariantCulture,
            $"<sub>Ticket {ticket.Key} of milestone {milestone.Key}, from plan #{record.Issue.ToString(CultureInfo.InvariantCulture)}; created by the factory on /approve.</sub>");
        return sb.ToString();
    }

    /// <summary>
    /// The plan review's notes for one ticket (ADR-075): those that name its key (`M1-T2`), and those
    /// that name no ticket at all, which concern every ticket.
    /// </summary>
    public static IReadOnlyList<string> NotesFor(IReadOnlyList<string> notes, string key)
    {
        ArgumentNullException.ThrowIfNull(notes);
        return [.. notes.Where(n => TicketKey().Matches(n) is var keys && (keys.Count == 0 || keys.Any(k => k.Value == key)))];
    }

    [GeneratedRegex(@"\bM\d+-T\d+\b", RegexOptions.CultureInvariant)]
    private static partial Regex TicketKey();

    /// <summary>The issue number at the end of the URL `gh issue create` prints, or null.</summary>
    public static int? IssueNumber(string stdout)
    {
        var match = IssueUrl().Match(stdout.Trim());
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    private static int? Number(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("number", out var n) && n.TryGetInt32(out var number) ? number : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int? Existing(string json, string title)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var m in doc.RootElement.EnumerateArray())
            {
                if (m.TryGetProperty("title", out var t) && t.GetString() == title && m.TryGetProperty("number", out var n) && n.TryGetInt32(out var number))
                {
                    return number;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }

        return null;
    }

    [GeneratedRegex(@"/issues/([0-9]{1,9})$")]
    private static partial Regex IssueUrl();
}
