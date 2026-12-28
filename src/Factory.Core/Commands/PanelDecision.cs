using System.Text;
using System.Text.RegularExpressions;
using Factory.Core.Stages;

namespace Factory.Core.Commands;

/// <summary>
/// The comment the factory posts on an issue when a human decided it in `factory ui`'s issue chat
/// (ADR-054), so GitHub keeps the trail a comment command would have left: which command, the short
/// reason, the command's text, and what it did. It never starts with a command, so neither the
/// command workflow nor <see cref="CommandParser"/> reads it as one; the stages that read a human's
/// answers recognise it by its heading, from an account with write access (<see cref="DeveloperThread"/>).
/// The reason and the text come from the chat (Daniel's or the agent's words): masked, never HTML.
/// </summary>
public static partial class PanelDecision
{
    public const string Heading = "## Decided in the factory panel";

    /// <summary>The most of the reason a comment carries.</summary>
    public const int ReasonMax = 300;

    /// <summary>The longest one-line argument shown with its command (`/pick 1`); a longer one is quoted below.</summary>
    public const int InlineMax = 120;

    /// <summary>The heading of a decision the factory took itself in an MVP: the recommended option of a non-critical question (ADR-112).</summary>
    public const string MvpDefaultHeading = "## Decided by the factory (MVP default)";

    private const string PanelFooter = "<sub>A human decided this in the factory's panel (`factory ui`), with a button or after talking the issue through with an agent, "
        + "instead of typing the command here (ADR-054, ADR-174). The factory's account posts it; the decision is the human's.</sub>";

    private const string MvpDefaultFooter = "<sub>The product is an MVP, and the stage marked its question non-critical: the factory took the recommended option "
        + "instead of waiting for Daniel (ADR-112). Change it with `/answer <what to do instead>` before the next stage acts on it.</sub>";

    public static string Comment(HumanCommand command, string? reason, string outcome, bool mvpDefault = false)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(outcome);
        var sb = new StringBuilder();
        sb.Append(mvpDefault ? MvpDefaultHeading : Heading).Append("\n\n");
        var argument = string.IsNullOrWhiteSpace(command.Argument) ? null : SecretMasker.Mask(command.Argument).Trim();
        // a short one-line argument goes with its command (`/pick 1`); the line starts with "Command:",
        // so it is never read as a command itself
        var inline = argument is not null && argument.Length <= InlineMax && !argument.Contains('\n', StringComparison.Ordinal) && !argument.Contains('\r', StringComparison.Ordinal);
        sb.Append("Command: `").Append(command.Name).Append(inline ? " " + argument!.Replace('`', '\'') : "").Append("`\n");
        if (!string.IsNullOrWhiteSpace(reason))
        {
            sb.Append("Reason: ").Append(OneLine(reason, ReasonMax)).Append('\n');
        }

        if (argument is not null && !inline)
        {
            // a quote, so no line of the text can start a command or a heading of its own
            sb.Append('\n');
            foreach (var line in argument!.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                sb.Append("> ").Append(line).Append('\n');
            }
        }

        sb.Append('\n').Append(outcome.Trim()).Append("\n\n");
        sb.Append(mvpDefault ? MvpDefaultFooter : PanelFooter).Append('\n');
        return sb.ToString();
    }

    /// <summary>Whether the comment is a panel decision: its first non-blank line is the heading.</summary>
    public static bool Is(string body) =>
        Lines(body).FirstOrDefault(l => l.Trim().Length > 0) is Heading or MvpDefaultHeading;

    /// <summary>Whether the comment is a decision the factory took itself in an MVP (ADR-112).</summary>
    public static bool IsMvpDefault(string body) =>
        Lines(body).FirstOrDefault(l => l.Trim().Length > 0) == MvpDefaultHeading;

    /// <summary>The kind of command a panel decision applied, or null when the comment isn't one.</summary>
    public static CommandKind? KindOf(string body)
    {
        if (!Is(body))
        {
            return null;
        }

        var line = Lines(body).FirstOrDefault(l => l.StartsWith("Command: ", StringComparison.Ordinal));
        var match = line is null ? null : CommandLine().Match(line);
        return match is { Success: true } && Enum.TryParse<CommandKind>(match.Groups["name"].Value, ignoreCase: true, out var kind) ? kind : null;
    }

    private static string OneLine(string text, int max)
    {
        var flat = string.Join(' ', SecretMasker.Mask(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= max ? flat : flat[..(max - 1)] + "…";
    }

    private static string[] Lines(string body) => (body ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

    // "Command: `/pick 1`", "Command: `/answer`", or before the backticks "Command: /answer"
    [GeneratedRegex(@"^Command: (?<q>`?)/(?<name>approve|reject|answer|pick)(?: [^`\n]*)?\k<q>$", RegexOptions.CultureInvariant)]
    private static partial Regex CommandLine();
}
