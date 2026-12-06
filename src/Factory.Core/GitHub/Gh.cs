using Factory.Core.Stages;

namespace Factory.Core.GitHub;

/// <summary>Runs the GitHub CLI for one repo; the seam the tests replace.</summary>
public interface IGh
{
    Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken);
}

/// <summary>
/// `gh` on the VPS, outside every sandbox, with the factory's token in GH_TOKEN for this one
/// process (ADR-022). The user's own `gh` login, if any, is never used.
/// </summary>
public sealed class GhCli(IGitHubTokenSource tokens) : IGh
{
    public async Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
    {
        var token = await tokens.TokenAsync(repo, cancellationToken);
        return await IncusAgentRunner.Run("gh", args, TimeSpan.FromMinutes(2), cancellationToken, stdin, Environment(token));
    }

    /// <summary>GH_TOKEN wins over any stored login; its own config dir (not /tmp: gh aliases there could run commands) keeps dev's settings out.</summary>
    public static IReadOnlyDictionary<string, string> Environment(string token) => new Dictionary<string, string>
    {
        ["GH_TOKEN"] = token,
        ["GH_CONFIG_DIR"] = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".local", "state", "factory", "gh"),
        ["GH_PROMPT_DISABLED"] = "1",
        ["GH_NO_UPDATE_NOTIFIER"] = "1",
    };
}
