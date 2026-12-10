using Factory.Core.GitHub;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Cli;

/// <summary>
/// factory board --product NAME [--create] [--apply] [--root DIR]
///
/// The product's board in GitHub Projects (ADR-033): a public project of the factory's account,
/// "{product} pipeline", with a card per issue in the column of its status label. --create makes
/// the board when it doesn't exist; without --apply it shows what would change. The tick syncs it
/// on every run, so this command is for the first time and for a look.
/// </summary>
public static class BoardCommand
{
    public static async Task<int> RunAsync(Dictionary<string, string> o, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(o.GetValueOrDefault("root", Directory.GetCurrentDirectory()));
        var paths = FactoryPaths.Discover(root);
        var product = ProductRegistration.Load(paths, Program.Require(o, "product"));
        var tokens = FactoryState.GitHub()
            ?? throw new InvalidOperationException($"the board needs the factory's GitHub token in {FactoryState.GitHubEnvPath()} (bash scripts/setup-github.sh)");
        var board = new BoardSync(new GhCli(tokens), tokens.Login);
        var title = BoardSync.Title(product.Name);
        var apply = o.ContainsKey("apply");

        if (o.ContainsKey("create") && await board.FindAsync(product.MainRepo, title, cancellationToken) is null)
        {
            if (!apply)
            {
                Console.WriteLine($"would create the public project '{title}' of {tokens.Login}");
                return 0;
            }

            await board.CreateAsync(product.MainRepo, title, cancellationToken);
            Console.WriteLine($"created the project '{title}' of {tokens.Login}");
        }

        return await SyncAsync(board, product, TransitionRules.Load(paths), apply, Console.Out, cancellationToken) ? 0 : 1;
    }

    /// <summary>
    /// Brings the board in line with the labels; false when there is no board. Used by the tick,
    /// where a failure is a line in the log and never stops a stage.
    /// </summary>
    public static async Task<bool> SyncAsync(BoardSync board, ProductRegistration product, TransitionRules rules, bool apply,
        TextWriter log, CancellationToken cancellationToken)
    {
        var repo = product.MainRepo;
        var title = BoardSync.Title(product.Name);
        var state = await board.FindAsync(repo, title, cancellationToken);
        if (state is null)
        {
            log.WriteLine($"board: no project '{title}' yet (factory board --product {product.Name} --create --apply)");
            return false;
        }

        if (await board.EnsureBoardViewAsync(repo, state.ProjectId, apply, cancellationToken) is { } view)
        {
            log.WriteLine($"board: {(apply ? "" : "would: ")}{view}");
        }

        if (BoardPlan.Options(BoardPlan.Columns(StatusCommand.Order(rules)), state.Options) is { } options)
        {
            log.WriteLine($"board: {(apply ? "setting" : "would set")} the Status columns to {string.Join(", ", options.Select(x => x.Name))}");
            if (!apply)
            {
                return true;
            }

            await board.SetOptionsAsync(repo, state.FieldId, options, cancellationToken);
            state = await board.FindAsync(repo, title, cancellationToken) ?? throw new InvalidOperationException($"the project '{title}' is gone");
        }

        var moves = BoardPlan.Moves(repo, state.Items, await board.IssuesAsync(repo, cancellationToken));
        foreach (var move in moves)
        {
            var what = move.ItemId is null ? $"add, {move.Status}" : $"{move.From ?? "no status"} → {move.Status}";
            log.WriteLine($"board: #{BoardSync.Num(move.Number)} {(apply ? "" : "would ")}{what}");
            if (apply)
            {
                await board.ApplyAsync(repo, state, move, cancellationToken);
            }
        }

        log.WriteLine($"board: {state.Url}, {(moves.Count == 0 ? "up to date" : $"{moves.Count} card(s) {(apply ? "changed" : "to change")}")}");
        return true;
    }
}
