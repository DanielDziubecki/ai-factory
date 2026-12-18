using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Factory.Core.Commands;

namespace Factory.Core.Chat;

/// <summary>
/// One command the issue chat's agent proposes (ADR-054): what Daniel would type on GitHub, with a short
/// reason. Checked against <see cref="CommandParser"/> and the commands the issue's status takes before it
/// is shown; applied only when Daniel presses Apply, through <see cref="CommandHandler"/>.
/// </summary>
public sealed record ChatProposal(string Id, CommandKind Kind, string? Argument, string Reason)
{
    /// <summary>The command as a comment would carry it: <c>/answer text</c>, <c>/approve</c>.</summary>
    public string Body => "/" + Kind.ToString().ToLowerInvariant() + (string.IsNullOrEmpty(Argument) ? "" : " " + Argument);
}

/// <summary>What an Apply did: <see cref="CommandHandler"/>'s decision, as the page shows it.</summary>
public sealed record ChatApplied(DateTimeOffset Ts, string Status, string? From, string? To, string Reason);

/// <summary>One message of the chat: Daniel's, or the agent's reply with an optional proposal or an error.</summary>
public sealed record ChatMessage
{
    public const string Daniel = "daniel";
    public const string Agent = "agent";

    public required string From { get; init; }
    public required DateTimeOffset Ts { get; init; }
    public string Text { get; init; } = "";
    public ChatProposal? Proposal { get; init; }

    /// <summary>Why the turn gave no answer or no valid proposal: the executor's words, never the model's.</summary>
    public string? Error { get; init; }

    public double? CostUsd { get; init; }
    public string? Model { get; init; }

    /// <summary>The idea chat's draft in this reply (ADR-064), checked by the executor.</summary>
    public IdeaDraft? Draft { get; init; }

    /// <summary>The inbox chat's decisions in this reply (ADR-080), checked by the executor, each with its own Apply.</summary>
    public IReadOnlyList<InboxProposal>? Decisions { get; init; }

    /// <summary>Set once Daniel applied this message's proposal (ADR-054), or accepted or planned its draft (ADR-064).</summary>
    public ChatApplied? Applied { get; init; }
}

/// <summary>The injection gate's verdict on the chat's inputs, kept so the next turn asks Jev again only when they changed.</summary>
public sealed record ChatGate(string InputsHash, string Outcome, string Reason);

/// <summary>An issue's chat as the file keeps it, so a reload or another device continues it.</summary>
public sealed record ChatConversation
{
    public required string Repo { get; init; }
    public required int Issue { get; init; }
    public List<ChatMessage> Messages { get; init; } = [];
    public ChatGate? Gate { get; init; }

    /// <summary>The commit the chat's read-only worktree is at, and what it is (main or a PR's head).</summary>
    public string? WorktreeSha { get; init; }
    public string? WorktreeOf { get; init; }

    /// <summary>
    /// The idea chat's current draft (ADR-064): the newest one any reply carried, since a reply without a block
    /// keeps it; none once Daniel accepted or planned it.
    /// </summary>
    public IdeaDraft? CurrentDraft =>
        Messages.LastOrDefault(m => m.Draft is not null) is { Draft: { } d, Applied: null } ? d : null;

    /// <summary>The newest proposal of the chat, if no newer agent message replaced it and it wasn't applied.</summary>
    public ChatProposal? OpenProposal =>
        Messages.LastOrDefault(m => m.From == ChatMessage.Agent) is { Proposal: { } p, Applied: null } ? p : null;
}

/// <summary>
/// The chats' files (ADR-054): one JSON file per issue under the factory's state directory, written whole
/// through a temporary file and readable only by the factory's user. A broken file reads as a new chat
/// and is kept aside, never thrown away.
/// </summary>
public sealed class ChatStore(string directory)
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
        WriteIndented = true,
    };

    public string Directory { get; } = directory;

    public string PathFor(string repo, int issue)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var safe = new string([.. repo.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' ? c : '_')]);
        return Path.Combine(Directory, $"{safe}-{issue.ToString(CultureInfo.InvariantCulture)}.json");
    }

    public ChatConversation Load(string repo, int issue)
    {
        var path = PathFor(repo, issue);
        if (!File.Exists(path))
        {
            return new ChatConversation { Repo = repo, Issue = issue };
        }

        try
        {
            var chat = JsonSerializer.Deserialize<ChatConversation>(File.ReadAllText(path), Json);
            if (chat is not null && chat.Repo == repo && chat.Issue == issue)
            {
                return chat;
            }
        }
        catch (JsonException)
        {
            // falls through: kept aside below
        }

        File.Move(path, path + ".broken-" + DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), overwrite: true);
        return new ChatConversation { Repo = repo, Issue = issue };
    }

    public void Save(ChatConversation chat)
    {
        ArgumentNullException.ThrowIfNull(chat);
        System.IO.Directory.CreateDirectory(Directory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var path = PathFor(chat.Repo, chat.Issue);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(chat, Json));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Starts the issue's chat over: the old file is kept beside it with the time it ended.</summary>
    public void Archive(string repo, int issue, DateTimeOffset now)
    {
        var path = PathFor(repo, issue);
        if (File.Exists(path))
        {
            File.Move(path, path[..^".json".Length] + "." + now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + ".done.json", overwrite: true);
        }
    }
}
