using System.Globalization;
using System.Text.Json;
using Factory.Core.GitHub;

namespace Factory.Core.Stages;

/// <summary>
/// The developer stage's check before anything runs (ADR-155): the first issue it builds on (its ADR-079 waits and
/// its plan dependencies) that is open on GitHub and not merged or deployed, or null. A run that finds one waits:
/// it doesn't start and doesn't escalate. GitHub is read now, so a run by hand is checked as the tick's is.
/// </summary>
public static class DependencyGate
{
    public static async Task<int?> BlockerAsync(IGh gh, string repo, int issue, IEnumerable<int> waits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gh);
        ArgumentNullException.ThrowIfNull(waits);
        foreach (var n in waits.Where(n => n != issue && n > 0).Distinct())
        {
            var number = n.ToString(CultureInfo.InvariantCulture);
            var view = await gh.RunAsync(repo, ["issue", "view", number, "--repo", repo, "--json", "state,labels"], null, cancellationToken);
            if (view.ExitCode != 0)
            {
                throw new InvalidOperationException($"gh issue view #{number} failed, so the developer can't tell whether it may start: {SecretMasker.Mask(view.Stderr.Trim())}");
            }

            try
            {
                using var doc = JsonDocument.Parse(view.Stdout);
                var open = !string.Equals(doc.RootElement.GetProperty("state").GetString(), "CLOSED", StringComparison.OrdinalIgnoreCase);
                var labels = doc.RootElement.GetProperty("labels").EnumerateArray().Select(l => l.GetProperty("name").GetString() ?? "").ToList();
                if (open && !new OpenIssue(n, labels).Statuses.Any(s => s is "merged" or "deployed"))
                {
                    return n;
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                throw new InvalidOperationException($"gh issue view returned no state for #{number}", ex);
            }
        }

        return null;
    }
}
