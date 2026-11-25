using System.Globalization;
using System.Text.RegularExpressions;

namespace Factory.Core.Risk;

public sealed record FileChange(string Path, int Added, int Deleted, bool IsBinary = false, bool IsDeletedFile = false)
{
    public int ChangedLines => Added + Deleted;
}

/// <summary>Parses <c>git diff --numstat</c> output. Renames resolve to the new path.</summary>
public static partial class Numstat
{
    public static IReadOnlyList<FileChange> Parse(string text, IEnumerable<string>? deletedPaths = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var deleted = new HashSet<string>(deletedPaths ?? [], StringComparer.Ordinal);
        var result = new List<FileChange>();

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var parts = line.Split('\t', 3);
            if (parts.Length < 3)
            {
                throw new FormatException($"Bad numstat line: '{line}'.");
            }

            var path = ResolveRename(parts[2]);
            var binary = parts[0] == "-" || parts[1] == "-";
            result.Add(new FileChange(
                path,
                binary ? 0 : int.Parse(parts[0], CultureInfo.InvariantCulture),
                binary ? 0 : int.Parse(parts[1], CultureInfo.InvariantCulture),
                binary,
                deleted.Contains(path)));
        }

        return result;
    }

    internal static string ResolveRename(string path)
    {
        // "dir/{old => new}/file" or "old => new"
        var m = BraceRename().Match(path);
        if (m.Success)
        {
            var joined = m.Groups["pre"].Value + m.Groups["new"].Value + m.Groups["post"].Value;
            return MultiSlash().Replace(joined, "/");
        }

        var arrow = path.IndexOf(" => ", StringComparison.Ordinal);
        return arrow >= 0 ? path[(arrow + 4)..] : path;
    }

    [GeneratedRegex(@"^(?<pre>.*)\{(?<old>.*) => (?<new>.*)\}(?<post>.*)$")]
    private static partial Regex BraceRename();

    [GeneratedRegex("/{2,}")]
    private static partial Regex MultiSlash();
}
