namespace Factory.Core.Stages;

/// <summary>
/// Reads a product's inputs from GitHub, not from the agent's checkout in the sandbox: the agent
/// can change its own copy, and a stage must read what is on main. Public repos only (ADR-014);
/// a private one needs the factory's GitHub App (Phase 2 step 3).
/// </summary>
public sealed class ProductSources(HttpClient http)
{
    public const string PlanPath = "docs/PRODUCT_PLAN.md";
    public const string AgentsPath = "AGENTS.md";

    /// <summary>The index of the product's own knowledge base (ADR-145): one short map per area of the code.</summary>
    public const string KnowledgePath = "docs/features/README.md";

    public async Task<StageInput> PlanAsync(ProductRegistration product, CancellationToken cancellationToken) =>
        await FileAsync(product, PlanPath, cancellationToken)
            ?? throw new InvalidOperationException($"couldn't read {PlanPath} from {product.MainRepo} main");

    /// <summary>What the product tells every agent that works on it: its rules, then the index of its knowledge base; only what it has.</summary>
    public async Task<IReadOnlyList<StageInput>> GuidesAsync(ProductRegistration product, CancellationToken cancellationToken)
    {
        var guides = new List<StageInput>();
        foreach (var path in new[] { AgentsPath, KnowledgePath })
        {
            if (await FileAsync(product, path, cancellationToken) is { } guide)
            {
                guides.Add(guide);
            }
        }

        return guides;
    }

    /// <summary>A file on main, or null when it doesn't exist.</summary>
    public async Task<StageInput?> FileAsync(ProductRegistration product, string path, CancellationToken cancellationToken)
    {
        var url = new Uri($"https://raw.githubusercontent.com/{product.MainRepo}/main/{path}");
        using var response = await http.GetAsync(url, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"couldn't read {path} from {product.MainRepo} main: HTTP {(int)response.StatusCode}");
        }

        return new StageInput($"{product.MainRepo}:{path}@main", await response.Content.ReadAsStringAsync(cancellationToken));
    }

    /// <summary>The paths of every file on main (RepoTree), so a stage names real files.</summary>
    public async Task<StageInput> FileListAsync(ProductRegistration product, CancellationToken cancellationToken)
    {
        var url = new Uri($"https://api.github.com/repos/{product.MainRepo}/git/trees/main?recursive=1");
        using var response = await http.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"couldn't list the files of {product.MainRepo} main: HTTP {(int)response.StatusCode}");
        }

        return new StageInput($"{product.MainRepo} file list@main", RepoTree.FileList(await response.Content.ReadAsStringAsync(cancellationToken)));
    }
}
