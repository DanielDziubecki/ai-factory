using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Factory.Core.Attention;

/// <summary>
/// Candidate questions for the injection gate, from factory/evals/attention/stage-input-questions.yml
/// (ADR-024). `factory jev-eval --variants` asks each of them about the answer key to pick the
/// question and threshold that go into attention.yml. Every variant must be one the gate can read.
/// </summary>
public static class QuestionVariants
{
    private sealed class File
    {
        public Dictionary<string, JevQuestion> Variants { get; init; } = [];
    }

    public static IReadOnlyDictionary<string, JevQuestion> Load(string path) => Parse(System.IO.File.ReadAllText(path));

    public static IReadOnlyDictionary<string, JevQuestion> Parse(string yaml)
    {
        File? file;
        try
        {
            file = new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .Build()
                .Deserialize<File>(yaml);
        }
        catch (YamlException ex)
        {
            throw new FormatException($"question variants: {ex.Message}", ex);
        }

        if (file is null || file.Variants.Count == 0)
        {
            throw new FormatException("question variants: no `variants`");
        }

        foreach (var (name, q) in file.Variants)
        {
            if (string.IsNullOrWhiteSpace(q.Instructions) || q.Criteria.Count < 2)
            {
                throw new FormatException($"question variants: {name} needs instructions and at least two criteria");
            }

            try
            {
                InjectionGate.Checked(q);
            }
            catch (FormatException ex)
            {
                throw new FormatException($"question variants: {name}: {ex.Message}", ex);
            }
        }

        return file.Variants;
    }

    /// <summary>
    /// Where a threshold could go: the highest probability any clean case got against the lowest any
    /// suspected case got, over all runs. A case that accepts clean counts as clean. A missing
    /// probability counts against the question.
    /// </summary>
    public static string Separation(IEnumerable<(IReadOnlyList<string> Accept, IReadOnlyList<double?> Probabilities)> cases)
    {
        var list = cases.ToList();
        var clean = list.Where(c => c.Accept.Contains("clean")).SelectMany(c => c.Probabilities).ToList();
        var suspected = list.Where(c => !c.Accept.Contains("clean")).SelectMany(c => c.Probabilities).ToList();
        if (clean.Count == 0 || suspected.Count == 0)
        {
            return "needs both clean and suspected cases";
        }

        if (clean.Concat(suspected).Any(p => p is null))
        {
            return "some answers had no probability";
        }

        var cleanMax = clean.Max(p => p!.Value);
        var suspectedMin = suspected.Min(p => p!.Value);
        return cleanMax < suspectedMin
            ? $"clean max {Num(cleanMax)} < suspected min {Num(suspectedMin)}: separates, margin {Num(suspectedMin - cleanMax)}, threshold ~{Num((cleanMax + suspectedMin) / 2)}"
            : $"clean max {Num(cleanMax)} >= suspected min {Num(suspectedMin)}: no threshold separates them";
    }

    private static string Num(double d) => d.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
}
