using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Stages;

namespace Factory.Core.Plans;

/// <summary>One milestone of a product plan: `### M2 — Title` in docs/PRODUCT_PLAN.md and the text under it.</summary>
public sealed record PlanSection(int Number, string Title, string Text);

/// <summary>
/// Plans the next milestone while the current one is still being built (ADR-104), so the tick's free
/// slots get work instead of waiting for Daniel to start the planner. When a product's registration says
/// PLAN_AHEAD="yes" and no plan of its waits for review or approval, the tick opens the plan's next
/// milestone as an idea issue (status:idea): the idea planner, the plan critic and Daniel's /approve
/// take it from there (ADR-061). One milestone ahead at a time. The text comes from the product repo's
/// main, never from issue text.
/// </summary>
public static partial class MilestoneAhead
{
    public const string Stage = "plan_ahead";
    public const string Outcome = "milestone_opened";
    public const string PlanPath = "docs/PRODUCT_PLAN.md";

    /// <summary>The title prefix of the issues it opens: `Plan M2: …`.</summary>
    public const string TitlePrefix = "Plan M";

    private const int TextMax = 6000;

    /// <summary>The plan's milestones, in order: each `### M&lt;n&gt; — title` heading and its text up to the next heading.</summary>
    public static IReadOnlyList<PlanSection> Sections(string plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var lines = plan.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var sections = new List<PlanSection>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (Heading().Match(lines[i]) is not { Success: true } m)
            {
                continue;
            }

            var end = i + 1;
            while (end < lines.Length && !lines[end].StartsWith('#'))
            {
                end++;
            }

            var text = string.Join("\n", lines[(i + 1)..end]).Trim();
            sections.Add(new(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[2].Value.Trim(),
                text.Length > TextMax ? text[..TextMax] : text));
        }

