using System.Text.RegularExpressions;

namespace Factory.Core.GitHub;

/// <summary>
/// Which of the given logins have write access to a repository, as GitHub's API says now
/// (`gh api repos/R/collaborators/LOGIN/permission`): admin, maintain or write. They could change
/// labels or push to main anyway, so the injection gate doesn't read what they wrote (ADR-027);
/// the factory's own account is one of them. Fails closed: an error, an unknown answer or a login
/// that isn't a GitHub login counts as untrusted.
/// </summary>
public static partial class RepoWriters
{
    private static readonly HashSet<string> Writers = new(StringComparer.Ordinal) { "admin", "maintain", "write" };

    public static async Task<IReadOnlySet<string>> AmongAsync(IGh gh, string repo, IEnumerable<string> logins, CancellationToken cancellationToken)
    {
        var trusted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var login in logins.Distinct(StringComparer.Ordinal).Where(l => GitHubLogin().IsMatch(l) && l != "ghost"))
        {
            var answer = await gh.RunAsync(repo, ["api", $"repos/{repo}/collaborators/{login}/permission", "--jq", ".permission"], null, cancellationToken);
            if (answer.ExitCode == 0 && Writers.Contains(answer.Stdout.Trim()))
            {
                trusted.Add(login);
            }
        }

        return trusted;
    }

    // GitHub logins: letters, digits and single hyphens, at most 39 characters; bots end in [bot] and are never trusted here
    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$")]
    private static partial Regex GitHubLogin();
}
