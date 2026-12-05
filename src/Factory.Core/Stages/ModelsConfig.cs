using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Factory.Core.Stages;

/// <summary>factory/config/models.yml: the harness, the providers and which role uses which.</summary>
public sealed class ModelsConfig
{
    public HarnessConfig Harness { get; init; } = new();
    public Dictionary<string, ProviderConfig> Providers { get; init; } = [];
    public Dictionary<string, RoleConfig> Roles { get; init; } = [];

    public static ModelsConfig Load(string path) => Parse(File.ReadAllText(path));

    public static ModelsConfig Parse(string yaml)
    {
        var config = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build()
            .Deserialize<ModelsConfig>(yaml) ?? throw new FormatException("models.yml is empty");
        foreach (var (name, role) in config.Roles)
        {
            if (!config.Providers.ContainsKey(role.Provider))
            {
                throw new FormatException($"models.yml: role {name} uses unknown provider '{role.Provider}'");
            }
        }

        return config;
    }

    /// <summary>The role, its provider, and the model as Pi names it (provider/model).</summary>
    public (RoleConfig Role, ProviderConfig Provider, string Model) Resolve(string roleName)
    {
        if (!Roles.TryGetValue(roleName, out var role))
        {
            throw new ArgumentException($"unknown role '{roleName}' (known: {string.Join(", ", Roles.Keys.Order(StringComparer.Ordinal))})");
        }

        var provider = Providers[role.Provider];
        if (string.IsNullOrWhiteSpace(provider.Model))
        {
            throw new FormatException($"models.yml: provider {role.Provider} has no model");
        }

        return (role, provider, $"{provider.Provider}/{provider.Model}");
    }
}

public sealed class HarnessConfig
{
    public string Cli { get; init; } = "pi";
    public List<string> Headless { get; init; } = [];
    public List<string> Isolation { get; init; } = [];
    public string NoToolsFlag { get; init; } = "--no-tools";
}

public sealed class ProviderConfig
{
    public string Provider { get; init; } = "";
    public string? Model { get; init; }
}

public sealed class RoleConfig
{
    public string Provider { get; init; } = "";
    public string Prompt { get; init; } = "";
    public string? Schema { get; init; }
    public string Budget { get; init; } = "";

    /// <summary>`plan` or `issue`: what the stage reads.</summary>
    public string Input { get; init; } = "issue";
}
