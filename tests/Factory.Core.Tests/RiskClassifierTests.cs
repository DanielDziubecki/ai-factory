using Factory.Core.Risk;

namespace Factory.Core.Tests;

public class GlobTests
{
    [Theory]
    [InlineData(".github/workflows/ci.yml", ".github/**", true)]
    [InlineData("src/Api/Auth/LoginEndpoint.cs", "**/auth/**", true)]          // case-insensitive
    [InlineData("Auth/Token.cs", "**/auth/**", true)]                           // **/ matches zero dirs
    [InlineData("src/Authors.cs", "**/auth/**", false)]
    [InlineData("docs/a/b.md", "docs/**", true)]
    [InlineData("README.md", "**/*.md", true)]
    [InlineData("src/x/README.md", "**/*.md", true)]
    [InlineData("src/Program.cs", "*.cs", false)]                              // anchored: use **/*.cs
    [InlineData("Program.cs", "*.cs", true)]
    [InlineData("api/openapi.yaml", "**/openapi*.{yml,yaml,json}", true)]
    [InlineData("api/openapi.toml", "**/openapi*.{yml,yaml,json}", false)]
    [InlineData("deploy/docker-compose.prod.yml", "**/{docker-,}compose*.{yml,yaml}", true)]
    [InlineData("compose.yaml", "**/{docker-,}compose*.{yml,yaml}", true)]
    [InlineData(@"src\Api\Auth\X.cs", "**/auth/**", true)]                      // backslashes normalized
    public void Matches(string path, string glob, bool expected) =>
        Assert.Equal(expected, Glob.IsMatch(path, glob));

    [Fact]
    public void Unclosed_brace_throws() =>
        Assert.Throws<FormatException>(() => Glob.IsMatch("a", "{a,b"));
}

public class RiskClassifierTests
{
    private static readonly RiskRules Rules =
        RiskRules.Load(Path.Combine(AppContext.BaseDirectory, "risk-rules.yml"));

    private static FileChange F(string path, int added = 5, int deleted = 0, bool deletedFile = false) =>
        new(path, added, deleted, IsDeletedFile: deletedFile);

    private static RiskTier Tier(params FileChange[] changes) => RiskClassifier.Classify(changes, Rules).Tier;

    [Fact] public void Docs_only_is_low() => Assert.Equal(RiskTier.Low, Tier(F("docs/guide.md"), F("README.md")));

    [Fact] public void Tests_only_is_low() => Assert.Equal(RiskTier.Low, Tier(F("tests/Api.Tests/OrderTests.cs", 40)));

    [Fact] public void Plain_code_change_is_default_medium() => Assert.Equal(RiskTier.Medium, Tier(F("src/Api/Orders/OrderService.cs", 20)));

