using System.Text.RegularExpressions;

namespace Factory.Core.Stages;

/// <summary>
/// Masks things that look like secrets before text leaves the VPS (traces, events). A last line
/// of defence: secrets shouldn't be in prompts or answers at all.
/// </summary>
public static partial class SecretMasker
{
    public static string Mask(string text) => Secret().Replace(text, "[masked]");

    [GeneratedRegex(@"(sk-ant-[A-Za-z0-9_-]{10,}|sk-[A-Za-z0-9_-]{20,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|pk-lf-[A-Za-z0-9-]{8,}|sk-lf-[A-Za-z0-9-]{8,}|xox[baprs]-[A-Za-z0-9-]{10,}|eyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]+|Bearer\s+[A-Za-z0-9._~+/=-]{16,}|-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----)")]
    private static partial Regex Secret();
}
