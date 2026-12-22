namespace Factory.Core.Stages;

/// <summary>
/// Pi's command line for a stage: headless JSON mode, nothing loaded implicitly (ADR-010) except
/// the extensions the role's provider needs, the role's model, no tools unless the role has a tool set
/// (`--tools a,b,c`, ADR-026), and the prompt last. The sandbox runner sends that last item on Pi's stdin
/// (<see cref="IncusAgentRunner.PiCommand"/>), so its size has no limit and no shell parses it.
/// The model check before a run lists models with the same load flags as the run (ADR-018).
/// MCP is off (`--no-mcp`) unless the role has MCP tools (ADR-063): then Pi's built-in MCP support is
/// loaded explicitly, the checkout's own `.pi/` files are ignored, and the MCP tools join the role's
/// tool list, which keeps every other tool of the servers away from the model.
/// </summary>
public static class PiArguments
{
    public static IReadOnlyList<string> For(HarnessConfig harness, ProviderConfig provider, string model, IReadOnlyList<string>? tools, string prompt,
        IReadOnlyList<string>? mcpTools = null, string? thinking = null)
    {
        ArgumentNullException.ThrowIfNull(harness);
        var args = new List<string>(harness.Headless);
        args.AddRange(Load(harness, provider));
        if (mcpTools is { Count: > 0 })
        {
            if (tools is null or { Count: 0 })
            {
                throw new ArgumentException("MCP tools need the role's own tool list: Pi without --tools would offer every tool of the server");
            }

            args.Add(harness.ExtensionFlag);
            args.Add(harness.McpExtension);
            args.Add(harness.NoApproveFlag);
            tools = [.. tools, .. mcpTools];
        }
        else
        {
            args.Add(harness.NoMcpFlag);
        }

        if (tools is null or { Count: 0 })
        {
            args.Add(harness.NoToolsFlag);
        }
        else
        {
            args.Add(harness.ToolsFlag);
            args.Add(string.Join(',', tools));
        }

        args.Add("--model");
        args.Add(model);
        if (thinking is not null)
        {
            if (!RoleConfig.ThinkingLevels.Contains(thinking))
            {
                throw new ArgumentException($"unknown thinking level '{thinking}' ({string.Join(", ", RoleConfig.ThinkingLevels)})");
            }

            args.Add(harness.ThinkingFlag);
            args.Add(thinking);
        }

        args.Add(prompt);
        return args;
    }

    /// <summary>`pi --list-models` as the run sees it: with the run's isolation and extensions.</summary>
    public static IReadOnlyList<string> ListModels(HarnessConfig harness, ProviderConfig provider)
    {
        var args = Load(harness, provider);
        args.Add("--list-models");
        return args;
    }

    /// <summary>The isolation flags, then each of the provider's extensions loaded explicitly.</summary>
    private static List<string> Load(HarnessConfig harness, ProviderConfig provider)
    {
        var args = new List<string>(harness.Isolation);
        foreach (var extension in provider.Extensions)
        {
            args.Add(harness.ExtensionFlag);
            args.Add(extension);
        }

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
