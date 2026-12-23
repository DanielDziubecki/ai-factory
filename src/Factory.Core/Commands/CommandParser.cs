using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Factory.Core.Commands;

public enum CommandKind
{
    Approve,
    Reject,
    Answer,
    Pick,

    /// <summary>Daniel's /rebuild from ready-to-merge: built again on main, with a fresh conflict-rebuild count (ADR-157).</summary>
    Rebuild,
}

/// <summary>A human's command from an issue comment (ARCHITECTURE.md §4).</summary>
public sealed record HumanCommand(CommandKind Kind, string? Argument)
{
    /// <summary>The outcome in transitions.yml: picking an option answers the question.</summary>
    public string On => Kind switch
    {
        CommandKind.Approve => "approve",
        CommandKind.Reject => "reject",
        CommandKind.Rebuild => "rebuild",
        _ => "answer",
    };

    public string Name => "/" + Kind.ToString().ToLowerInvariant();
}

/// <summary>A command, an error to reply with, or neither (the comment isn't a command).</summary>
public sealed record ParsedComment(HumanCommand? Command, string? Error)
{
    public static readonly ParsedComment None = new(null, null);
}

/// <summary>
/// Reads a command from a comment. The comment is untrusted text: a command counts only as the
/// first non-blank line, starting at its first column, so quoting, indenting or mentioning a command
/// isn't one. An error names the command and the rule, never the comment's text.
/// </summary>
public static partial class CommandParser
{
    public const int MaxArgumentLength = 4000;

    /// <summary>Escalations offer 2–4 options (escalation.schema.json).</summary>
    public const int MaxOption = 4;

    private const string Known = "/approve, /reject <reason>, /answer <text>, /pick <n> or /rebuild [guidance]";

    [GeneratedRegex(@"^/(?<name>[A-Za-z]+)(?=\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex CommandLine();

    public static ParsedComment Parse(string? body)
    {
        var lines = (body ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var first = Array.FindIndex(lines, l => !string.IsNullOrWhiteSpace(l));
        if (first < 0)
        {
            return ParsedComment.None;
        }

        var match = CommandLine().Match(lines[first]);
        if (!match.Success)
        {
            return ParsedComment.None;
        }

        var rest = string.Join('\n', new[] { lines[first][match.Length..] }.Concat(lines.Skip(first + 1))).Trim();
        if (rest.Length > MaxArgumentLength)
        {
            return Error($"the command's text is longer than {MaxArgumentLength} characters");
        }

        return match.Groups["name"].Value.ToLowerInvariant() switch
        {
            "approve" => rest.Length == 0
                ? Ok(CommandKind.Approve, null)
                : Error("/approve takes no text: an approval with conditions isn't one; use /answer"),
            "reject" => rest.Length > 0 ? Ok(CommandKind.Reject, rest) : Error("/reject needs a reason"),
            "answer" => rest.Length > 0 ? Ok(CommandKind.Answer, rest) : Error("/answer needs the answer"),
            "pick" => int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= MaxOption
                ? Ok(CommandKind.Pick, rest)
                : Error($"/pick takes only an option number from 1 to {MaxOption}"),
            "rebuild" => Ok(CommandKind.Rebuild, rest.Length > 0 ? rest : null),
            _ => Error($"unknown command; use {Known}"),
        };
    }

    private static ParsedComment Ok(CommandKind kind, string? argument) => new(new HumanCommand(kind, argument), null);

    private static ParsedComment Error(string reason) => new(null, reason);
}

/// <summary>
/// The logins whose commands count: the repo variable FACTORY_HUMANS, a JSON array (SECURITY.md).
/// Unset or empty means nobody; a malformed value throws, so a typo can't pass unnoticed.
/// GitHub logins ignore case.
/// </summary>
public static class FactoryHumans
{
    public static IReadOnlySet<string> Parse(string? json)
    {
        var humans = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json))
        {
            return humans;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException("FACTORY_HUMANS must be a JSON array of logins");
            }

            foreach (var e in doc.RootElement.EnumerateArray())
            {
                var login = e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                if (string.IsNullOrWhiteSpace(login))
                {
                    throw new FormatException("FACTORY_HUMANS must hold only non-empty logins");
                }

                humans.Add(login.Trim());
            }
        }
        catch (JsonException)
        {
            throw new FormatException("FACTORY_HUMANS is not valid JSON");
        }

        return humans;
    }
}
