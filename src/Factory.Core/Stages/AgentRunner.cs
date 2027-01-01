namespace Factory.Core.Stages;

/// <summary>
/// One model run: Pi's arguments (the prompt last), how long it may take, and the directory inside
/// the sandbox Pi starts in (Pi works in its current directory; the agent's home when null).
/// StreamTo, when set, is a file that gets Pi's stdout line by line as it comes (<see cref="RunFiles"/>); OnLine, when set,
/// gets each line too, as it comes (`factory ui`'s issue chat streams the reply to the page, ADR-054).
/// IsStage: a stage's run, whose leftover processes are stopped when it ends (ADR-184).
/// </summary>
public sealed record AgentCall(string Sandbox, IReadOnlyList<string> PiArguments, TimeSpan Timeout, string? WorkingDirectory = null, string? StreamTo = null,
    Action<string>? OnLine = null, bool IsStage = false);

public sealed record AgentResult(int ExitCode, string Stdout, string Stderr, bool TimedOut, TimeSpan Duration);

/// <summary>Runs Pi for a stage. The real one runs it inside the product's sandbox.</summary>
public interface IAgentRunner
{
    Task<AgentResult> RunAsync(AgentCall request, CancellationToken cancellationToken);

    /// <summary>
    /// The models Pi lists inside the sandbox, one "provider model" per line. `piArguments` are
    /// the run's own load flags plus `--list-models` (<see cref="PiArguments.ListModels"/>), so a
    /// model counts as listed only if the run itself can reach it.
    /// </summary>
    Task<string> ListModelsAsync(string sandbox, IReadOnlyList<string> piArguments, CancellationToken cancellationToken);

    /// <summary>What `pi --version` prints inside the sandbox, for the run's record (ADR-041); null when it can't say.</summary>
    Task<string?> PiVersionAsync(string sandbox, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
}
