using System.Text.RegularExpressions;

namespace Factory.Core.Stages;

/// <summary>
/// A product as the factory knows it: products/&lt;name&gt;/sandbox.env, read as data (never run),
/// the same rules as scripts/sandbox.sh. The sandbox is named after the product; its first repo
/// is the product repo.
/// </summary>
public sealed partial record ProductRegistration(string Name, IReadOnlyList<string> Repos)
{
    public string Sandbox => Name;
    public string MainRepo => Repos.Count > 0 ? Repos[0] : throw new FormatException($"products/{Name}/sandbox.env lists no REPOS");
    public string RepoFolder => MainRepo[(MainRepo.IndexOf('/', StringComparison.Ordinal) + 1)..];

    /// <summary>Whether owner/name is this product's main repo. GitHub names ignore case.</summary>
    public bool IsMainRepo(string repo) => string.Equals(MainRepo, repo, StringComparison.OrdinalIgnoreCase);

    public static ProductRegistration Load(FactoryPaths paths, string name)
    {
        if (!ProductName().IsMatch(name))
        {
            throw new ArgumentException($"product names are lowercase letters, digits and -: {name}");
        }

        var file = Path.Combine(paths.Products, name, "sandbox.env");
        if (!File.Exists(file))
        {
            throw new FileNotFoundException($"no {file}: the product isn't registered (products/README.md)");
        }

        var repos = new List<string>();
        foreach (var raw in File.ReadAllLines(file))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var eq = line.IndexOf('=', StringComparison.Ordinal);
            var key = eq < 0 ? line : line[..eq];
            var value = eq < 0 ? "" : line[(eq + 1)..].Trim('"');
            switch (key)
            {
                case "REPOS":
                    foreach (var repo in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (!RepoName().IsMatch(repo))
                        {
                            throw new FormatException($"{file}: REPOS holds owner/name pairs, not {repo}");
                        }

                        repos.Add(repo);
                    }

                    break;
                case "MEMORY" or "DISK":
                    break;
                default:
                    throw new FormatException($"{file}: unknown key {key}");
            }
        }

        return new ProductRegistration(name, repos);
    }

    [GeneratedRegex("^[a-z][a-z0-9-]{1,30}$")]
    private static partial Regex ProductName();

    [GeneratedRegex("^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?/[A-Za-z0-9_.][A-Za-z0-9_.-]*$")]
    private static partial Regex RepoName();
}
