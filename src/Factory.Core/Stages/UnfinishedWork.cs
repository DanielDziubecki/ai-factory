using System.ComponentModel;
using System.Globalization;

namespace Factory.Core.Stages;

/// <summary>
/// What a developer run that was cut off leaves for the next one (ADR-149, ADR-178): its changes as a
/// patch and the notes it kept, in a folder beside the worktree, inside the sandbox. The next run still
/// starts from a clean worktree on main; it gets them as untrusted input and decides what to take.
/// A mark in the worktree's git directory says that a run's work there isn't finished: it is written before
/// the model starts and removed once the run's end is recorded, so a run that died with the VPS leaves it.
/// Nothing here ever fails a stage: without it the next run starts from zero, as it always could.
/// </summary>
public sealed class UnfinishedWork(ISandbox sandbox)
{
    /// <summary>How the input's source ends; developer.md names it.</summary>
    public const string Source = "unfinished work of an earlier run that was cut off";

    /// <summary>The run's own notes, in the worktree's git directory, where no commit or clean check sees them; developer.md names it.</summary>
    public const string NotesFile = "notes.md";

    /// <summary>The saved changes, in <see cref="Folder"/>; developer.md names it.</summary>
    public const string PatchFile = "work.patch";

    /// <summary>The mark, in the worktree's git directory: the commit the run started from and the tree it began with.</summary>
    public const string MarkFile = "factory-started";

    public const int MaxNotes = 6000;

    /// <summary>How much of the patch the input shows (the gate reads it too); the whole patch is in the file.</summary>
    public const int MaxPatch = 40_000;

    private const int NothingLeft = 4;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    // Its own index: a killed git can leave the worktree's index locked. The notes only as a plain file: a link
    // could point anywhere in the agent's home. A run that changed no file keeps the patch it was given; one that did
    // moves it to earlier-N.patch, so a run cut off early can't replace hours of work with its first file.
    // $3 is the tree the run began with: a worktree still at it (a carried merge nobody touched) holds no work.
    // The commit and paths are the factory's own, passed as arguments, never spliced into the script.
    private const string SaveScript =
        """
        set -e
        new="$2.new"
        rm -rf -- "$new"
        mkdir -p -- "$new"
        export GIT_INDEX_FILE="$new/index"
        git read-tree HEAD
        git add -A --ignore-errors || true
        if [ "$(git write-tree)" != "$3" ]; then
          git diff --cached --binary --no-color --no-ext-diff --output="$new/work.patch" "$1"
        fi
        rm -f -- "$new/index" "$new/index.lock"
        notes="$(git rev-parse --absolute-git-dir)/notes.md"
        if [ -f "$notes" ] && [ ! -L "$notes" ]; then cp -- "$notes" "$new/notes.md"; fi
        find "$new" -type f -empty -delete
        if [ -z "$(ls -A "$new")" ]; then rmdir -- "$new"; exit 4; fi
        n=0
        for f in "$2"/earlier-*.patch; do
          if [ -f "$f" ]; then n=$((n + 1)); cp -- "$f" "$new/earlier-$n.patch"; fi
        done
        if [ -f "$2/work.patch" ]; then
          if [ ! -f "$new/work.patch" ]; then cp -- "$2/work.patch" "$new/work.patch"
          elif ! cmp -s -- "$2/work.patch" "$new/work.patch"; then cp -- "$2/work.patch" "$new/earlier-$((n + 1)).patch"; fi
        fi
        if [ ! -f "$new/notes.md" ] && [ -f "$2/notes.md" ]; then cp -- "$2/notes.md" "$new/notes.md"; fi
        rm -rf -- "$2"
        mv -- "$new" "$2"
        """;

    private const string MarkScript =
        """
        set -e
        dir="$(git rev-parse --absolute-git-dir)"
        export GIT_INDEX_FILE="$dir/factory-started.index"
        git read-tree HEAD
        git add -A --ignore-errors || true
        tree="$(git write-tree)"
        rm -f -- "$GIT_INDEX_FILE"
        printf '%s %s\n' "$1" "$tree" > "$dir/factory-started"
        """;

    private const string ReadMarkScript =
        """
        mark="$(git -C "$1" rev-parse --absolute-git-dir)/factory-started" && [ -f "$mark" ] && [ ! -L "$mark" ] && head -c 100 -- "$mark"
        """;

    private const string UnmarkScript = """rm -f -- "$(git -C "$1" rev-parse --absolute-git-dir)/factory-started" """;

    /// <summary>The folder beside the issue's worktree, which no stage clears with it.</summary>
    public static string Folder(Workspace w)
    {
        ArgumentNullException.ThrowIfNull(w);
        return w.Worktree + ".unfinished";
    }

