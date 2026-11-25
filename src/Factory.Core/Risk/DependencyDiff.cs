using System.Text.RegularExpressions;

namespace Factory.Core.Risk;

/// <summary>
/// Finds NuGet packages that a diff introduces. Input: unified diff of *.csproj and
/// Directory.Packages.props files (e.g. <c>git diff base...head -- '*.csproj' '**/Directory.Packages.props'</c>).
/// A version bump shows up as a removed and an added line for the same package and is not "new".
/// </summary>
public static partial class DependencyDiff
{
    public static IReadOnlyList<string> AddedPackages(string unifiedDiff)
    {
        ArgumentNullException.ThrowIfNull(unifiedDiff);
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in unifiedDiff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal))
            {
                continue;
            }

            var target = line.StartsWith('+') ? added : line.StartsWith('-') ? removed : null;
            if (target is null)
            {
                continue;
            }

            foreach (Match m in PackageInclude().Matches(line))
            {
                target.Add(m.Groups["name"].Value);
            }
        }

        added.ExceptWith(removed);
        return added.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    [GeneratedRegex(
        @"<(?:PackageReference|PackageVersion|GlobalPackageReference)\b[^>]*?\b(?:Include|Update)\s*=\s*""(?<name>[^""]+)""",
        RegexOptions.IgnoreCase)]
    private static partial Regex PackageInclude();
}
