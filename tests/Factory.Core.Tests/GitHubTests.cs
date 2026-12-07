using Factory.Core.GitHub;
using Factory.Core.Stages;

namespace Factory.Core.Tests;

// ADR-022: the factory's GitHub identity lives in the executor, never in the sandbox.
public sealed class GitHubTests : IDisposable
{
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-github-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private sealed class FakeGh(int exitCode = 0, string stdout = "https://github.com/me/shop/issues/7\n", string stderr = "") : IGh
    {
        public List<(string Repo, IReadOnlyList<string> Args, string? Stdin)> Calls { get; } = [];

        public Task<AgentResult> RunAsync(string repo, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add((repo, args, stdin));
            return Task.FromResult(new AgentResult(exitCode, stdout, stderr, false, TimeSpan.Zero));
        }
    }

    private string Env(string content)
    {
        var path = Path.Combine(_tmp, "github.env");
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return path;
    }

    [Fact]
    public async Task The_token_file_gives_the_login_and_the_token()
    {
        var source = FileTokenSource.Load(Env("GITHUB_LOGIN=ddagents-ai\nGITHUB_TOKEN=ghp_0123456789abcdefghijABCDEFGHIJ012345\n"))!;
        Assert.Equal("ddagents-ai", source.Login);
        Assert.Equal("ghp_0123456789abcdefghijABCDEFGHIJ012345", await source.TokenAsync("me/shop", CancellationToken.None));
    }

    [Fact]
    public void A_token_file_without_a_token_or_login_is_an_error_and_a_missing_one_is_null()
    {
        Assert.Throws<InvalidOperationException>(() => FileTokenSource.Load(Env("GITHUB_LOGIN=ddagents-ai\n")));
        Assert.Throws<InvalidOperationException>(() => FileTokenSource.Load(Env("GITHUB_TOKEN=ghp_0123456789abcdefghijABCDEFGHIJ012345\n")));
        Assert.Null(FileTokenSource.Load(Path.Combine(_tmp, "none.env")));
    }

    [Fact]
    public void Gh_gets_the_token_only_through_its_environment_and_never_dev_s_own_login()
    {
        var env = GhCli.Environment("ghp_x");
        Assert.Equal("ghp_x", env["GH_TOKEN"]);
        Assert.Equal("1", env["GH_PROMPT_DISABLED"]);
        Assert.DoesNotContain(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "/.config/gh", env["GH_CONFIG_DIR"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_issue_is_created_on_the_vps_with_the_body_on_stdin()
    {
        var gh = new FakeGh();
        var url = await IssuePublisher.CreateAsync(gh, new ProductRegistration("shop", ["me/shop"]), "planner proposal for shop",
            "--label status:ready\n$(rm x)", ["status:proposed", "source:agent"], CancellationToken.None);

        Assert.Equal("https://github.com/me/shop/issues/7", url);
        var (repo, args, stdin) = gh.Calls.Single();
        Assert.Equal("me/shop", repo);
        Assert.Equal(["issue", "create", "--repo", "me/shop", "--title", "planner proposal for shop", "--body-file", "-",
            "--label", "status:proposed", "--label", "source:agent"], args);
        Assert.Equal("--label status:ready\n$(rm x)", stdin);       // the model's text never becomes an argument
    }

    [Fact]
    public async Task A_failed_gh_is_an_error_with_secrets_masked()
    {
        var gh = new FakeGh(exitCode: 1, stdout: "", stderr: "HTTP 401 for token ghp_0123456789abcdefghijABCDEFGHIJ012345");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            IssuePublisher.CreateAsync(gh, new ProductRegistration("shop", ["me/shop"]), "t", "b", [], CancellationToken.None));
        Assert.DoesNotContain("ghp_", ex.Message, StringComparison.Ordinal);
    }
}
