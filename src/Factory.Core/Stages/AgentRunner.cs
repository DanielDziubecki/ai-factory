namespace Factory.Core.Stages;

/// <summary>One model run: Pi's arguments (the prompt last) and how long it may take.</summary>
public sealed record AgentCall(string Sandbox, IReadOnlyList<string> PiArguments, TimeSpan Timeout);

public sealed record AgentResult(int ExitCode, string Stdout, string Stderr, bool TimedOut, TimeSpan Duration);

/// <summary>Runs Pi for a stage. The real one runs it inside the product's sandbox.</summary>
public interface IAgentRunner
{
    Task<AgentResult> RunAsync(AgentCall request, CancellationToken cancellationToken);

    /// <summary>The models Pi lists inside the sandbox (`pi --list-models`), one "provider model" per line.</summary>
    Task<string> ListModelsAsync(string sandbox, CancellationToken cancellationToken);
}
