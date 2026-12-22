namespace Factory.Core.Stages;

/// <summary>
/// Token counts and Pi's cost estimate, summed over model calls (ADR-139). <c>InputTokens</c> is the whole
/// prompt, cache parts included. A part no call reported stays null.
/// </summary>
public sealed record PiUsage(long? InputTokens, long? OutputTokens, long? CacheReadTokens, long? CacheWriteTokens, double? CostUsd)
{
    public static readonly PiUsage None = new(null, null, null, null, null);

    /// <summary>
    /// The usage in fresh input tokens: a cache write weighs 1.25, a cache read 0.1, an output token 5. The
    /// API's price ratios, an approximation of how subscriptions count. Null when Pi reported no tokens.
    /// </summary>
    public double? Load
    {
        get
        {
            if (InputTokens is null && OutputTokens is null)
            {
                return null;
            }

            double read = CacheReadTokens ?? 0, write = CacheWriteTokens ?? 0;
            return Math.Max(0, (InputTokens ?? 0) - read - write) + (1.25 * write) + (0.1 * read) + (5.0 * (OutputTokens ?? 0));
        }
    }

    public PiUsage Plus(PiUsage other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new(Add(InputTokens, other.InputTokens), Add(OutputTokens, other.OutputTokens),
            Add(CacheReadTokens, other.CacheReadTokens), Add(CacheWriteTokens, other.CacheWriteTokens),
            CostUsd is null && other.CostUsd is null ? null : (CostUsd ?? 0) + (other.CostUsd ?? 0));
    }

    private static long? Add(long? a, long? b) => a is null && b is null ? null : (a ?? 0) + (b ?? 0);
}
