using Factory.Core.Attention;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Core.Chat;

/// <summary>
/// The chat's world on the VPS (ADR-054): the issue and its factory PR read from GitHub as the factory, with
/// who of their authors has write access (ADR-027); the escalation's origin and the issue's events from the
/// factory's log; the page's sentence on why it waits; Jev's gate; and the chat's own read-only worktree in
/// the product's sandbox, <c>~/work/&lt;repo&gt;-&lt;N&gt;-chat</c>, beside the stages' one so a chat never
/// rebuilds a worktree a stage reads (ADR-047). It is rebuilt for every turn, like a stage's.
/// </summary>
public sealed class GitHubChatWorld(ProductRegistration product, IGh gh, string factoryLogin, TransitionRules rules, EventLog events, PlanStore plans,
    InjectionGate gate, ISandbox sandbox, Func<int, string?> waitSummary) : IChatWorld
{
    public const string WorktreeSuffix = "-chat";

    public async Task<ChatSetup> ReadAsync(int issue, CancellationToken cancellationToken)
    {
        var repo = product.MainRepo;
        var snapshot = await new IssueStage(rules, new LoopsConfig(), gh, events, factoryLogin: factoryLogin).ReadAsync(repo, issue, cancellationToken);
        var writers = await RepoWriters.AmongAsync(gh, repo, [snapshot.Author, .. snapshot.Comments.Select(c => c.Author)], cancellationToken);
        var pr = await FactoryPrAsync(issue, cancellationToken);
        string? diff = null;
        IReadOnlySet<string>? prWriters = null;
        if (pr is not null)
        {
            diff = await PullRequests.DiffAsync(gh, repo, pr.Number, cancellationToken);
            prWriters = await RepoWriters.AmongAsync(gh, repo, [pr.Author, .. pr.Comments.Select(c => c.Author)], cancellationToken);
        }

        var reader = new EventReader(events.Path);
        var origin = reader.OriginOf(repo, issue);
        var allowed = ChatCommands.Allowed(rules, snapshot.Open ? snapshot.Statuses : [], origin, plans.Load(repo, issue) is not null);
        var inputs = ChatContext.Inputs(repo, issue, snapshot, writers, pr, diff, prWriters, waitSummary(issue), reader.All());
        return new ChatSetup(snapshot.Title, snapshot.Statuses, origin, allowed, inputs, pr);
    }

    public Task<GateVerdict> GateAsync(IReadOnlyList<StageInput> inputs, CancellationToken cancellationToken) => gate.CheckAsync(inputs, cancellationToken);

    public async Task<(string Worktree, string Sha, string Of)> CheckoutAsync(int issue, string title, PullRequestSnapshot? pr, CancellationToken cancellationToken)
    {
        var w = Workspace.For(product, issue, title);
        w = w with { Worktree = w.Worktree + WorktreeSuffix };
        if (pr is not null)
        {
            await new ReviewWorkspace(sandbox).PrepareAsync(product, w, pr, cancellationToken);
            return (w.Worktree, pr.HeadSha, $"PR #{pr.Number}'s head {pr.HeadSha[..12]}");
        }

        var main = await new MainCheckoutWorkspace(sandbox).PrepareAsync(product, w, cancellationToken);
        return (w.Worktree, main, $"main {main[..12]}");
    }

    /// <summary>The one open PR the factory opened for the issue, or null when there is none (or no single one).</summary>
    private async Task<PullRequestSnapshot?> FactoryPrAsync(int issue, CancellationToken cancellationToken)
    {
        try
        {
            return await PullRequests.FindAsync(gh, product.MainRepo, issue, factoryLogin, cancellationToken);
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("no open PR", StringComparison.Ordinal)
            || ex.Message.Contains("open PRs by", StringComparison.Ordinal) || ex.Message.Contains("can't be reviewed", StringComparison.Ordinal))
        {
            return null;
        }
    }
}
