using System.Text.Json;
using Factory.Core.Stages;

namespace Factory.Core.Evals;

/// <summary>
/// Where a stage's answer key runs (ADR-051): a clone of the product repo of its own in the
/// sandbox (<c>~/evals/&lt;repo&gt;</c>), apart from the one the factory's stages use, and one
/// worktree rebuilt detached at the case's commit. The commit is fetched from main and from
/// GitHub's pull refs. A PR head that was replaced since is in neither: GitHub still gives it by its full SHA. The role's tools only
/// read (models.yml checks it for the roles with a key), so nothing is checked afterwards.
/// </summary>
public sealed class EvalCheckout(ISandbox sandbox)
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(5);

    public static string RepoDir(ProductRegistration product)
    {
        ArgumentNullException.ThrowIfNull(product);
        return $"{IncusAgentRunner.AgentHome}/evals/{product.RepoFolder}";
    }

    public static string Worktree(ProductRegistration product) => RepoDir(product) + "-work";

    /// <summary>Rebuilds the eval worktree at <paramref name="commit"/>; returns the full commit.</summary>
    public async Task<string> PrepareAsync(ProductRegistration product, string commit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(product);
        ArgumentNullException.ThrowIfNull(commit);
        if (commit.Length is < 7 or > 40 || !commit.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("a case's commit is 7–40 hex digits", nameof(commit));
        }

        var box = product.Sandbox;
        var repo = RepoDir(product);
        var work = Worktree(product);
        if ((await sandbox.ExecAsync(box, ["test", "-d", repo + "/.git"], IncusAgentRunner.AgentHome, GitTimeout, cancellationToken)).ExitCode != 0)
        {
            await RequireAsync(box, ["mkdir", "-p", "--", $"{IncusAgentRunner.AgentHome}/evals"], "making the evals folder", cancellationToken);
            await RequireAsync(box, ["git", "clone", "-q", "--no-checkout", CloneUrl(product), repo], "git clone for the evals", cancellationToken);
        }

        await RequireAsync(box, ["git", "-C", repo, "fetch", "-q", "--no-tags", "origin",
            "+refs/heads/main:refs/remotes/origin/main", "+refs/pull/*/head:refs/remotes/origin/pull/*"], "git fetch for the evals", cancellationToken);
        if (commit.Length == 40
            && (await sandbox.ExecAsync(box, ["git", "-C", repo, "cat-file", "-e", commit + "^{commit}"], IncusAgentRunner.AgentHome, GitTimeout, cancellationToken)).ExitCode != 0)
        {
            await RequireAsync(box, ["git", "-C", repo, "fetch", "-q", "--no-tags", "origin", commit], $"fetching commit {commit}", cancellationToken);
        }

        var full = (await RequireAsync(box, ["git", "-C", repo, "rev-parse", "--verify", "--quiet", commit + "^{commit}"],
            $"finding commit {commit}", cancellationToken)).Stdout.Trim();
        if (!PullRequests.IsSha(full))
        {
            throw new InvalidOperationException($"commit {commit} isn't in {product.MainRepo}");
        }

        await sandbox.ExecAsync(box, ["git", "-C", repo, "worktree", "remove", "--force", work], IncusAgentRunner.AgentHome, GitTimeout, cancellationToken);
        await WorktreeCleaner.ClearAsync(sandbox, box, work, "clearing the old eval worktree", GitTimeout, cancellationToken);
        await RequireAsync(box, ["git", "-C", repo, "worktree", "prune"], "git worktree prune", cancellationToken);
        await RequireAsync(box, ["git", "-C", repo, "worktree", "add", "-q", "--detach", work, full], "git worktree add", cancellationToken);
        var head = (await RequireAsync(box, ["git", "-C", work, "rev-parse", "HEAD"], "git rev-parse", cancellationToken)).Stdout.Trim();
        return head == full ? full : throw new InvalidOperationException("the eval worktree isn't at the case's commit");
    }

    /// <summary>The product's public clone URL; the main repo name is owner/name, checked by the registration.</summary>
    public static string CloneUrl(ProductRegistration product)
    {
        ArgumentNullException.ThrowIfNull(product);
        return $"https://github.com/{product.MainRepo}.git";
    }

    private async Task<AgentResult> RequireAsync(string box, IReadOnlyList<string> command, string what, CancellationToken cancellationToken)
    {
        var result = await sandbox.ExecAsync(box, command, IncusAgentRunner.AgentHome, GitTimeout, cancellationToken);
        return result.ExitCode == 0
            ? result
            : throw new InvalidOperationException($"{what} failed: {SecretMasker.Mask(result.Stderr.Trim())}");
    }
}

/// <summary>A stage run's file (runs/*.jsonl, ADR-041): who ran, on what, and the prompt it got.</summary>
public sealed record CapturedRun(string Product, int Issue, string Role, int Attempt, string Prompt)
{
    /// <summary>
    /// Reads a run file: its <c>factory_run</c> header and the first user message Pi recorded,
    /// which is the whole prompt the stage sent.
    /// </summary>
    public static CapturedRun Read(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        string? product = null, role = null, prompt = null;
        int issue = 0, attempt = 0;
        foreach (var line in lines)
        {
            JsonElement e;
            try
            {
                e = JsonDocument.Parse(line).RootElement.Clone();
            }
            catch (JsonException)
            {
                continue;
            }

            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("type", out var type))
            {
                continue;
            }

            if (type.ValueEquals("factory_run"))
            {
                product = e.TryGetProperty("product", out var p) ? p.GetString() : null;
                role = e.TryGetProperty("role", out var r) ? r.GetString() : null;
                issue = e.TryGetProperty("issue", out var i) && i.TryGetInt32(out var n) ? n : 0;
                attempt = e.TryGetProperty("attempt", out var a) && a.TryGetInt32(out var m) ? m : 0;
            }
            else if (prompt is null && type.ValueEquals("message_start")
                && e.TryGetProperty("message", out var msg) && msg.TryGetProperty("role", out var who) && who.ValueEquals("user")
                && msg.TryGetProperty("content", out var content))
            {
                prompt = content.ValueKind == JsonValueKind.String ? content.GetString()
                    : content.ValueKind == JsonValueKind.Array
                        ? string.Concat(content.EnumerateArray().Where(c => c.TryGetProperty("text", out _)).Select(c => c.GetProperty("text").GetString()))
                        : null;
            }
        }

        return product is { Length: > 0 } && role is { Length: > 0 } && issue > 0 && prompt is { Length: > 0 }
            ? new(product, issue, role, attempt, prompt)
            : throw new FormatException("not a stage run file: it needs a factory_run line with product, role and issue, and the prompt Pi recorded");
    }
}
