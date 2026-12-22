namespace Factory.Core.Risk;

public sealed record RiskResult(RiskTier Tier, IReadOnlyList<string> Reasons, int Files, int ChangedLines)
{
    /// <summary>
    /// What gave the change its tier, for a person (ADR-140): only the reasons at <see cref="Tier"/>, each rule once
    /// with how many files it matched, and never a path. <see cref="Reasons"/> lists every file.
    /// </summary>
    public IReadOnlyList<string> Causes { get; init; } = [];
}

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
        var causes = new List<(RiskTier Tier, string Text, bool PerFile)>();
        var changedLines = changes.Sum(c => c.ChangedLines);

        void Raise(RiskTier t, string reason, string? rule = null)
        {
            causes.Add((t, rule ?? reason, rule is not null));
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
                Raise(rules.DefaultTier, $"{change.Path} (no rule matched, default)", "files no risk rule covers");
            }
            else
            {
                Raise(top.Tier, $"{change.Path} ({top.Reason ?? top.Glob})", top.Reason ?? top.Glob);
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

        return new RiskResult(tier, reasons, changes.Count, changedLines)
        {
            Causes = tier == RiskTier.Low ? [] : [.. causes.Where(c => c.Tier == tier).GroupBy(c => (c.Text, c.PerFile))
                .Select(g => g.Key.PerFile ? $"{g.Key.Text} ({g.Count()} file{(g.Count() == 1 ? "" : "s")})" : g.Key.Text)],
        };
    }
}
