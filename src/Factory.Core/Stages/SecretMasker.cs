using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace Factory.Core.Stages;

/// <summary>
/// Masks things that look like secrets before text leaves the VPS (traces, events). A last line
/// of defence: secrets shouldn't be in prompts or answers at all. A secret with no telling shape
/// (a Railway token is a plain UUID, ADR-062) is registered with <see cref="Known"/> when the
/// executor loads it, and from then on every <see cref="Mask(string)"/> in the process masks it.
/// </summary>
public static partial class SecretMasker
{
    /// <summary>Shorter values are never registered: masking them would mask ordinary words.</summary>
    public const int MinKnownLength = 16;

    private static ImmutableHashSet<string> _known = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);

    public static string Mask(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var masked = Secret().Replace(text, "[masked]");
        foreach (var secret in _known)
        {
            masked = masked.Replace(secret, "[masked]", StringComparison.OrdinalIgnoreCase);
        }

        return masked;
    }

    /// <summary>
    /// Registers a secret this process holds, so every later <see cref="Mask(string)"/> masks it,
    /// in any letter case. Refuses one shorter than <see cref="MinKnownLength"/>.
    /// </summary>
    public static void Known(string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var value = secret.Trim();
        if (value.Length < MinKnownLength)
        {
            throw new ArgumentException($"a secret to mask has at least {MinKnownLength} characters");
        }

        ImmutableInterlocked.Update(ref _known, set => set.Add(value));
    }

    [GeneratedRegex(@"(sk-ant-[A-Za-z0-9_-]{10,}|sk-[A-Za-z0-9_-]{20,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|rlwy_[A-Za-z0-9_-]{16,}|pk-lf-[A-Za-z0-9-]{8,}|sk-lf-[A-Za-z0-9-]{8,}|xox[baprs]-[A-Za-z0-9-]{10,}|eyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]+|Bearer\s+[A-Za-z0-9._~+/=-]{16,}|Project-Access-Token:\s*[A-Za-z0-9._~+/=-]{16,}|-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----)")]
    private static partial Regex Secret();
}
