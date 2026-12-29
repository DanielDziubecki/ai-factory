using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Factory.Core.Stages;

/// <summary>One screen's picture at one size; before or after is null when there is none.</summary>
public sealed record AppScreen(string Name, string Size, bool Before, bool After);

/// <summary>The pictures the executor pushed for a PR: the commit that holds them, and what is in it.</summary>
public sealed record PushedScreens(string Commit, IReadOnlyList<AppScreen> Screens);

/// <summary>
/// Pictures of the finished app in the PR (ADR-173). The developer takes them with the factory's camera, before its first
/// change and after its last, into a folder beside the worktree. The executor takes them out as files, checks that each is a
/// small PNG with a name of its own pattern, and commits them outside the sandbox to a branch that holds nothing else.
/// Pictures inform; whatever goes wrong with them, the PR opens.
/// </summary>
public static partial class AppScreens
{
    /// <summary>The camera in the sandbox; developer.md names its script.</summary>
    public const string Folder = IncusAgentRunner.AgentHome + "/app-shots";
    public const string Script = "app-shot.sh";

    public const int MaxScreens = 6;
    public const int MaxBytes = 2 * 1024 * 1024;

    /// <summary>The files of factory/design the camera needs.</summary>
    public static readonly IReadOnlyList<string> Files = ["package.json", "package-lock.json", "app-shot.mjs", Script];

    private static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The folder beside the issue's worktree.</summary>
    public static string Taken(Workspace w)
    {
        ArgumentNullException.ThrowIfNull(w);
        return w.Worktree + ".screens";
    }

    /// <summary>The branch that holds the issue's pictures; a dot, which no ticket's own branch can have (<see cref="Workspace.Slug"/>).</summary>
    public static string Branch(int issue) => $"{Workspace.BranchPrefix}{issue.ToString(CultureInfo.InvariantCulture)}.screens";

    /// <summary>The pictures worth taking out, from the sandbox's list: names of the camera's pattern, the first few screens.</summary>
    public static IReadOnlyList<string> Wanted(string listing)
    {
        ArgumentNullException.ThrowIfNull(listing);
        var files = listing.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(f => Picture().IsMatch(f)).Order(StringComparer.Ordinal).ToList();
        var screens = files.Select(NameOf).Distinct(StringComparer.Ordinal).Take(MaxScreens).ToHashSet(StringComparer.Ordinal);
        return [.. files.Where(f => screens.Contains(NameOf(f)))];
    }

    public static bool IsPng(ReadOnlySpan<byte> file) => file.Length <= MaxBytes && file.StartsWith(Png);

    /// <summary>The screens in the kept files, without those whose picture didn't change.</summary>
    public static IReadOnlyList<AppScreen> Of(IReadOnlyDictionary<string, string> blobs)
    {
        ArgumentNullException.ThrowIfNull(blobs);
        return
        [
            .. blobs.Keys.Select(f => f[(f.IndexOf('/') + 1)..]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(f => (File: f, Before: blobs.GetValueOrDefault("before/" + f), After: blobs.GetValueOrDefault("after/" + f)))
                .Where(x => x.Before != x.After)
                .Select(x => new AppScreen(NameOf(x.File), x.File.EndsWith("-mobile.png", StringComparison.Ordinal) ? "mobile" : "desktop", x.Before is not null, x.After is not null)),
        ];
    }

    /// <summary>The pictures side by side, one row per screen and size.</summary>
    public static string Markdown(string repo, PushedScreens pushed)
    {
        ArgumentNullException.ThrowIfNull(pushed);
        var sb = new StringBuilder();
        sb.AppendLine("### Screens").AppendLine();
        sb.AppendLine("Taken by the developer from the running app, with made-up data.").AppendLine();
        sb.AppendLine("| Screen | Before | After |").AppendLine("| --- | --- | --- |");
        foreach (var s in pushed.Screens)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"| {s.Name}, {s.Size} | {Image(s, "before", s.Before, "not there before")} | {Image(s, "after", s.After, "not taken")} |");
        }

        return sb.ToString();

        string Image(AppScreen s, string when, bool there, string otherwise) => there
            ? $"<img alt=\"{s.Name} at {s.Size} size, {when}\" src=\"https://raw.githubusercontent.com/{repo}/{pushed.Commit}/{when}/{s.Name}-{s.Size}.png\" width=\"{(s.Size == "desktop" ? 380 : 180)}\">"
            : otherwise;
    }

    private static string NameOf(string file) => Picture().Match("after/" + file[(file.IndexOf('/') + 1)..]).Groups["name"].Value;

    [GeneratedRegex(@"\A(?:before|after)/(?<name>[a-z0-9][a-z0-9-]{0,39})-(?:desktop|mobile)\.png\z")]
    private static partial Regex Picture();
}

/// <summary>Puts the camera into a product's sandbox, and takes the pictures out of it (ADR-173).</summary>
public sealed class AppCamera(ISandbox sandbox, IGit git, string designFolder, string bareRoot)
{
    private static readonly TimeSpan Short = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Install = TimeSpan.FromMinutes(5);

    // installed once per version of the lock file: developers of several tickets share it, and `npm ci` empties the folder
    private const string InstallScript =
        "cd -- \"$1\" && if [ -d node_modules/playwright-core ] && cmp -s package-lock.json .installed; then exit 0; fi; "
        + "npm ci --ignore-scripts --omit=dev --omit=optional --no-audit --no-fund --loglevel=error && cp -- package-lock.json .installed";

    private const string WriteScript = "mkdir -p -- \"$(dirname -- \"$1\")\" && printf '%s' \"$2\" > \"$1.new\" && mv -- \"$1.new\" \"$1\"";