    /// <summary>
    /// Marks the prepared worktree as one a run works in, from <paramref name="startSha"/>, right before the model
    /// starts. Returns a line for the log when it couldn't.
    /// </summary>
    public async Task<string?> BeginAsync(string box, Workspace w, string startSha, CancellationToken cancellationToken)
    {
        if (!PullRequests.IsSha(startSha))
        {
            throw new ArgumentException("the unfinished work needs the full commit the run started from");
        }

        var marked = await TryAsync(box, Script(MarkScript, "mark-started", startSha), w.Worktree, cancellationToken);
        return marked is { ExitCode: 0, TimedOut: false }
            ? null
            : $"the worktree couldn't be marked, so this run's work is lost if it is cut off: {SecretMasker.Mask(marked.Stderr.Trim())}";
    }

    /// <summary>
    /// Saves the work of a run that was cut off in this worktree: what it changed since it started, committed or
    /// not, and its notes. Called when a run gives no output, and before a stage clears the worktree. The mark
    /// goes only once the work is saved, so a sandbox that is stopping keeps it for later. Returns a line for the
    /// log, or null when no run was cut off here.
    /// </summary>
    public async Task<string?> RescueAsync(string box, Workspace w, CancellationToken cancellationToken)
    {
        var mark = await TryAsync(box, Script(ReadMarkScript, "read-started", w.Worktree), IncusAgentRunner.AgentHome, cancellationToken);
        // the agent could have written the mark: only two full hashes go on, as arguments
        if (mark is not { ExitCode: 0, TimedOut: false } || mark.Stdout.Trim().Split(' ') is not [var start, var tree] || !PullRequests.IsSha(start) || !PullRequests.IsSha(tree))
        {
            return null;
        }

        var folder = Folder(w);
        var saved = await TryAsync(box, Script(SaveScript, "save-unfinished", start, folder, tree), w.Worktree, cancellationToken);
        if (saved is { TimedOut: false, ExitCode: 0 or NothingLeft })
        {
            await EndAsync(box, w, cancellationToken);
            return saved.ExitCode == 0
                ? $"the work of the run that was cut off is kept in {folder} for the next run (ADR-178)"
                : "the run that was cut off left no change and no notes (ADR-178)";
        }

        return $"the work of the run that was cut off couldn't be kept: {SecretMasker.Mask(saved.Stderr.Trim())}";
    }

    /// <summary>The run's end is recorded: what is in the worktree is no unfinished work any more.</summary>
    public async Task EndAsync(string box, Workspace w, CancellationToken cancellationToken) =>
        await TryAsync(box, Script(UnmarkScript, "end-started", w.Worktree), IncusAgentRunner.AgentHome, cancellationToken);

    /// <summary>The saved work as untrusted input for the next run and the injection gate; null when there is none.</summary>
    public async Task<StageInput?> InputAsync(string box, Workspace w, CancellationToken cancellationToken)
    {
        var notes = await ReadAsync(box, $"{Folder(w)}/{NotesFile}", MaxNotes, cancellationToken);
        var patch = await ReadAsync(box, $"{Folder(w)}/{PatchFile}", MaxPatch, cancellationToken);
        if (notes is null && patch is null)
        {
            return null;
        }

        return new($"{w.Repo}#{w.Issue.ToString(CultureInfo.InvariantCulture)}: {Source}",
            $"## Its notes\n\n{notes ?? "(none)"}\n\n## Its changes ({PatchFile})\n\n{patch ?? "(none)"}\n");
    }

    /// <summary>Forgets the saved work: a run finished, or the injection gate stopped on it.</summary>
    public async Task DiscardAsync(string box, Workspace w, CancellationToken cancellationToken) =>
        await TryAsync(box, ["rm", "-rf", "--", Folder(w)], IncusAgentRunner.AgentHome, cancellationToken);

    private static string[] Script(string script, params string[] args) => ["sh", "-c", script.ReplaceLineEndings("\n"), .. args];

    private async Task<string?> ReadAsync(string box, string path, int max, CancellationToken cancellationToken)
    {
        // one byte more than is shown tells a cut file from a whole one
        var read = await TryAsync(box, ["head", "-c", (max + 1).ToString(CultureInfo.InvariantCulture), "--", path], IncusAgentRunner.AgentHome, cancellationToken);
        if (read.ExitCode != 0 || read.TimedOut || read.Stdout.Trim().Length == 0)
        {
            return null;
        }

        var text = read.Stdout.Length > max ? read.Stdout[..max] + "\n…(cut; the file holds the rest)" : read.Stdout.TrimEnd();
        return SecretMasker.Mask(text);
    }

    private async Task<AgentResult> TryAsync(string box, IReadOnlyList<string> command, string workingDirectory, CancellationToken cancellationToken)
    {
        try
        {
            return await sandbox.ExecAsync(box, command, workingDirectory, Timeout, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Win32Exception)
        {
            return new AgentResult(-1, "", ex.Message, false, TimeSpan.Zero);
        }
    }
}
