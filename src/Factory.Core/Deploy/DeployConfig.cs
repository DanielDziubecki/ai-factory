using System.Text.RegularExpressions;
using Factory.Core.Stages;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Factory.Core.Deploy;

/// <summary>One environment the factory deploys to: its Railway name and the public URL it answers on.</summary>
public sealed record DeployTarget(string Key, string RailwayEnvironment, Uri Url)
{
    /// <summary>The URL with <paramref name="path"/> on it (the health check's).</summary>
    public Uri At(string path) => new(Url, path);
}

/// <summary>
/// products/&lt;product&gt;/deploy.yml (ADR-062): which Railway services the factory deploys after a
/// merge, the staging environment and, when listed, the production one with their URLs, the health path
/// and the smoke command; without production, staging is where merged work goes live (ADR-092).
/// Written by Daniel and reviewed like every file in products/ (risk:high); no secrets, the tokens
/// live in ~/.config/factory/railway.env. Loading fails closed: an unknown key, a service or
/// environment name Railway wouldn't take, a URL that isn't https, a smoke command with
/// a shell in it, or a timeout of 0 is a FormatException, and the product isn't deployed.
/// </summary>
public sealed partial record DeployConfig(
    string Product, bool Enabled, IReadOnlyList<string> Services, DeployTarget Staging, DeployTarget? Production,
    string HealthPath, int HealthAttempts, TimeSpan HealthInterval, IReadOnlyList<string> SmokeCommand,
    TimeSpan DeployTimeout, TimeSpan SmokeTimeout)
{
    public const string FileName = "deploy.yml";

    /// <summary>The environment variable the smoke command reads the staging URL from.</summary>
    public const string BaseUrlVariable = "E2E_BASE_URL";

    /// <summary>The product's deploy config, or null when it has none: then nothing deploys it.</summary>
    public static DeployConfig? Load(FactoryPaths paths, string product)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var file = Path.Combine(paths.Products, product, FileName);
        return File.Exists(file) ? Parse(product, File.ReadAllText(file)) : null;
    }

    public static DeployConfig Parse(string product, string yaml)
    {
        Dto dto;
        try
        {
            dto = new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .Build()
                .Deserialize<Dto>(yaml) ?? throw Bad(product, "the file is empty");
        }
        catch (YamlDotNet.Core.YamlException ex)
        {
            throw Bad(product, ex.Message);
        }

        var services = dto.Railway?.Services ?? [];
        if (services.Count == 0)
        {
            throw Bad(product, "railway.services names no service");
        }

        foreach (var s in services)
        {
            if (!Name().IsMatch(s ?? ""))
            {
                throw Bad(product, $"'{s}' isn't a Railway service name (letters, digits, - and _)");
            }
        }

        if (services.Distinct(StringComparer.Ordinal).Count() != services.Count)
        {
            throw Bad(product, "railway.services names a service twice");
        }

        var staging = Target(product, "staging", dto.Environments?.Staging);
        // ADR-092: without environments.production the factory deploys to staging only, and staging is where the work goes live
        var production = dto.Environments?.Production is null ? null : Target(product, "production", dto.Environments.Production);
        if (production is not null && (staging.RailwayEnvironment == production.RailwayEnvironment || staging.Url == production.Url))
        {
            throw Bad(product, "staging and production must be different Railway environments with different URLs");
        }

        var health = dto.Health ?? new HealthDto();
        if (health.Path is not { } path || !HealthPathPattern().IsMatch(path))
        {
            throw Bad(product, "health.path must be a path like /health");
        }

        if (health.Attempts is < 1 or > 60 || health.IntervalSeconds is < 1 or > 300)
        {
            throw Bad(product, "health.attempts must be 1–60 and health.interval_seconds 1–300");
        }

        var smoke = dto.Smoke?.Command ?? [];
        if (smoke.Count == 0 || smoke.Any(a => string.IsNullOrWhiteSpace(a) || a.Any(char.IsControl)))
        {
            throw Bad(product, "smoke.command must be a list of arguments");
        }

        if (smoke[0] is "sh" or "bash" or "zsh" or "dash" or "/bin/sh" or "/bin/bash" or "env" || smoke.Any(a => a is "-c"))
        {
            throw Bad(product, "smoke.command runs one program with its arguments, not a shell");
        }

        var t = dto.TimeoutsMinutes ?? new TimeoutsDto();
        if (t.Deploy is < 1 or > 120 || t.Smoke is < 1 or > 60)
        {
            throw Bad(product, "timeouts_minutes.deploy must be 1–120 and timeouts_minutes.smoke 1–60");
        }

        return new DeployConfig(product, dto.Enabled, [.. services.Select(s => s!)], staging, production, path, health.Attempts,
            TimeSpan.FromSeconds(health.IntervalSeconds), [.. smoke], TimeSpan.FromMinutes(t.Deploy), TimeSpan.FromMinutes(t.Smoke));
    }

    private static DeployTarget Target(string product, string key, EnvironmentDto? dto)
    {
        if (dto is null)
        {
            throw Bad(product, $"environments.{key} is missing");
        }

        if (!Name().IsMatch(dto.RailwayEnvironment ?? ""))
        {
            throw Bad(product, $"environments.{key}.railway_environment isn't a Railway environment name");
        }

        if (!Uri.TryCreate(dto.Url, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps
            || url.AbsolutePath != "/" || url.Query.Length > 0 || url.Fragment.Length > 0 || url.UserInfo.Length > 0 || !Host().IsMatch(url.Host))
        {
            throw Bad(product, $"environments.{key}.url must be an https URL with only a host, like https://shop-staging.up.railway.app");
        }

        return new DeployTarget(key, dto.RailwayEnvironment!, url);
    }

    private static FormatException Bad(string product, string why) => new($"products/{product}/{FileName}: {why}");

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,62}$")]
    private static partial Regex Name();

    [GeneratedRegex("^(/[A-Za-z0-9._~-]+)+$")]
    private static partial Regex HealthPathPattern();

    [GeneratedRegex(@"^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$")]
    private static partial Regex Host();

    // YAML DTOs (mutable for the deserializer); an unknown key fails, so a typo never turns a brake off
    private sealed class Dto
    {
        public bool Enabled { get; set; }
        public RailwayDto? Railway { get; set; }
        public EnvironmentsDto? Environments { get; set; }
        public HealthDto? Health { get; set; }
        public SmokeDto? Smoke { get; set; }
        public TimeoutsDto? TimeoutsMinutes { get; set; }
    }

    private sealed class RailwayDto
    {
        public List<string?>? Services { get; set; }
    }

    private sealed class EnvironmentsDto
    {
        public EnvironmentDto? Staging { get; set; }
        public EnvironmentDto? Production { get; set; }
    }

    private sealed class EnvironmentDto
    {
        public string? RailwayEnvironment { get; set; }
        public string? Url { get; set; }
    }

    private sealed class HealthDto
    {
        public string? Path { get; set; }
        public int Attempts { get; set; } = 10;
        public int IntervalSeconds { get; set; } = 15;
    }

    private sealed class SmokeDto
    {
        public List<string>? Command { get; set; }
    }

    private sealed class TimeoutsDto
    {
        public int Deploy { get; set; } = 20;
        public int Smoke { get; set; } = 10;
    }
}
