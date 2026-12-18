using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Core.GitHub;
using Factory.Core.Stages;

namespace Factory.Core.Plans;

/// <summary>
/// A new idea from Daniel (ADR-061): an issue in <c>status:idea</c> that the idea planner turns into
/// one milestone of tickets, the plan critic reviews in <c>status:plan-review</c>, and Daniel decides
/// with <c>/approve</c>, which builds the plan from the factory's record like a product plan.
/// </summary>
public static class IdeaPlan
{
    public const string IdeaStatus = "idea";
    public const string ReviewStatus = "plan-review";
    public const string CriticRole = "plan_critic";
    public const string PlanSchema = "plan.schema.json";

    /// <summary>The label of an issue Daniel decided on in the panel (ADR-061, ADR-064).</summary>
    public const string HumanSource = "source:human";

    /// <summary>The event stage of an idea the panel opened.</summary>
    public const string IntakeStage = "idea_intake";

    public const int TitleMax = 120;
    public const int DescriptionMax = 8000;

    /// <summary>Whether a role plans an idea: it works on an issue and writes a plan.</summary>
    /// <summary>
    /// The findings the plan critic gave with its approval (ADR-075), one line each, to go into the
    /// tickets they name; none for any other verdict, whose findings the planner handles.
    /// </summary>
    public static IReadOnlyList<string> ReviewNotes(JsonObject? critique)
    {
        if (critique?["verdict"]?.ToString() != "approve" || critique["findings"] is not JsonArray findings)
        {
            return [];
        }

        return [.. findings.OfType<JsonObject>()
            .Select(f => $"{f["severity"]}: {f["issue"]} Suggestion: {f["suggestion"]}".Trim())
            .Select(n => SecretMasker.Mask(n))];
    }

    public static bool Plans(RoleConfig role) =>
        role.Input == RoleConfig.IssueInput && string.Equals(role.Schema, PlanSchema, StringComparison.Ordinal);

    /// <summary>Why `/approve` couldn't build this plan (a cycle, a key twice), or null when it could.</summary>
    public static string? Unbuildable(JsonObject? plan)
    {
        if (plan is null)
        {
            return "there is no plan";
        }

        try
        {
            ApprovablePlan.Parse(plan);
            return null;
        }
        catch (FormatException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// The idea as Daniel typed it, trimmed, or why it can't be opened. The title is one line; the
    /// description may be empty, since a title can say it all.
    /// </summary>
    public static (string Title, string Description)? Check(string? title, string? description, out string? error)
    {
        var t = (title ?? "").Trim();
        var d = (description ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        error = t.Length == 0 ? "the idea needs a title"
            : t.Length > TitleMax ? $"the title is longer than {TitleMax.ToString(CultureInfo.InvariantCulture)} characters"
            : t.Any(char.IsControl) ? "the title is one line"
            : d.Length > DescriptionMax ? $"the description is longer than {DescriptionMax.ToString(CultureInfo.InvariantCulture)} characters"
            : null;
        return error is null ? (t, d) : null;
    }

    /// <summary>The issue body: Daniel's description, then a line saying where it came from and what happens next.</summary>
    public static string Body(string description) =>
        (description.Length == 0 ? "" : description + "\n\n")
        + "<sub>A new idea, opened from `factory ui` (ADR-061). The factory's planner turns it into a plan, its plan critic reviews the plan, "
        + "then the plan waits for your `/approve` (creates the tickets), `/answer` (plans again) or `/reject`.</sub>";

    /// <summary>
    /// Opens the idea as an issue in the product's repo, through the factory's account, in
    /// <c>status:idea</c>: the tick's idea planner takes it from there. Records the intake in the
    /// event log and returns the issue's URL. The text goes to gh on stdin and as one argument,
    /// never through a shell.
    /// </summary>
    public static async Task<string> OpenAsync(IGh gh, EventLog events, ProductRegistration product, string title, string description,
        string? summary = null, TimeProvider? clock = null, CancellationToken cancellationToken = default) =>
        await OpenIssueAsync(gh, events, product, title, Body(description), IdeaStatus, [], summary, clock, cancellationToken);

    /// <summary>
    /// Opens an issue Daniel decided on in the panel in the product's repo, through the factory's account, in
    /// <paramref name="status"/> with <c>source:human</c> and the extra labels, and records the intake (stage
    /// <see cref="IntakeStage"/>, actor ui). Title and body are masked and go to gh as one argument and on stdin,
    /// never through a shell. Returns the issue's URL. ADR-061's ideas open in idea, ADR-064's accepted drafts in planned.
    /// </summary>
    public static async Task<string> OpenIssueAsync(IGh gh, EventLog events, ProductRegistration product, string title, string body, string status,
        IReadOnlyList<string> labels, string? summary, TimeProvider? clock, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(product);
        var url = await IssuePublisher.CreateAsync(gh, product, SecretMasker.Mask(title), SecretMasker.Mask(body),
            ["status:" + status, HumanSource, .. labels], cancellationToken);
        var number = PlanApproval.IssueNumber(url)
            ?? throw new InvalidOperationException("the issue was opened, but gh's answer had no issue number");
        events.Append(new StageEvent
        {
            Ts = (clock ?? TimeProvider.System).GetUtcNow(),
            Repo = product.MainRepo,
            Issue = number,
            Stage = IntakeStage,
            Actor = Tick.Ui,
            Outcome = "opened",
            ToStatus = status,
            Summary = summary,
        });
        return url.Split('\n')[^1].Trim();
    }
}
