namespace Factory.Core.Stages;

/// <summary>
/// Reads a product's inputs from GitHub, not from the agent's checkout in the sandbox: the agent
/// can change its own copy, and a stage must read what is on main. Public repos only (ADR-014);
/// a private one needs the factory's GitHub App (Phase 2 step 3).
/// </summary>
public sealed class ProductSources(HttpClient http)
{
    public const string PlanPath = "docs/PRODUCT_PLAN.md";

    public async Task<StageInput> PlanAsync(ProductRegistration product, CancellationToken cancellationToken)
    {
        var url = new Uri($"https://raw.githubusercontent.com/{product.MainRepo}/main/{PlanPath}");
        using var response = await http.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"couldn't read {PlanPath} from {product.MainRepo} main: HTTP {(int)response.StatusCode}");
        }

        return new StageInput($"{product.MainRepo}:{PlanPath}@main", await response.Content.ReadAsStringAsync(cancellationToken));
    }
}
