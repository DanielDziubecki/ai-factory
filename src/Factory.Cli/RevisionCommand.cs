using Factory.Core.Stages;

namespace Factory.Cli;

/// <summary>
/// factory revision [--role ROLE] [--labels L1,L2] [--root DIR]
///
/// The Revision of each role (ADR-041): one sha256 over what shapes its run, so a run's event, its
/// trace and its run file can be compared with what the factory holds now. Without --role, one line
/// per role; with it, the hash and each part's own hash. --labels are the issue's labels, which pick a
/// role's conditional skills (ADR-028); without them, only the skills every run gets.
/// </summary>
public static class RevisionCommand
{
    public static int Run(Dictionary<string, string> o)
    {
        var paths = FactoryPaths.Discover(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var models = ModelsConfig.Load(Path.Combine(paths.Config, "models.yml"));
        IReadOnlyCollection<string> labels = o.TryGetValue("labels", out var l)
            ? [.. l.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
            : [];
        var sha = FactoryVersion.Sha(paths.Root);
        Console.WriteLine($"factory_sha: {sha ?? "unknown"}");
        if (o.TryGetValue("role", out var name))
        {
            var (role, _, _) = models.Resolve(name);
            var revision = Revision.For(paths, name, role.SkillsFor(labels));
            Console.WriteLine($"{name}: {revision.Hash}");
            foreach (var part in revision.Parts)
            {
                Console.WriteLine($"  {part.Sha256[..12]}  {part.Name}");
            }

            return 0;
        }

        foreach (var (roleName, role) in models.Roles.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            Console.WriteLine($"{roleName}: {Revision.For(paths, roleName, role.SkillsFor(labels)).Hash}");
        }

        return 0;
    }
}