        return sections;
    }

    /// <summary>
    /// The milestone to open next, or null: nothing while a `Plan M…` issue is open, else the first milestone
    /// numbered above every milestone on GitHub (`M1: …`) and every `Plan M…` issue, open or closed.
    /// </summary>
    public static PlanSection? Next(IReadOnlyList<PlanSection> sections, IReadOnlyList<string> milestoneTitles, IReadOnlyList<(string Title, bool Open)> planIssues)
    {
        ArgumentNullException.ThrowIfNull(sections);
        ArgumentNullException.ThrowIfNull(milestoneTitles);
        ArgumentNullException.ThrowIfNull(planIssues);
        var mine = planIssues.Where(i => i.Title.StartsWith(TitlePrefix, StringComparison.Ordinal)).ToList();
        if (mine.Any(i => i.Open))
        {
            return null;
        }

        var covered = milestoneTitles.Select(t => Number(Milestone(), t))
            .Concat(mine.Select(i => Number(PlanTitle(), i.Title)))
            .Where(n => n is not null).Select(n => n!.Value).DefaultIfEmpty(-1).Max();
        return sections.Where(s => s.Number > covered).OrderBy(s => s.Number).FirstOrDefault();
    }

    public static string Title(PlanSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        var title = $"{TitlePrefix}{section.Number.ToString(CultureInfo.InvariantCulture)}: {section.Title}";
        return title.Length > 120 ? title[..120] : title;
    }

    public static string Body(PlanSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        return $"Plan this milestone from `{PlanPath}` on main, as one milestone of tickets:\n\n"
            + $"### M{section.Number.ToString(CultureInfo.InvariantCulture)} — {section.Title}\n\n{section.Text}\n\n"
            + "<sub>Opened by the tick while the milestone before it is still being built (ADR-104). The idea planner plans it, "
            + "the plan critic reviews it, then it waits for your `/approve` (creates the tickets), `/answer` (plans again) or `/reject`.</sub>";
    }

    /// <summary>
    /// Opens the next milestone as an idea when one is due; the URL of the issue it opened, or null. Reads the plan,
    /// the repo's milestones and its `Plan M…` issues; with <paramref name="apply"/> false it opens nothing and says what it would.
    /// </summary>
    public static async Task<(PlanSection? Section, string? Url)> RunAsync(IGh gh, EventLog events, ProductRegistration product, IReadOnlySet<int> openIssues, bool apply,
        TimeProvider? clock = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(gh);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(product);
        ArgumentNullException.ThrowIfNull(openIssues);
        var repo = product.MainRepo;
        // its own record first: GitHub's search indexes a new issue late, so a plan opened a minute ago may not be found
        var opened = new EventReader(events.Path).All()
            .Where(e => e["repo"]?.ToString() == repo && e["stage"]?.ToString() == Stage && e["issue"] is JsonValue)
            .Select(e => (Issue: e["issue"]!.GetValue<int>(), Milestone: e["reason"]?.ToString())).ToList();
        if (opened.Any(o => openIssues.Contains(o.Issue)))
        {
            return (null, null);
        }

        var plan = await gh.RunAsync(repo, ["api", $"repos/{repo}/contents/{PlanPath}", "-H", "Accept: application/vnd.github.raw"], null, cancellationToken);
        if (plan.ExitCode != 0)
        {
            return (null, null);   // no plan in the repo: nothing to plan ahead
        }

        var milestones = await Need(gh, repo, ["api", $"repos/{repo}/milestones?state=all&per_page=100"], cancellationToken);
        var issues = await Need(gh, repo, ["issue", "list", "--repo", repo, "--state", "all", "--limit", "200", "--search", $"\"{TitlePrefix}\" in:title", "--json", "title,state"], cancellationToken);
        var titles = (JsonNode.Parse(milestones) as JsonArray ?? []).Select(m => m?["title"]?.ToString() ?? "").ToList();
        var planIssues = (JsonNode.Parse(issues) as JsonArray ?? [])
            .Select(i => (Title: i?["title"]?.ToString() ?? "", Open: i?["state"]?.ToString() == "OPEN")).ToList();
        planIssues.AddRange(opened.Where(o => o.Milestone is { Length: > 1 }).Select(o => (Title: $"{TitlePrefix}{o.Milestone![1..]}:", Open: false)));
        if (Next(Sections(plan.Stdout), titles, planIssues) is not { } next)
        {
            return (null, null);
        }

        if (!apply)
        {
            return (next, null);
        }

        var url = await IssuePublisher.CreateAsync(gh, product, SecretMasker.Mask(Title(next)), SecretMasker.Mask(Body(next)),
            ["status:" + IdeaPlan.IdeaStatus, "source:plan"], cancellationToken);
        var number = PlanApproval.IssueNumber(url)
            ?? throw new InvalidOperationException("the milestone's idea was opened, but gh's answer had no issue number");
        events.Append(new StageEvent
        {
            Ts = (clock ?? TimeProvider.System).GetUtcNow(),
            Repo = repo,
            Issue = number,
            Stage = Stage,
            Actor = "factory",
            Outcome = Outcome,
            Reason = "M" + next.Number.ToString(CultureInfo.InvariantCulture),
            ToStatus = IdeaPlan.IdeaStatus,
        });
        return (next, url.Split('\n')[^1].Trim());
    }

    private static async Task<string> Need(IGh gh, string repo, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var result = await gh.RunAsync(repo, args, null, cancellationToken);
        return result.ExitCode == 0
            ? result.Stdout
            : throw new InvalidOperationException($"gh {args[0]} failed: {SecretMasker.Mask(result.Stderr.Trim())}");
    }

    private static int? Number(Regex pattern, string text) =>
        pattern.Match(text) is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;

    [GeneratedRegex(@"^###\s+M(\d{1,3})\s*[—–-]\s*(.+)$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^M(\d{1,3})\b")]
    private static partial Regex Milestone();

    [GeneratedRegex(@"^Plan M(\d{1,3}):")]
    private static partial Regex PlanTitle();
}
