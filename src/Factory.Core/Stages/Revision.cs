using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using YamlDotNet.Serialization;

namespace Factory.Core.Stages;

/// <summary>One part of a Revision: its name and the sha256 of its canonical text.</summary>
public sealed record RevisionPart(string Name, string Sha256);

/// <summary>
/// One exact, hashed state of what shapes a role's run (ADR-041): <c>_common.md</c>, the role's
/// prompt, the skills it gets (in config order), its output schema, its block in models.yml (the
/// role, its provider, its tool set, the harness) and in budgets.yml (its timeout and run estimate,
/// the loops). Two runs with the same <see cref="Hash"/> had the same instructions and settings, so
/// their results can be compared; a changed hash says something in the factory changed.
/// </summary>
public sealed record Revision(string Hash, IReadOnlyList<RevisionPart> Parts)
{
    /// <summary>
    /// The Revision of a run of <paramref name="roleName"/> with these skills. Text is hashed with its
    /// line endings made LF and without a BOM; a YAML block as canonical JSON (keys sorted, values as
    /// written), so a comment or a re-indent of the config changes nothing, while any value does.
    /// </summary>
    public static Revision For(FactoryPaths paths, string roleName, IReadOnlyList<string> skills)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(skills);
        var models = Yaml(Path.Combine(paths.Config, "models.yml"));
        var budgets = Yaml(Path.Combine(paths.Config, "budgets.yml"));
        var role = Map(Map(models, "roles"), roleName)
            ?? throw new ArgumentException($"unknown role '{roleName}' in models.yml");

        var prompt = Scalar(role, "prompt") ?? throw new FormatException($"models.yml: role {roleName} has no prompt");
        var schema = Scalar(role, "schema");
        var provider = Scalar(role, "provider");
        var tools = Scalar(role, "tools");
        var budget = Scalar(role, "budget");

        var parts = new List<RevisionPart>
        {
            File("prompts/_common.md", Path.Combine(paths.Prompts, "_common.md")),
            File($"prompts/{prompt}", Path.Combine(paths.Prompts, prompt)),
        };
        parts.AddRange(skills.Select(s => File($"skills/{s}.md", Path.Combine(paths.Skills, s + ".md"))));
        parts.Add(schema is null ? new RevisionPart("schema", Sha("none")) : File($"schemas/{schema}", Path.Combine(paths.Schemas, schema)));
        parts.Add(new RevisionPart($"models.yml:{roleName}", Sha(Canonical(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["role"] = role,
            ["provider"] = provider is null ? null : Map(Map(models, "providers"), provider),
            ["tools"] = tools is null ? null : Get(Map(models, "tools"), tools),
            ["harness"] = Get(models, "harness"),
        }))));
        parts.Add(new RevisionPart($"budgets.yml:{budget}", Sha(Canonical(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["timeout_minutes"] = budget is null ? null : Get(Map(budgets, "timeouts_minutes"), budget),
            ["per_run_usd"] = budget is null ? null : Get(Map(budgets, "per_run_usd"), budget),
            ["loops"] = Get(budgets, "loops"),
        }))));

        // ADR-057: a role with MCP servers also ran with their config and the pinned tools of factory/design
        if (Get(role, "mcp") is List<object?> { Count: > 0 } mcp)
        {
            parts.Add(new RevisionPart("models.yml:mcp_servers", Sha(Canonical(mcp.Select(s => s?.ToString() ?? "")
                .ToDictionary(s => s, s => Get(Map(models, "mcp_servers"), s), StringComparer.Ordinal)))));
            parts.Add(File("design/package-lock.json", Path.Combine(paths.Root, "factory", "design", "package-lock.json")));
            parts.Add(File("design/screenshot.mjs", Path.Combine(paths.Root, "factory", "design", "screenshot.mjs")));
        }

        // the parts in their fixed order, one per line: the hash of the whole is the hash of this list
        var list = string.Concat(parts.Select(p => $"{p.Name} {p.Sha256}\n"));
        return new Revision(Sha(list), parts);
    }

    /// <summary>The first 12 characters of the hash: enough to tell revisions apart in a log line.</summary>
    public string Abbreviated => Hash[..12];

    /// <summary>sha256 of the text, lowercase hex, with line endings made LF and no BOM.</summary>
    public static string Sha(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var normal = text.TrimStart('﻿').ReplaceLineEndings("\n");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normal)));
    }

    /// <summary>A YAML value as canonical JSON: mappings with their keys in ordinal order, scalars as strings, no whitespace.</summary>
    public static string Canonical(object? value)
    {
        var sb = new StringBuilder();
        Write(sb, value);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, object? value)
    {
        switch (value)
        {
            case null:
                sb.Append("null");
                break;
            case IDictionary<object, object?> map:
                WriteMap(sb, map.Select(kv => (Convert.ToString(kv.Key, CultureInfo.InvariantCulture) ?? "", kv.Value)));
                break;
            case IDictionary<string, object?> map:
                WriteMap(sb, map.Select(kv => (kv.Key, kv.Value)));
                break;
            case IEnumerable<object?> list:
                sb.Append('[');
                var first = true;
                foreach (var item in list)
                {
                    if (!first)
                    {
                        sb.Append(',');
                    }

                    Write(sb, item);
                    first = false;
                }

                sb.Append(']');
                break;
            default:
                sb.Append(JsonSerializer.Serialize(Convert.ToString(value, CultureInfo.InvariantCulture)));
                break;
        }
    }

    private static void WriteMap(StringBuilder sb, IEnumerable<(string Key, object? Value)> entries)
    {
        sb.Append('{');
        var first = true;
        foreach (var (key, value) in entries.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (!first)
            {
                sb.Append(',');
            }

            sb.Append(JsonSerializer.Serialize(key)).Append(':');
            Write(sb, value);
            first = false;
        }

        sb.Append('}');
    }

    private static RevisionPart File(string name, string path) =>
        System.IO.File.Exists(path)
            ? new RevisionPart(name, Sha(System.IO.File.ReadAllText(path)))
            : throw new FileNotFoundException($"the Revision needs {path}");

    private static Dictionary<object, object?> Yaml(string path) =>
        new DeserializerBuilder().Build().Deserialize<Dictionary<object, object?>>(System.IO.File.ReadAllText(path))
        ?? throw new FormatException($"{path} is empty");

    private static object? Get(IDictionary<object, object?>? map, string key) =>
        map is not null && map.TryGetValue(key, out var value) ? value : null;

    private static IDictionary<object, object?>? Map(IDictionary<object, object?>? map, string key) =>
        Get(map, key) as IDictionary<object, object?>;

    private static string? Scalar(IDictionary<object, object?> map, string key) =>
        Get(map, key) is string s && s.Length > 0 ? s : null;
}

/// <summary>What else says which factory ran: its git HEAD (ADR-041).</summary>
public static class FactoryVersion
{
    /// <summary>`git rev-parse HEAD` in the factory's checkout, or null when git can't say.</summary>
    public static string? Sha(string root)
    {
        try
        {
            var start = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var arg in new[] { "-C", root, "rev-parse", "HEAD" })
            {
                start.ArgumentList.Add(arg);
            }

            using var git = Process.Start(start);
            if (git is null)
            {
                return null;
            }

            var sha = git.StandardOutput.ReadToEnd().Trim();
            git.WaitForExit(10_000);
            return git.HasExited && git.ExitCode == 0 && PullRequests.IsSha(sha) ? sha : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
