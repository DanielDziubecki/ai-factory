using System.Text.RegularExpressions;

namespace Factory.Core.Stages;

/// <summary>
/// Clears one of the factory's own work folders in a product's sandbox before a stage rebuilds it
/// (ADR-162). The agent removes it first, as it always did; only when that fails (a product's tool,
/// such as Playwright in Docker, left a root-owned file there) does a fixed script remove it as
/// root. Only a direct, well-named child of <c>~/work</c> or <c>~/evals</c> is ever cleared, and the
/// root script never follows a symlink: a symlinked parent stops it, a symlinked child goes as a link.
/// </summary>
public static partial class WorktreeCleaner
{
    /// <summary>The folders whose direct children are the factory's own: worktrees, bundles, the deploy and eval checkouts.</summary>
    public static readonly IReadOnlyList<string> Parents = [$"{IncusAgentRunner.AgentHome}/work", $"{IncusAgentRunner.AgentHome}/evals"];

    /// <summary>
    /// Run as <c>sh -c Script sh &lt;parent&gt; &lt;name&gt;</c>: the parent and the name are arguments, never
    /// part of the script. It stops unless the parent, resolved, is exactly the parent asked for.
    /// </summary>
    public const string Script = "cd -- \"$1\" || exit 1; [ \"$(pwd -P)\" = \"$1\" ] || { echo \"refusing: $1 is not a real folder\" >&2; exit 1; }; exec rm -rf --one-file-system -- \"./$2\"";

    /// <summary>The command the root step runs for <paramref name="path"/>; throws for a path the factory doesn't own.</summary>
    public static IReadOnlyList<string> RootCommand(string path)
    {
        var (parent, name) = Split(path);
        return ["sh", "-c", Script, "sh", parent, name];
    }

    /// <summary>
    /// Removes <paramref name="path"/> as the agent, and as root only when that fails; throws
    /// "<paramref name="what"/> failed: …" with the root step's masked stderr when both fail.
    /// </summary>
    public static async Task ClearAsync(ISandbox sandbox, string box, string path, string what, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        var root = RootCommand(path);
        var agent = await sandbox.ExecAsync(box, ["rm", "-rf", "--", path], IncusAgentRunner.AgentHome, timeout, cancellationToken);
        if (agent.ExitCode == 0)
        {
            return;
        }

        var result = await sandbox.ExecAsRootAsync(box, root, timeout, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"{what} failed: {Tail(SecretMasker.Mask(result.Stderr))}");
        }
    }

    private static (string Parent, string Name) Split(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var slash = path.LastIndexOf('/');
        var parent = slash > 0 ? path[..slash] : "";
        var name = path[(slash + 1)..];
        return Parents.Contains(parent, StringComparer.Ordinal) && name is not ("." or "..") && Name().IsMatch(name)
            ? (parent, name)
            : throw new ArgumentException($"not one of the factory's work folders (a direct child of {string.Join(" or ", Parents)}): {path}", nameof(path));
    }

    private static string Tail(string text) => text.Length <= 500 ? text.Trim() : text[^500..].Trim();

    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex Name();
}
