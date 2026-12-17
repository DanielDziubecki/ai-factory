using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Core.GitHub;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Factory.Core.Stages;

/// <summary>One label of factory/config/labels.yml: its name, its color (six hex digits) and description.</summary>
public sealed partial record FactoryLabel(string Name, string Color, string Description)
{
    /// <summary>The labels of labels.yml; a label without a name or a six-digit color fails, as scripts/create-labels.sh fails.</summary>
    public static IReadOnlyList<FactoryLabel> Parse(string labelsYaml)
    {
        var dto = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build()
            .Deserialize<Dto>(labelsYaml);
        var labels = new List<FactoryLabel>();
        foreach (var l in dto?.Labels ?? [])
        {
            if (string.IsNullOrWhiteSpace(l.Name) || l.Color is null || !Hex().IsMatch(l.Color))
            {
                throw new FormatException($"labels.yml: a label needs a name and a six-digit color: {l.Name}");
            }

            labels.Add(new FactoryLabel(l.Name, l.Color.ToLowerInvariant(), l.Description ?? ""));
        }

        return labels;
    }

    [GeneratedRegex("^[0-9a-fA-F]{6}$")]
    private static partial Regex Hex();

    private sealed class Dto
    {
        public List<Item>? Labels { get; init; }
    }

    private sealed class Item
    {
        public string? Name { get; init; }
        public string? Color { get; init; }
        public string? Description { get; init; }
    }
}

/// <summary>What `factory product add` did, or would do: each line, and whether it stopped on a problem.</summary>
public sealed record ProductAddResult(bool Ok, IReadOnlyList<string> Lines, string? SandboxEnv);

