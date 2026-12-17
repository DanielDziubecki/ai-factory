using System.Collections.Concurrent;
using Factory.Core.Stages;

namespace Factory.Core.Chat;

/// <summary>
/// Never more than one chat process per issue (ADR-054): a turn, an Apply or a fresh start each hold the
/// issue's chat lock (<c>locks/chat/&lt;owner&gt;_&lt;repo&gt;-&lt;N&gt;.lock</c>, an exclusive open the OS
/// drops when the process ends, as <see cref="IssueLock"/> does for stages), so a second page, a second
/// `factory ui` or a double press gets a refusal instead of a second Pi run. The chat lock is not the stage's:
/// a stage on the issue and a chat about it don't wait for each other, and work in different worktrees.
/// </summary>
public sealed class ChatSessions(string lockDirectory, string repo, string marker = ChatReply.Marker)
{
    private readonly ConcurrentDictionary<int, (ChatLive Live, Task Task)> _turns = new();

    /// <summary>The issue's turn as it runs, or the last one this process ran.</summary>
    public ChatLive? Live(int issue) => _turns.TryGetValue(issue, out var t) ? t.Live : null;

    public bool Running(int issue) => _turns.TryGetValue(issue, out var t) && !t.Task.IsCompleted;

    /// <summary>
    /// Starts a turn in the background with the issue's chat lock held until it ends; null when it started,
    /// otherwise why not. The turn outlives the request that started it: a page that closes doesn't stop it.
    /// </summary>
    public string? TryStart(int issue, Func<ChatLive, Task> turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        lock (_turns)
        {
            if (Running(issue))
            {
                return "a chat turn already runs on this issue";
            }

            var held = IssueLock.TryTake(lockDirectory, repo, issue);
            if (held is null)
            {
                return "another process holds this issue's chat lock";
            }

            var live = new ChatLive(marker);
            var task = Task.Run(async () =>
            {
                using (held)
                {
                    await turn(live);
                }
            });
            _turns[issue] = (live, task);
            return null;
        }
    }

    /// <summary>The issue's chat lock for a short step (an Apply, a fresh start), or null while a turn or another process holds it.</summary>
    public IDisposable? Hold(int issue)
    {
        lock (_turns)
        {
            return Running(issue) ? null : IssueLock.TryTake(lockDirectory, repo, issue);
        }
    }

    /// <summary>Waits for the issue's turn to end (tests, and a server that stops).</summary>
    public Task WhenDone(int issue) => _turns.TryGetValue(issue, out var t) ? t.Task : Task.CompletedTask;
}

/// <summary>What an Apply leaves in the chat (ADR-054): the decision on the message whose proposal it applied.</summary>
public static class ChatApply
{
    /// <summary>The chat's open proposal, if it is the one with this id; otherwise why it can't be applied.</summary>
    public static (ChatProposal? Proposal, string? Refusal) Find(ChatConversation chat, string id)
    {
        ArgumentNullException.ThrowIfNull(chat);
        return chat.OpenProposal is { } open && open.Id == id
            ? (open, null)
            : (null, chat.Messages.Any(m => m.Proposal?.Id == id && m.Applied is not null)
                ? "this proposal was already applied"
                : "this isn't the chat's open proposal: a newer answer replaced it, or there is none");
    }

    public static ChatConversation Mark(ChatConversation chat, string id, ChatApplied applied)
    {
        ArgumentNullException.ThrowIfNull(chat);
        var i = chat.Messages.FindLastIndex(m => m.Proposal?.Id == id);
        if (i < 0)
        {
            throw new InvalidOperationException("no message carries that proposal");
        }

        chat.Messages[i] = chat.Messages[i] with { Applied = applied };
        return chat;
    }
}
