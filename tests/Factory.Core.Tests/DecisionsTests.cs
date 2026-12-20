using System.Globalization;
using System.Text.RegularExpressions;
using Factory.Core.Stages;

namespace Factory.Core.Tests;

/// <summary>ADR-121: from ADR-121 each decision is its own file, so open pull requests stop colliding at one file's end.</summary>
public sealed partial class DecisionsTests
{
    private static readonly FactoryPaths Paths = FactoryPaths.Discover(AppContext.BaseDirectory);
    private const int LastInOneFile = 120;

    [GeneratedRegex(@"^## ADR-(\d{3})\b", RegexOptions.Multiline)]
    private static partial Regex OldHeading();

    [GeneratedRegex(@"^ADR-(\d{3})-[a-z0-9]+(?:-[a-z0-9]+)*\.md$")]
    private static partial Regex FileName();

    [Fact]
    public void Docs_decisions_md_gains_no_adr_after_adr_120()
    {
        var text = File.ReadAllText(Path.Combine(Paths.Root, "docs", "DECISIONS.md"));
        var numbers = OldHeading().Matches(text).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();

        Assert.NotEmpty(numbers);
        Assert.All(numbers, n => Assert.True(n <= LastInOneFile, $"ADR-{n:000} belongs in docs/decisions/ as its own file (ADR-121)"));
    }

    [Fact]
    public void Each_file_in_docs_decisions_is_one_adr_named_after_its_heading()
    {
        var files = Directory.GetFiles(Path.Combine(Paths.Root, "docs", "decisions"), "*.md");

        Assert.NotEmpty(files);
        Assert.All(files, file =>
        {
            var name = FileName().Match(Path.GetFileName(file));
            Assert.True(name.Success, $"{Path.GetFileName(file)}: name it ADR-NNN-short-slug.md");
            var number = int.Parse(name.Groups[1].Value, CultureInfo.InvariantCulture);
            Assert.True(number > LastInOneFile, $"{Path.GetFileName(file)}: ADR-001 to ADR-120 stay in docs/DECISIONS.md");
            var lines = File.ReadAllLines(file);
            Assert.StartsWith($"# ADR-{number:000} ", lines[0], StringComparison.Ordinal);
            Assert.Contains(lines, l => l.StartsWith("Status: ", StringComparison.Ordinal));
        });
    }
}
