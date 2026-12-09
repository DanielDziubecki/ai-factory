namespace Factory.Core.Stages;

/// <summary>
/// Where the factory's files are: config, prompts, schemas and product registrations. Found by
/// walking up from a starting folder to the one that holds factory/config/models.yml, so the
/// CLI works from anywhere inside an ai-factory checkout.
/// </summary>
public sealed record FactoryPaths(string Root)
{
    public string Config => Path.Combine(Root, "factory", "config");
    public string Prompts => Path.Combine(Root, "factory", "prompts");
    public string Schemas => Path.Combine(Root, "factory", "schemas");
    public string Skills => Path.Combine(Root, "factory", "skills");
    public string Products => Path.Combine(Root, "products");

    public static FactoryPaths Discover(string start)
    {
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "factory", "config", "models.yml")))
            {
                return new FactoryPaths(dir.FullName);
            }
        }

        throw new FileNotFoundException($"no ai-factory checkout (factory/config/models.yml) at or above {start}");
    }
}
