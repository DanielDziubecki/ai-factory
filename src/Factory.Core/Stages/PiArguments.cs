namespace Factory.Core.Stages;

/// <summary>
/// Pi's command line for a stage: headless JSON mode, nothing loaded implicitly (ADR-010), the
/// role's model, no tools unless the role needs them, and the prompt as the last argument. The
/// prompt is one argument, never parsed by a shell.
/// </summary>
public static class PiArguments
{
    public static IReadOnlyList<string> For(HarnessConfig harness, string model, bool tools, string prompt)
    {
        var args = new List<string>(harness.Headless);
        args.AddRange(harness.Isolation);
        if (!tools)
        {
            args.Add(harness.NoToolsFlag);
        }

        args.Add("--model");
        args.Add(model);
        args.Add(prompt);
        return args;
    }

    /// <summary>True if `pi --list-models` output lists provider/model.</summary>
    public static bool Listed(string listOutput, string model)
    {
        var slash = model.IndexOf('/', StringComparison.Ordinal);
        var provider = model[..slash];
        var name = model[(slash + 1)..];
        return listOutput.Split('\n').Any(line =>
        {
            var cols = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return (cols.Length >= 2 && cols[0] == provider && cols[1] == name)
                || (cols.Length >= 1 && cols[0] == model);
        });
    }
}
