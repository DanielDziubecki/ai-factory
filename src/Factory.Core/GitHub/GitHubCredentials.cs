using Factory.Core.Notify;

namespace Factory.Core.GitHub;

/// <summary>
/// The factory's GitHub identity (ADR-022): the agent account's token, held only by the executor
/// on the VPS, in ~/.config/factory/github.env (mode 600). The sandbox has no GitHub credentials.
/// A GitHub App's installation tokens replace this source when the factory serves a second product.
/// </summary>
public interface IGitHubTokenSource
{
    /// <summary>The account the token acts as, e.g. "ddagents-ai".</summary>
    string Login { get; }

    /// <summary>A token that may act on <paramref name="repo"/> ("owner/name").</summary>
    Task<string> TokenAsync(string repo, CancellationToken cancellationToken);
}

public sealed class FileTokenSource(string login, string token) : IGitHubTokenSource
{
    public string Login { get; } = login;

    public Task<string> TokenAsync(string repo, CancellationToken cancellationToken) => Task.FromResult(token);

    /// <summary>Reads github.env (GITHUB_TOKEN, GITHUB_LOGIN); null when the file doesn't exist.</summary>
    public static FileTokenSource? Load(string path)
    {
        var values = SecretFile.Read(path);
        if (values is null)
        {
            return null;
        }

        if (!values.TryGetValue("GITHUB_TOKEN", out var token) || token.Length < 20)
        {
            throw new InvalidOperationException($"{path} has no GITHUB_TOKEN (run scripts/setup-github.sh)");
        }

        if (!values.TryGetValue("GITHUB_LOGIN", out var login) || login.Length == 0)
        {
            throw new InvalidOperationException($"{path} has no GITHUB_LOGIN (run scripts/setup-github.sh)");
        }

        return new FileTokenSource(login, token);
    }
}