    [Fact]
    public void Workflow_change_is_high()
    {
        var r = RiskClassifier.Classify([F(".github/workflows/ci.yml", 1, 1)], Rules);
        Assert.Equal(RiskTier.High, r.Tier);
        Assert.Contains(r.Reasons, x => x.Contains("workflow", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("AGENTS.md")]                     // also matches **/*.md (low) → highest wins
    [InlineData("CLAUDE.md")]
    [InlineData(".mcp.json")]
    [InlineData(".claude/settings.json")]
    [InlineData("factory/config/risk-rules.yml")]
    [InlineData("factory/sandbox/allowlist.txt")]
    [InlineData("scripts/sandbox.sh")]
    [InlineData("tests/scripts/test_sandbox.sh")]  // also matches tests/** (low) → highest wins
    [InlineData("products/shop/allowlist.txt")]
    [InlineData("products/README.md")]           // also matches **/*.md (low) → highest wins
    [InlineData("Directory.Build.props")]
    [InlineData("src/Directory.Build.props")]
    [InlineData(".editorconfig")]
    public void Brakes_and_agent_config_are_high(string path) => Assert.Equal(RiskTier.High, Tier(F(path, 1)));

    [Theory]
    [InlineData("src/Infrastructure/Migrations/20261125_AddUsers.cs")]  // EF Core casing
    [InlineData("src/Api/Authorization/Policies.cs")]
    [InlineData("src/Api/appsettings.Production.json")]
    [InlineData("infra/main.tf")]
    [InlineData("src/JobRadar.Core/Prompts/rank-offer.md")]                 // case-insensitive
    [InlineData("src/JobRadar.Core/Redaction/SpanRedactor.cs")]
    [InlineData("src/JobRadar.Worker/Ingestion/JustJoinSource.cs")]
    public void Sensitive_areas_are_high(string path) => Assert.Equal(RiskTier.High, Tier(F(path, 10)));

    [Fact] public void Csproj_inside_tests_is_medium() => Assert.Equal(RiskTier.Medium, Tier(F("tests/Api.Tests/Api.Tests.csproj", 1)));

    [Fact] public void Large_docs_change_is_raised_by_size() => Assert.Equal(RiskTier.High, Tier(F("docs/big.md", 900)));

    [Fact] public void Medium_size_change() => Assert.Equal(RiskTier.Medium, Tier(F("docs/a.md", 400)));

    [Fact]
    public void The_causes_name_only_the_rules_at_the_tier_once_each_and_no_path()
    {
        var r = RiskClassifier.Classify(
            [F("design/issue-9/mockup/index.html", 1457), F("src/Api/Auth/Login.cs"), F("src/Api/Auth/Session.cs"), F("src/Api/Orders.cs", 200), F("docs/a.md")],
            Rules, addedDependencies: ["Some.Package"]);

        Assert.Equal(["authentication/authorization (2 files)", "very large change (1672 changed lines)", "new dependencies: Some.Package"], r.Causes);
    }

    [Fact]
    public void Files_no_rule_names_are_one_cause_and_a_low_change_has_none()
    {
        Assert.Equal(["files no risk rule covers (2 files)"], RiskClassifier.Classify([F("src/a.go"), F("src/b.go")], Rules).Causes);
        Assert.Empty(RiskClassifier.Classify([F("docs/a.md")], Rules).Causes);
        Assert.Empty(RiskClassifier.Classify([], Rules).Causes);
    }

    [Fact]
    public void Llm_can_raise()
    {
        var r = RiskClassifier.Classify([F("docs/a.md")], Rules, llmTier: RiskTier.High);
        Assert.Equal(RiskTier.High, r.Tier);
        Assert.Contains(r.Reasons, x => x.Contains("model review", StringComparison.Ordinal));
    }

    [Fact]
    public void Llm_cannot_lower() =>
        Assert.Equal(RiskTier.High, RiskClassifier.Classify([F(".github/workflows/ci.yml")], Rules, llmTier: RiskTier.Low).Tier);

    [Fact]
    public void New_dependency_is_high() =>
        Assert.Equal(RiskTier.High, RiskClassifier.Classify([F("src/Api/Api.csproj", 1)], Rules, addedDependencies: ["Newtonsoft.Json"]).Tier);

    [Fact] public void Lockfile_only_is_medium() => Assert.Equal(RiskTier.Medium, Tier(F("src/Api/packages.lock.json", 50, 40)));

    [Fact]
    public void Deleting_many_files_is_at_least_medium() =>
        Assert.Equal(RiskTier.Medium, Tier(F("docs/a.md", 0, 5, true), F("docs/b.md", 0, 5, true), F("docs/c.md", 0, 5, true)));

    [Fact] public void Empty_diff_is_low() => Assert.Equal(RiskTier.Low, RiskClassifier.Classify([], Rules).Tier);

    [Fact]
    public void Rename_into_sensitive_dir_uses_new_path() =>
        Assert.Equal(RiskTier.High, RiskClassifier.Classify(Numstat.Parse("1\t0\tsrc/{Utils => Auth}/Token.cs\n"), Rules).Tier);

    [Fact] public void Unknown_tier_is_rejected() => Assert.Throws<FormatException>(() => RiskTierExtensions.Parse("critical"));
}

public class NumstatTests
{
    [Fact]
    public void Parses_renames_and_binaries()
    {
        const string text = "10\t2\tsrc/a.cs\n-\t-\tassets/logo.png\n3\t1\tsrc/{Old => New}/B.cs\n1\t0\tx.cs => y.cs\n";
        var changes = Numstat.Parse(text);
        Assert.Equal(["src/a.cs", "assets/logo.png", "src/New/B.cs", "y.cs"], changes.Select(c => c.Path));
        Assert.True(changes[1].IsBinary);
        Assert.Equal(0, changes[1].Added);
        Assert.Equal(12, changes[0].ChangedLines);
    }

    [Fact]
    public void Marks_deleted_files() =>
        Assert.True(Numstat.Parse("0\t9\tdocs/old.md\n", ["docs/old.md"])[0].IsDeletedFile);

    [Fact]
    public void Bad_line_throws() => Assert.Throws<FormatException>(() => Numstat.Parse("garbage\n"));
}

public class DependencyDiffTests
{
    [Fact]
    public void Finds_new_package_and_ignores_version_bump()
    {
        const string diff = """
            diff --git a/Directory.Packages.props b/Directory.Packages.props
            --- a/Directory.Packages.props
            +++ b/Directory.Packages.props
            @@ -3,4 +3,5 @@
            -    <PackageVersion Include="Polly" Version="8.4.0" />
            +    <PackageVersion Include="Polly" Version="8.5.0" />
            +    <PackageVersion Include="Newtonsoft.Json" Version="13.0.3" />
            diff --git a/src/Api/Api.csproj b/src/Api/Api.csproj
            +    <PackageReference Include="Serilog" />
                 <PackageReference Include="Dapper" />
            """;
        Assert.Equal(["Newtonsoft.Json", "Serilog"], DependencyDiff.AddedPackages(diff));
    }

    [Fact]
    public void Removed_package_is_not_new() =>
        Assert.Empty(DependencyDiff.AddedPackages("-    <PackageReference Include=\"Dapper\" />\n"));
}
