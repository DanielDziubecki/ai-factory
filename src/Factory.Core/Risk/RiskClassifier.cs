namespace Factory.Core.Risk;

public sealed record RiskResult(RiskTier Tier, IReadOnlyList<string> Reasons, int Files, int ChangedLines);

/// <summary>
/// Deterministic risk classification (ADR-003).
/// Final tier = max(path tiers, size tier, deletions, new dependencies, llm tier).
/// A model-provided tier can only raise the result, never lower it.
/// </summary>
public static class RiskClassifier
{
    public static RiskResult Classify(
        IReadOnlyList<FileChange> changes,
        RiskRules rules,
        RiskTier? llmTier = null,
        IEnumerable<string>? addedDependencies = null)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(rules);

        var tier = RiskTier.Low;
        var reasons = new List<string>();
        var changedLines = changes.Sum(c => c.ChangedLines);

        void Raise(RiskTier t, string reason)
        {
            tier = RiskTierExtensions.Max(tier, t);
            if (t > RiskTier.Low)
            {
                reasons.Add($"{t.ToLabel()}: {reason}");
            }
        }

        if (changes.Count == 0)
        {
            return new RiskResult(RiskTier.Low, ["low: empty diff"], 0, 0);
        }

        foreach (var change in changes)
        {
            var top = rules.PathRules
                .Where(r => Glob.IsMatch(change.Path, r.Glob))
                .OrderByDescending(r => r.Tier)
                .FirstOrDefault();

            if (top is null)
            {
                Raise(rules.DefaultTier, $"{change.Path} (no rule matched, default)");
            }
            else
            {
                Raise(top.Tier, $"{change.Path} ({top.Reason ?? top.Glob})");
            }
        }

        var sizeRule = rules.SizeRules.FirstOrDefault(r => r.MaxChangedLines is null || changedLines <= r.MaxChangedLines);
        if (sizeRule is not null)
        {
            Raise(sizeRule.Tier, $"{sizeRule.Reason ?? "change size"} ({changedLines} changed lines)");
        }

        var deletedCount = changes.Count(c => c.IsDeletedFile);
        if (rules.DeletedFilesMediumThreshold is { } threshold && deletedCount >= threshold)
        {
            Raise(RiskTier.Medium, $"{deletedCount} files deleted");
        }

        var deps = (addedDependencies ?? []).Where(d => !string.IsNullOrWhiteSpace(d)).Order(StringComparer.Ordinal).ToList();
        if (deps.Count > 0)
        {
            Raise(rules.NewDependencyTier, "new dependencies: " + string.Join(", ", deps));
        }

        if (llmTier is { } llm)
        {
            Raise(llm, "raised by model review");
        }

        if (reasons.Count == 0)
        {
            reasons.Add("low: only low-risk files, small change");
        }

        return new RiskResult(tier, reasons, changes.Count, changedLines);
    }
}