/// <summary>
/// `factory product add NAME --repo OWNER/NAME` (ADR-060): registers a product the factory can run.
/// It checks, with the factory's own GitHub account, that the repo exists, has issues and isn't archived,
/// and that the account can push to it (it opens branches and PRs, and sets labels there); creates or
/// updates the labels of labels.yml in it; and writes products/NAME/sandbox.env, which Daniel merges by PR
/// (risk:high: it decides what a sandbox may reach). It never runs sudo: the sandbox itself is Daniel's
/// `sudo bash scripts/sandbox.sh create NAME`. Without apply it changes nothing and says what it would do.
/// No value reaches a shell: gh gets each one as an argument, the file holds checked values only.
/// </summary>
public sealed partial class ProductSetup(IGh gh)
{
    public async Task<ProductAddResult> AddAsync(FactoryPaths paths, string name, string repo, string? memory, string? disk,
        IReadOnlyList<FactoryLabel> labels, bool apply, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(labels);
        var lines = new List<string>();
        ProductAddResult Stop(string why)
        {
            lines.Add("refused: " + why);
            return new ProductAddResult(false, lines, null);
        }

        if (!ProductRegistration.IsValidName(name))
        {
            return Stop($"product names are lowercase letters, digits and -, 2 to 31 long, starting with a letter: {name}");
        }

        if (!ProductRegistration.IsValidRepo(repo))
        {
            return Stop($"--repo takes owner/name: {repo}");
        }

        if (memory is not null && !Memory().IsMatch(memory))
        {
            return Stop("--memory looks like 6GiB or 4096MiB");
        }

        if (disk is not null && !Disk().IsMatch(disk))
        {
            return Stop("--disk looks like 30GiB");
        }

        var folder = Path.Combine(paths.Products, name);
        if (Directory.Exists(folder))
        {
            return Stop($"products/{name} already exists");
        }

        if (ProductRegistration.All(paths).FirstOrDefault(p => p.IsMainRepo(repo)) is { } taken)
        {
            return Stop($"{repo} is already products/{taken.Name}'s main repo");
        }

        // the repo, as the factory's account sees it
        var view = await gh.RunAsync(repo, ["api", "repos/" + repo], null, cancellationToken);
        if (view.ExitCode != 0)
        {
            return Stop($"the factory's account can't read {repo} (does it exist, and is the account invited?): {SecretMasker.Mask(view.Stderr.Trim())}");
        }

        var (problem, notes) = CheckRepo(view.Stdout, repo);
        lines.AddRange(notes);
        if (problem is not null)
        {
            return Stop(problem);
        }

        // the labels, as scripts/create-labels.sh sets them: created, or updated to labels.yml's color and description
        var list = await gh.RunAsync(repo, ["label", "list", "--repo", repo, "--limit", "500", "--json", "name,color,description"], null, cancellationToken);
        if (list.ExitCode != 0)
        {
            return Stop($"gh label list failed: {SecretMasker.Mask(list.Stderr.Trim())}");
        }

        var have = Existing(list.Stdout);
        var changes = labels.Where(l => !have.TryGetValue(l.Name, out var h) || !string.Equals(h.Color, l.Color, StringComparison.OrdinalIgnoreCase) || h.Description != l.Description).ToList();
        foreach (var label in changes)
        {
            var what = have.ContainsKey(label.Name) ? "update" : "create";
            if (!apply)
            {
                lines.Add($"would {what} label {label.Name}");
                continue;
            }

            var made = await gh.RunAsync(repo, ["label", "create", label.Name, "--repo", repo, "--color", label.Color, "--description", label.Description, "--force"], null, cancellationToken);
            if (made.ExitCode != 0)
            {
                return Stop($"label {label.Name} wasn't set: {SecretMasker.Mask(made.Stderr.Trim())}");
            }

            lines.Add($"{what}d label {label.Name}");
        }

        lines.Add(changes.Count == 0 ? $"labels: all {Num(labels.Count)} already in {repo}" : $"labels: {Num(changes.Count)} of {Num(labels.Count)} {(apply ? "set" : "to set")} in {repo}");

        var env = SandboxEnv(name, repo, memory, disk);
        if (!apply)
        {
            lines.Add($"would write products/{name}/sandbox.env");
            return new ProductAddResult(true, lines, env);
        }

        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "sandbox.env"), env, cancellationToken);
        // read back as the tick and sandbox.sh will read it
        var loaded = ProductRegistration.Load(paths, name);
        lines.Add($"wrote products/{name}/sandbox.env (main repo {loaded.MainRepo})");
        return new ProductAddResult(true, lines, env);
    }

    /// <summary>The registration file: checked values only, so scripts/sandbox.sh and the tick read it as data.</summary>
    public static string SandboxEnv(string name, string repo, string? memory, string? disk)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"# {name}'s sandbox (scripts/sandbox.sh, ADR-011 and ADR-016), from `factory product add` (ADR-060).\n");
        sb.Append("# The product repo first; add more repos after it, space-separated.\n");
        sb.Append(CultureInfo.InvariantCulture, $"REPOS=\"{repo}\"\n");
        sb.Append(memory is null ? "# MEMORY=10GiB (the default)\n" : $"MEMORY={memory}\n");
        sb.Append(disk is null ? "# DISK=20GiB (the default)\n" : $"DISK={disk}\n");
        return sb.ToString();
    }

    /// <summary>
    /// What the factory needs of the repo, from `gh api repos/R`: it exists under that name, the account
    /// can push, issues are on, it isn't archived. A private repo is a note: the factory's repos are public (ADR-014).
    /// </summary>
    public static (string? Problem, IReadOnlyList<string> Notes) CheckRepo(string json, string repo)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var full = r.TryGetProperty("full_name", out var f) ? f.GetString() : null;
            if (!string.Equals(full, repo, StringComparison.OrdinalIgnoreCase))
            {
                return ($"GitHub names it {full ?? "nothing"}, not {repo} (renamed or moved?): register it under its name", []);
            }

            if (r.TryGetProperty("archived", out var archived) && archived.ValueKind == JsonValueKind.True)
            {
                return ($"{repo} is archived", []);
            }

            if (!r.TryGetProperty("has_issues", out var issues) || issues.ValueKind != JsonValueKind.True)
            {
                return ($"{repo} has issues turned off: the factory's tickets are issues", []);
            }

            var push = r.TryGetProperty("permissions", out var perms) && perms.ValueKind == JsonValueKind.Object
                && perms.TryGetProperty("push", out var p) && p.ValueKind == JsonValueKind.True;
            if (!push)
            {
                return ($"the factory's account can't push to {repo}: invite it with write access (scripts/bootstrap-product.sh --agent)", []);
            }

            var notes = new List<string> { $"{repo}: exists, issues on, the factory's account can push" };
            if (r.TryGetProperty("private", out var priv) && priv.ValueKind == JsonValueKind.True)
            {
                notes.Add($"note: {repo} is private; the factory's product repos are public (ADR-014)");
            }

            return (null, notes);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return ($"gh api gave no repository for {repo}", []);
        }
    }

    private static Dictionary<string, (string Color, string Description)> Existing(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var result = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
            foreach (var l in doc.RootElement.EnumerateArray())
            {
                result[l.GetProperty("name").GetString() ?? ""] = (l.GetProperty("color").GetString() ?? "", l.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "");
            }

            return result;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException("gh label list returned no label list", ex);
        }
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex("^[0-9]+(MiB|GiB)$")]
    private static partial Regex Memory();

    [GeneratedRegex("^[0-9]+GiB$")]
    private static partial Regex Disk();
}
