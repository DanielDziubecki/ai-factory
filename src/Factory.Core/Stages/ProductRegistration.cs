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

    /// <summary>
    /// Every registered product (each folder of products/ with a sandbox.env), by name. A registration
    /// that doesn't load, or that names a main repo another product already has (the repo is how the
    /// event log tells products apart), is left out and reported to <paramref name="onError"/>, so one
    /// broken folder never stops the others (ADR-060).
    /// </summary>
    public static IReadOnlyList<ProductRegistration> All(FactoryPaths paths, Action<string>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var result = new List<ProductRegistration>();
        if (!Directory.Exists(paths.Products))
        {
            return result;
        }

        foreach (var dir in Directory.GetDirectories(paths.Products).Order(StringComparer.Ordinal))
        {
            if (!File.Exists(Path.Combine(dir, "sandbox.env")))
            {
                continue;
            }

            try
            {
                var product = Load(paths, Path.GetFileName(dir));
                if (result.FirstOrDefault(p => p.IsMainRepo(product.MainRepo)) is { } taken)
                {
                    onError?.Invoke($"products/{product.Name}: its main repo {product.MainRepo} is already products/{taken.Name}'s; left out");
                    continue;
                }

                result.Add(product);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or IOException)
            {
                onError?.Invoke($"products/{Path.GetFileName(dir)}: {ex.Message}; left out");
            }
        }

        return result;
    }

    /// <summary>Whether a name can be a product's: lowercase letters, digits and -, as scripts/sandbox.sh checks it.</summary>
    public static bool IsValidName(string name) => name is not null && ProductName().IsMatch(name);

    /// <summary>Whether owner/name is a repository name the registration accepts.</summary>
    public static bool IsValidRepo(string repo) => repo is not null && RepoName().IsMatch(repo) && !repo.EndsWith("/.", StringComparison.Ordinal) && !repo.EndsWith("/..", StringComparison.Ordinal);

    [GeneratedRegex("^[a-z][a-z0-9-]{1,30}$")]
    private static partial Regex ProductName();

    [GeneratedRegex("^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?/[A-Za-z0-9_.][A-Za-z0-9_.-]*$")]
    private static partial Regex RepoName();
}
