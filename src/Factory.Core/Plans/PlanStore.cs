using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Factory.Core.Plans;

/// <summary>
/// A posted plan as the executor recorded it, and what `/approve` has created from it so far:
/// GitHub numbers by milestone and ticket key.
/// </summary>
public sealed class PlanRecord
{
    public required string Repo { get; init; }
    public required int Issue { get; init; }
    public required JsonObject Plan { get; init; }
    public Dictionary<string, int> Milestones { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> Tickets { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>
/// The validated plans the executor posted, one file per plan issue under the factory's state
/// folder on the VPS (outside every sandbox, ADR-017). `/approve` builds the tickets from this
/// record, never from the issue's text, which anyone who can edit the issue could change.
/// Writes replace the file whole, so a crash leaves the old record or the new one.
/// </summary>
public sealed partial class PlanStore(string directory)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
    };

    public string Directory { get; } = directory;

    /// <summary>Records a newly posted plan; refuses one that `/approve` couldn't build.</summary>
    public PlanRecord Create(string repo, int issue, JsonObject plan)
    {
        ApprovablePlan.Parse(plan);
        var record = new PlanRecord { Repo = repo, Issue = issue, Plan = (JsonObject)plan.DeepClone() };
        Save(record);
        return record;
    }

    /// <summary>The plan posted as this issue, or null when the issue isn't a plan the factory posted.</summary>
    public PlanRecord? Load(string repo, int issue)
    {
        var path = PathFor(repo, issue);
        if (!File.Exists(path))
        {
            return null;
        }

        var record = JsonSerializer.Deserialize<PlanRecord>(File.ReadAllText(path), Json)
            ?? throw new FormatException($"{path} holds no plan record");
        if (!string.Equals(record.Repo, repo, StringComparison.OrdinalIgnoreCase) || record.Issue != issue)
        {
            throw new FormatException($"{path} records another issue");
        }

        return record;
    }

    /// <summary>Every plan recorded for the repo, oldest issue first.</summary>
    public IReadOnlyList<PlanRecord> All(string repo)
    {
        var folder = System.IO.Path.GetDirectoryName(PathFor(repo, 1))!;
        if (!System.IO.Directory.Exists(folder))
        {
            return [];
        }

        return System.IO.Directory.EnumerateFiles(folder, "*.json")
            .Select(f => int.TryParse(System.IO.Path.GetFileNameWithoutExtension(f), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .Where(n => n > 0)
            .Order()
            .Select(n => Load(repo, n)!)
            .ToList();
    }

    /// <summary>The recorded plan that created this issue as a ticket, with the ticket's key, or null.</summary>
    public (PlanRecord Record, string Key)? TicketOf(string repo, int issue)
    {
        foreach (var record in All(repo))
        {
            foreach (var (key, number) in record.Tickets)
            {
                if (number == issue)
                {
                    return (record, key);
                }
            }
        }

        return null;
    }

    public void Save(PlanRecord record)
    {
        var path = PathFor(record.Repo, record.Issue);
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(record, Json));
        File.Move(temp, path, overwrite: true);
    }

    private string PathFor(string repo, int issue)
    {
        var match = RepoName().Match(repo);
        if (!match.Success || issue <= 0)
        {
            throw new ArgumentException("a plan record needs an owner/name repo and a positive issue number");
        }

        // GitHub names ignore case, so the folder does too
        return System.IO.Path.Combine(Directory, match.Groups["owner"].Value.ToLowerInvariant(), match.Groups["name"].Value.ToLowerInvariant(),
            issue.ToString(CultureInfo.InvariantCulture) + ".json");
    }

    // the repo name may not be "." or "..": it becomes a folder name
    [GeneratedRegex(@"^(?<owner>[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)/(?<name>(?!\.{1,2}$)[A-Za-z0-9_.][A-Za-z0-9_.-]*)$")]
    private static partial Regex RepoName();
}
