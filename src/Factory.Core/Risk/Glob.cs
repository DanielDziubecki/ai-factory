using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Factory.Core.Risk;

/// <summary>
/// Path globs anchored at the repository root, matched case-insensitively.
/// <c>**/</c> = zero or more directories, <c>**</c> = anything, <c>*</c> and <c>?</c> stay
/// within one segment, <c>{a,b}</c> = alternation (may contain an empty alternative).
/// </summary>
public static class Glob
{
    private static readonly ConcurrentDictionary<string, Regex> Cache = new(StringComparer.Ordinal);

    public static bool IsMatch(string path, string glob)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Cache.GetOrAdd(glob, ToRegex).IsMatch(path.Replace('\\', '/'));
    }

    internal static Regex ToRegex(string glob)
    {
        ArgumentNullException.ThrowIfNull(glob);
        var sb = new StringBuilder("^");
        var i = 0;
        while (i < glob.Length)
        {
            if (string.CompareOrdinal(glob, i, "**/", 0, 3) == 0)
            {
                sb.Append("(?:.*/)?");
                i += 3;
            }
            else if (string.CompareOrdinal(glob, i, "**", 0, 2) == 0)
            {
                sb.Append(".*");
                i += 2;
            }
            else if (glob[i] == '*')
            {
                sb.Append("[^/]*");
                i++;
            }
            else if (glob[i] == '?')
            {
                sb.Append("[^/]");
                i++;
            }
            else if (glob[i] == '{')
            {
                var end = glob.IndexOf('}', i);
                if (end < 0)
                {
                    throw new FormatException($"Unclosed brace in glob '{glob}'.");
                }

                var alternatives = glob[(i + 1)..end].Split(',').Select(Regex.Escape);
                sb.Append("(?:").Append(string.Join('|', alternatives)).Append(')');
                i = end + 1;
            }
            else
            {
                sb.Append(Regex.Escape(glob[i].ToString()));
                i++;
            }
        }

        sb.Append('$');
        return new Regex(
            sb.ToString(),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
            TimeSpan.FromMilliseconds(250));
    }
}
