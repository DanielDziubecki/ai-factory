using System.ComponentModel;
using System.Globalization;

namespace Factory.Core.Stages;

/// <summary>
/// What a developer run stopped at its time limit leaves for the next one (ADR-149): its changes as a
/// patch and the notes it kept, in a folder beside the worktree, inside the sandbox. The next run still
/// starts from a clean worktree on main; it gets them as untrusted input and decides what to take.
/// Nothing here ever fails a stage: without it the next run starts from zero, as it always could.
/// </summary>
public sealed class UnfinishedWork(ISandbox sandbox)
{
    /// <summary>How the input's source ends; developer.md names it.</summary>
    public const string Source = "unfinished work of an earlier run that hit its time limit";

    /// <summary>The run's own notes, in the worktree's git directory, where no commit or clean check sees them; developer.md names it.</summary>
    public const string NotesFile = "notes.md";

    /// <summary>The saved changes, in <see cref="Folder"/>; developer.md names it.</summary>
    public const string PatchFile = "work.patch";

    public const int MaxNotes = 6000;

    /// <summary>How much of the patch the input shows (the gate reads it too); the whole patch is in the file.</summary>
    public const int MaxPatch = 40_000;

    private const int NothingLeft = 4;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    // Its own index: a killed git can leave the worktree's index locked. The notes only as a plain file: a link
    // could point anywhere in the agent's home. A run that changed no file keeps the patch it was given.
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
        git diff --cached --binary --no-color --no-ext-diff --output="$new/work.patch" "$1"
        rm -f -- "$new/index" "$new/index.lock"
        notes="$(git rev-parse --absolute-git-dir)/notes.md"
        if [ -f "$notes" ] && [ ! -L "$notes" ]; then cp -- "$notes" "$new/notes.md"; fi
        find "$new" -type f -empty -delete
        if [ -z "$(ls -A "$new")" ]; then rmdir -- "$new"; exit 4; fi
        if [ ! -f "$new/work.patch" ] && [ -f "$2/work.patch" ]; then cp -- "$2/work.patch" "$new/work.patch"; fi
        rm -rf -- "$2"
        mv -- "$new" "$2"
        """;

    /// <summary>The folder beside the issue's worktree, which no stage clears with it.</summary>
    public static string Folder(Workspace w)
    {
        ArgumentNullException.ThrowIfNull(w);
        return w.Worktree + ".unfinished";
    }

    /// <summary>
    /// Saves what the stopped run changed since <paramref name="startSha"/>, committed or not, and its notes.
    /// Returns a line for the log.
    /// </summary>
    public async Task<string> SaveAsync(string box, Workspace w, string startSha, CancellationToken cancellationToken)
    {
        if (!PullRequests.IsSha(startSha))
        {
            throw new ArgumentException("the unfinished work needs the full commit the run started from");
        }

        var folder = Folder(w);
        var saved = await TryAsync(box, ["sh", "-c", SaveScript.ReplaceLineEndings("\n"), "save-unfinished", startSha, folder], w.Worktree, cancellationToken);
        return saved switch
        {
            { ExitCode: 0, TimedOut: false } => $"the stopped run's work is kept in {folder} for the next run (ADR-149)",
            { ExitCode: NothingLeft } => "the stopped run left no change and no notes (ADR-149)",
            _ => $"the stopped run's work couldn't be kept: {SecretMasker.Mask(saved.Stderr.Trim())}",
        };
    }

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
