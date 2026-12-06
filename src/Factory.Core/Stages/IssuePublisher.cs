using Factory.Core.GitHub;

namespace Factory.Core.Stages;

/// <summary>
/// Posts a stage's result as a GitHub issue, as the factory (ADR-022): `gh` on the VPS with the
/// executor's token, never from inside the sandbox. Title and labels are fixed by the executor;
/// only the body comes from the model, through stdin.
/// </summary>
public static class IssuePublisher
{
    public static async Task<string> CreateAsync(IGh gh, ProductRegistration product, string title, string body, IReadOnlyList<string> labels, CancellationToken cancellationToken)
    {
        var command = new List<string> { "issue", "create", "--repo", product.MainRepo, "--title", title, "--body-file", "-" };
        foreach (var label in labels)
        {
            command.Add("--label");
            command.Add(label);
        }

        var result = await gh.RunAsync(product.MainRepo, command, body, cancellationToken);
        return result.ExitCode == 0
            ? result.Stdout.Trim()
            : throw new InvalidOperationException($"gh issue create failed: {SecretMasker.Mask(result.Stderr.Trim())}");
    }
}
