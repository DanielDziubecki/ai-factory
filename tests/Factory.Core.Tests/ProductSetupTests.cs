using Factory.Core.GitHub;
using Factory.Core.Stages;
using Xunit;

namespace Factory.Core.Tests;

// ADR-060: `factory product add` checks the repo with the factory's account, sets the labels and
// writes the registration; it changes nothing without apply, and never reaches a shell.

public sealed class ProductSetupTests : IDisposable
{
    private static readonly FactoryPaths Factory = FactoryPaths.Discover(AppContext.BaseDirectory);
    private readonly string _tmp = Directory.CreateTempSubdirectory("factory-product-add-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private FactoryPaths Root()
    {
        Directory.CreateDirectory(Path.Combine(_tmp, "factory", "config"));
        File.WriteAllText(Path.Combine(_tmp, "factory", "config", "models.yml"), "");
        Directory.CreateDirectory(Path.Combine(_tmp, "products", "job-radar"));
        File.WriteAllText(Path.Combine(_tmp, "products", "job-radar", "sandbox.env"), "REPOS=\"me/job-radar\"\n");
        return FactoryPaths.Discover(_tmp);
    }

    private static readonly IReadOnlyList<FactoryLabel> Labels =
    [
        new("status:proposed", "d4c5f9", "Suggested"),
        new("status:planned", "c5def5", "Accepted into backlog"),
        new("risk:high", "e99695", "Human approval required"),
    ];

    private const string Repo = """{"full_name":"me/shop","archived":false,"has_issues":true,"private":false,"permissions":{"admin":false,"push":true,"pull":true}}""";

    private sealed class Gh(string repo, string labels = "[]", bool failCreate = false) : IGh
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<AgentResult> RunAsync(string r, IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
        {
            Calls.Add(args);
            var answer = args switch
            {
                ["api", ..] => repo,
                ["label", "list", ..] => labels,
                ["label", "create", ..] when failCreate => "EXIT1:no permission",
                _ => "",
            };
            return Task.FromResult(answer.StartsWith("EXIT1:", StringComparison.Ordinal)
                ? new AgentResult(1, "", answer[6..], false, TimeSpan.Zero)
                : new AgentResult(0, answer, "", false, TimeSpan.Zero));
        }
    }

    private static Task<ProductAddResult> Add(Gh gh, FactoryPaths paths, string name = "shop", string repo = "me/shop", bool apply = true, string? memory = "6GiB", string? disk = null) =>
        new ProductSetup(gh).AddAsync(paths, name, repo, memory, disk, Labels, apply, CancellationToken.None);

    [Fact]
    public async Task It_checks_the_repo_sets_the_missing_labels_and_writes_the_registration()
    {
        var paths = Root();
        var gh = new Gh(Repo, """[{"name":"status:proposed","color":"D4C5F9","description":"Suggested"},{"name":"risk:high","color":"000000","description":"old"}]""");

        var result = await Add(gh, paths);

        Assert.True(result.Ok);
        var creates = gh.Calls.Where(c => c is ["label", "create", ..]).ToList();
        Assert.Equal(["status:planned", "risk:high"], creates.Select(c => c[2]));
        Assert.Equal(["label", "create", "risk:high", "--repo", "me/shop", "--color", "e99695", "--description", "Human approval required", "--force"], creates[1]);
        var product = ProductRegistration.Load(paths, "shop");
        Assert.Equal("me/shop", product.MainRepo);
        var env = File.ReadAllText(Path.Combine(paths.Products, "shop", "sandbox.env"));
        Assert.Contains("MEMORY=6GiB", env, StringComparison.Ordinal);
        Assert.Contains("# DISK=20GiB", env, StringComparison.Ordinal);
        Assert.Contains(result.Lines, l => l.Contains("created label status:planned", StringComparison.Ordinal));
        Assert.Contains(result.Lines, l => l.Contains("updated label risk:high", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_apply_it_changes_nothing()
    {
        var paths = Root();
        var gh = new Gh(Repo);

        var result = await Add(gh, paths, apply: false);

        Assert.True(result.Ok);
        Assert.DoesNotContain(gh.Calls, c => c is ["label", "create", ..]);
        Assert.False(Directory.Exists(Path.Combine(paths.Products, "shop")));
        Assert.Contains("REPOS=\"me/shop\"", result.SandboxEnv, StringComparison.Ordinal);
        Assert.Contains(result.Lines, l => l == "would write products/shop/sandbox.env");
    }

    [Theory]
    [InlineData("""{"full_name":"me/shop","archived":false,"has_issues":true,"permissions":{"push":false,"pull":true}}""", "can't push")]
    [InlineData("""{"full_name":"me/shop","archived":true,"has_issues":true,"permissions":{"push":true}}""", "archived")]
    [InlineData("""{"full_name":"me/shop","archived":false,"has_issues":false,"permissions":{"push":true}}""", "issues turned off")]
    [InlineData("""{"full_name":"me/shop-renamed","archived":false,"has_issues":true,"permissions":{"push":true}}""", "renamed")]
    [InlineData("""not json""", "no repository")]
    [InlineData("EXIT1:HTTP 404: Not Found", "can't read")]
    public async Task A_repo_the_factory_cant_work_in_is_refused_before_any_change(string repo, string why)
    {
        var paths = Root();
        var gh = new Gh(repo);

        var result = await Add(gh, paths);

        Assert.False(result.Ok);
        Assert.Contains(why, result.Lines[^1], StringComparison.Ordinal);
        Assert.DoesNotContain(gh.Calls, c => c is ["label", ..]);
        Assert.False(Directory.Exists(Path.Combine(paths.Products, "shop")));
    }

    [Theory]
    [InlineData("Shop", "me/shop", null, "product names")]
    [InlineData("job-radar", "me/other", null, "already exists")]
    [InlineData("radar2", "Me/Job-Radar", null, "already products/job-radar")]
    [InlineData("shop", "me/shop;rm -rf", null, "--repo")]
    [InlineData("shop", "me/..", null, "--repo")]
    [InlineData("shop", "me/shop", "lots", "--memory")]
    public async Task Bad_input_is_refused_before_github_is_asked(string name, string repo, string? memory, string why)
    {
        var gh = new Gh(Repo);

        var result = await Add(gh, Root(), name, repo, memory: memory ?? "6GiB");

        Assert.False(result.Ok);
        Assert.Contains(why, result.Lines[^1], StringComparison.Ordinal);
        Assert.Empty(gh.Calls);
    }

    [Fact]
    public async Task A_label_github_refuses_stops_before_the_registration()
    {
        var paths = Root();

        var result = await Add(new Gh(Repo, failCreate: true), paths);

        Assert.False(result.Ok);
        Assert.False(Directory.Exists(Path.Combine(paths.Products, "shop")));
    }

    [Fact]
    public void A_private_repo_is_a_note_not_a_refusal()
    {
        var (problem, notes) = ProductSetup.CheckRepo(Repo.Replace("\"private\":false", "\"private\":true", StringComparison.Ordinal), "Me/Shop");

        Assert.Null(problem);
        Assert.Contains(notes, n => n.Contains("ADR-014", StringComparison.Ordinal));
    }

    [Fact]
    public void The_factorys_labels_load_from_labels_yml()
    {
        var labels = FactoryLabel.Parse(File.ReadAllText(Path.Combine(Factory.Config, "labels.yml")));

        Assert.Contains(labels, l => l.Name == "status:needs-human" && l.Color == "b60205");
        Assert.All(labels, l => Assert.Matches("^[0-9a-f]{6}$", l.Color));
        Assert.Throws<FormatException>(() => FactoryLabel.Parse("labels:\n  - {name: \"x\", color: \"red\"}\n"));
    }
}
