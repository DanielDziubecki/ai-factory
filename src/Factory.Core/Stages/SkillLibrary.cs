using System.Text.RegularExpressions;

namespace Factory.Core.Stages;

/// <summary>A skill's name and the text that goes into the prompt (its body, without the provenance header).</summary>
public sealed record Skill(string Name, string Text);

/// <summary>
/// The vendored skills in factory/skills (ADR-028). Each file starts with a header between `---`
/// lines that names its upstream `source` (a link pinned to the commit), the `commit` and the
/// `license`; the header stays out of the prompt. The executor picks the skills, never the model.
/// </summary>
public static partial class SkillLibrary
{
    private static readonly string[] Required = ["source", "commit", "license"];

    /// <summary>The skills a run of <paramref name="role"/> gets for these labels, read from <paramref name="skillsDir"/>, in config order.</summary>
    public static IReadOnlyList<Skill> For(string skillsDir, RoleConfig role, IReadOnlyCollection<string> labels) =>
        [.. role.SkillsFor(labels).Select(name => Read(skillsDir, name))];

    public static Skill Read(string skillsDir, string name)
    {
        var path = Path.Combine(skillsDir, name + ".md");
        if (!File.Exists(path))
        {
            throw new FormatException($"skill '{name}' has no file {path}");
        }

        var text = File.ReadAllText(path).ReplaceLineEndings("\n");
        _ = Header(text, name);
        var end = text.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        return new Skill(name, text[(end + 5)..].Trim());
    }

    /// <summary>The provenance header's fields; a FormatException when it's missing or lacks source, commit or license.</summary>
    public static IReadOnlyDictionary<string, string> Header(string text, string name = "skill")
    {
        text = text.ReplaceLineEndings("\n");
        var end = text.StartsWith("---\n", StringComparison.Ordinal) ? text.IndexOf("\n---\n", 4, StringComparison.Ordinal) : -1;
        if (end < 0)
        {
            throw new FormatException($"{name}: no header between --- lines naming its source, commit and license (ADR-028)");
        }

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text[4..end].Split('\n'))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0)
            {
                fields[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }

        var missing = Required.Where(k => string.IsNullOrEmpty(fields.GetValueOrDefault(k))).ToList();
        if (missing.Count > 0)
        {
            throw new FormatException($"{name}: the header has no {string.Join(", ", missing)} (ADR-028)");
        }

        return fields;
    }

    /// <summary>Checks a role's skills at load: names, conditions, duplicates, and with a folder, each file and its header.</summary>
    internal static void Check(string role, IReadOnlyList<SkillConfig> skills, string? skillsDir)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var skill in skills)
        {
            // a name is a file name in factory/skills: no path, no surprises
            if (!NamePattern().IsMatch(skill.Name))
            {
                throw new FormatException($"models.yml: role {role} has skill '{skill.Name}'; a skill name is lowercase letters, digits and dashes");
            }

            if (!seen.Add(skill.Name))
            {
                throw new FormatException($"models.yml: role {role} lists skill {skill.Name} twice");
            }

            if (skill.When is { } when)
            {
                if (when.Count == 0)
                {
                    throw new FormatException($"models.yml: role {role}, skill {skill.Name} has an empty `when`");
                }

                foreach (var (key, value) in when)
                {
                    if (!SkillConfig.ConditionKeys.Contains(key))
                    {
                        throw new FormatException($"models.yml: role {role}, skill {skill.Name} has unknown condition '{key}' (known: {string.Join(", ", SkillConfig.ConditionKeys)})");
                    }

                    if (string.IsNullOrWhiteSpace(value))
                    {
                        throw new FormatException($"models.yml: role {role}, skill {skill.Name} has an empty `{key}` condition");
                    }
                }
            }

            if (skillsDir is not null)
            {
                try
                {
                    _ = Read(skillsDir, skill.Name);
                }
                catch (FormatException ex)
                {
                    throw new FormatException($"models.yml: role {role}: {ex.Message}", ex);
                }
            }
        }
    }

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex NamePattern();
}