    /// <summary>
    /// Makes the camera ready and clears the last run's pictures. With <paramref name="keepBefore"/> the "before" pictures stay:
    /// that round's worktree isn't plain main, so new ones would show the change already. Returns why not, or null.
    /// </summary>
    public Task<string?> PrepareAsync(string box, Workspace w, bool keepBefore, CancellationToken cancellationToken) =>
        SandboxGit.SerialAsync(async () =>
        {
            try
            {
                var taken = AppScreens.Taken(w);
                if (keepBefore)
                {
                    await RequireAsync(box, ["rm", "-rf", "--", taken + "/after"], Short, "clearing the last pictures", cancellationToken);
                }
                else
                {
                    await WorktreeCleaner.ClearAsync(sandbox, box, taken, "clearing the last pictures", Short, cancellationToken);
                }

                foreach (var file in AppScreens.Files)
                {
                    var text = await File.ReadAllTextAsync(Path.Combine(designFolder, file), cancellationToken);
                    await WriteAsync(box, file, text.ReplaceLineEndings("\n"), cancellationToken);
                }

                await WriteAsync(box, "image", DesignTools.Image, cancellationToken);
                await RequireAsync(box, ["sh", "-c", InstallScript, "install", AppScreens.Folder], Install, "installing the camera", cancellationToken);
                await RequireAsync(box, ["docker", "image", "inspect", "--format", "{{.Id}}", DesignTools.Image], Short, "finding the Playwright image", cancellationToken);
                return null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                return ex.Message;
            }
        }, cancellationToken);

    /// <summary>
    /// The pictures as a commit in the executor's bare repository, with no parent and no other file, for the caller to push.
    /// Null without a usable one, or when anything fails.
    /// </summary>
    public async Task<PushedScreens?> CollectAsync(string box, Workspace w, string bareRepo, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(w);
        var taken = AppScreens.Taken(w);
        var local = Path.Combine(bareRoot, $"{w.Repo.Replace('/', '-')}-{w.Issue.ToString(CultureInfo.InvariantCulture)}.screens");
        var index = new Dictionary<string, string>
        {
            ["GIT_INDEX_FILE"] = Path.GetFullPath(local + ".index"),
            ["GIT_AUTHOR_NAME"] = "ai-factory",
            ["GIT_AUTHOR_EMAIL"] = "ai-factory@users.noreply.github.com",
            ["GIT_COMMITTER_NAME"] = "ai-factory",
            ["GIT_COMMITTER_EMAIL"] = "ai-factory@users.noreply.github.com",
        };
        try
        {
            // plain files only: a link could name anything else in the sandbox
            var list = await sandbox.ExecAsync(box, ["sh", "-c", "[ ! -d \"$1\" ] || find \"$1\" -type f -size \"-$2c\" -printf '%P\\0'", "list", taken, (AppScreens.MaxBytes + 1).ToString(CultureInfo.InvariantCulture)],
                IncusAgentRunner.AgentHome, Short, cancellationToken);
            var blobs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var file in list.ExitCode == 0 ? AppScreens.Wanted(list.Stdout) : [])
            {
                await sandbox.PullAsync(box, $"{taken}/{file}", local, cancellationToken);
                if (!AppScreens.IsPng(await File.ReadAllBytesAsync(local, cancellationToken)))
                {
                    continue;
                }

                blobs[file] = await GitAsync(["-C", bareRepo, "hash-object", "-w", "--no-filters", "--", Path.GetFullPath(local)], null, cancellationToken);
            }

            var screens = AppScreens.Of(blobs);
            if (screens.Count == 0)
            {
                return null;
            }

            File.Delete(index["GIT_INDEX_FILE"]);
            foreach (var (file, blob) in blobs)
            {
                await GitAsync(["-C", bareRepo, "update-index", "--add", "--cacheinfo", $"100644,{blob},{file}"], index, cancellationToken);
            }

            var tree = await GitAsync(["-C", bareRepo, "write-tree"], index, cancellationToken);
            var commit = await GitAsync(["-C", bareRepo, "commit-tree", tree, "-m", $"Screens for #{w.Issue.ToString(CultureInfo.InvariantCulture)} (ADR-173)"], index, cancellationToken);
            return PullRequests.IsSha(commit) ? new(commit, screens) : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            File.Delete(local);
            File.Delete(index["GIT_INDEX_FILE"]);
        }
    }

    private async Task<string> GitAsync(IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken)
    {
        var result = await git.RunAsync(args, environment, cancellationToken);
        return result.ExitCode == 0 ? result.Stdout.Trim() : throw new InvalidOperationException($"git {args[2]} failed: {SecretMasker.Mask(result.Stderr.Trim())}");
    }

    private Task WriteAsync(string box, string file, string text, CancellationToken cancellationToken) =>
        RequireAsync(box, ["sh", "-c", WriteScript, "write", $"{AppScreens.Folder}/{file}", text], Short, $"writing {file}", cancellationToken);

    private async Task RequireAsync(string box, IReadOnlyList<string> command, TimeSpan timeout, string what, CancellationToken cancellationToken)
    {
        var result = await sandbox.ExecAsync(box, command, IncusAgentRunner.AgentHome, timeout, cancellationToken);
        if (result.ExitCode != 0 || result.TimedOut)
        {
            var text = SecretMasker.Mask(result.Stderr + result.Stdout).Trim();
            throw new InvalidOperationException($"{what} failed: {(text.Length <= 500 ? text : text[^500..])}");
        }
    }
}
