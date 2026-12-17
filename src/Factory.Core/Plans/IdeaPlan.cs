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

    /// <summary>The event stage of an idea the panel opened.</summary>
    public const string IntakeStage = "idea_intake";

    public const int TitleMax = 120;
    public const int DescriptionMax = 8000;

    /// <summary>Whether a role plans an idea: it works on an issue and writes a plan.</summary>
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
        TimeProvider? clock = null, CancellationToken cancellationToken = default)
    {
        var url = await IssuePublisher.CreateAsync(gh, product, SecretMasker.Mask(title), SecretMasker.Mask(Body(description)),
            ["status:" + IdeaStatus, "source:human"], cancellationToken);
        var number = PlanApproval.IssueNumber(url)
            ?? throw new InvalidOperationException("the idea was opened, but gh's answer had no issue number");
        events.Append(new StageEvent
        {
            Ts = (clock ?? TimeProvider.System).GetUtcNow(),
            Repo = product.MainRepo,
            Issue = number,
            Stage = IntakeStage,
            Actor = Tick.Ui,
            Outcome = "opened",
            ToStatus = IdeaStatus,
        });
        return url.Split('\n')[^1].Trim();
    }
}
