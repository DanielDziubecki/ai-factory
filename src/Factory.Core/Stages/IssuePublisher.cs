namespace Factory.Core.Stages;

/// <summary>
/// Posts a stage's result as a GitHub issue, with the agent's own GitHub login inside the
/// product's sandbox (its account collaborates only on the product repo). The factory's GitHub
/// App replaces this in Phase 2 step 3. Title and labels are fixed by the executor; only the
/// body comes from the model, through stdin.
/// </summary>
public static class IssuePublisher
{
    public static async Task<string> CreateAsync(ProductRegistration product, string title, string body, IReadOnlyList<string> labels, CancellationToken cancellationToken)
    {
        var command = new List<string> { "gh", "issue", "create", "--repo", product.MainRepo, "--title", title, "--body-file", "-" };
        foreach (var label in labels)
        {
            command.Add("--label");
            command.Add(label);
        }

        var result = await IncusAgentRunner.ExecAsAgentAsync(product.Sandbox, command, TimeSpan.FromMinutes(2), cancellationToken, stdin: body);
        return result.ExitCode == 0
            ? result.Stdout.Trim()
            : throw new InvalidOperationException($"gh issue create failed: {result.Stderr.Trim()}");
    }
}
