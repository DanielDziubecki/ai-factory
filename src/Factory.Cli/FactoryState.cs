using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Stages;

namespace Factory.Cli;

/// <summary>Where the executor keeps its state and finds its secret files on the VPS.</summary>
public static class FactoryState
{
    public static string EventsPath() => Path.Combine(StateDir(), "events.jsonl");

    /// <summary>The plans the factory posted, for /approve (src/Factory.Core/Plans).</summary>
    public static string PlansPath() => Path.Combine(StateDir(), "plans");

    /// <summary>Held by the running `factory tick`, so two never run at once (ADR-023).</summary>
    /// <summary>Pi's events per model run, for `factory watch`.</summary>
    public static string RunsPath() => Path.Combine(StateDir(), "runs");

    /// <summary>The stage answer keys' own event log (ADR-051): their runs count against no factory limit.</summary>
    public static string EvalEventsPath() => Path.Combine(StateDir(), "evals", "events.jsonl");

    public static string TickLockPath() => Path.Combine(StateDir(), "tick.lock");

    /// <summary>Where each issue's lock lives: one stage at a time on an issue (ADR-047).</summary>
    public static string IssueLocksPath() => Path.Combine(StateDir(), "locks");

    /// <summary>`factory ui`'s issue chats, one file per issue (ADR-054).</summary>
    public static string ChatsPath() => Path.Combine(StateDir(), "chats");

    /// <summary>The inbox's brief on what needs Daniel (ADR-080): `factory ui` writes it, `factory summary` sends it.</summary>
    public static string InboxBriefPath() => Path.Combine(StateDir(), "inbox", "brief.json");

    /// <summary>One chat process per issue (ADR-054): a lock beside the stages' ones, never one of them.</summary>
    public static string ChatLocksPath() => Path.Combine(StateDir(), "locks", "chat");

    /// <summary>The idea chat's conversations, one per product (ADR-064): beside the issue chats, never one of them.</summary>
    public static string DraftsPath() => Path.Combine(ChatsPath(), "drafts");

    /// <summary>One draft process per product (ADR-064), beside the issue chats' locks.</summary>
    public static string DraftLocksPath() => Path.Combine(ChatLocksPath(), "drafts");

    /// <summary>Where `factory ui` leaves the pause and stops for the tick, and the tick what it runs (ADR-043).</summary>
    public static string ControlPath() => Path.Combine(StateDir(), "control");

    /// <summary>The pushes the tick's brakes already sent, so each comes once (ADR-040).</summary>
    public static string BrakesPath() => Path.Combine(StateDir(), "brakes.json");

    /// <summary>The tick's log: cron's line appends to it (docs/SETUP.md), and so does a tick a command woke (ADR-041).</summary>
    public static string TickLogPath() => Path.Combine(StateDir(), "tick.log");

    /// <summary>The executor's bare clones, where a developer's commits are checked and pushed from (ADR-026).</summary>
    public static string ReposPath() => Path.Combine(StateDir(), "repos");

    private static string StateDir() =>
        Environment.GetEnvironmentVariable("FACTORY_STATE_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state", "factory");

    public static string OpenRouterEnvPath() => SecretFile.PathFor("openrouter.env", "FACTORY_OPENROUTER_ENV");

    /// <summary>The OpenRouter key Jev is asked with (ADR-024), from ~/.config/factory/openrouter.env (mode 600), or null.</summary>
    public static string? OpenRouterKey() =>
        SecretFile.Read(OpenRouterEnvPath()) is { } values && values.TryGetValue("OPENROUTER_API_KEY", out var key) && key.Length > 0 ? key : null;

    public static string RailwayEnvPath() => SecretFile.PathFor("railway.env", "FACTORY_RAILWAY_ENV");

    /// <summary>One deploy of a product at a time, whether the tick or a human started it (ADR-062).</summary>
    public static string DeployLockPath(string product) => Path.Combine(StateDir(), $"deploy-{product}.lock");

    public static string GitHubEnvPath() => SecretFile.PathFor("github.env", "FACTORY_GITHUB_ENV");

    /// <summary>The factory's GitHub token from ~/.config/factory/github.env (ADR-022), or null.</summary>
    public static IGitHubTokenSource? GitHub() => FileTokenSource.Load(GitHubEnvPath());

    /// <summary>The ntfy notifier from ~/.config/factory/ntfy.env (NTFY_TOPIC, optional NTFY_SERVER), or null. With
    /// <paramref name="paths"/> and a panel on the tailnet, a push about an issue opens its chat (ADR-067).</summary>
    public static INotifier? Notifier(HttpClient http, TextWriter log, FactoryPaths? paths = null)
    {
        var path = SecretFile.PathFor("ntfy.env", "FACTORY_NTFY_ENV");
        var values = SecretFile.Read(path);
        if (values is null || !values.TryGetValue("NTFY_TOPIC", out var topic) || topic.Length < 20)
        {
            log.WriteLine($"note: no ntfy topic in {path} (20+ random characters), so no phone notifications (docs/SETUP.md)");
            return null;
        }

        Func<Uri, Uri?>? panelChat = null;
        if (paths is not null && PanelLinks.ReadHost(PanelHostPath()) is { } host)
        {
            var products = ProductRegistration.All(paths);
            panelChat = link => PanelLinks.ChatFor(link, host, products);
        }

        return new NtfyNotifier(http, values.GetValueOrDefault("NTFY_SERVER", "https://ntfy.sh"), topic, panelChat);
    }

    /// <summary>The panel's tailnet name, written by `factory ui --tailnet-host` (ADR-067).</summary>
    public static string PanelHostPath() => Path.Combine(StateDir(), PanelLinks.FileName);

    /// <summary>The read-only Langfuse reader from ~/.config/factory/langfuse-viewer.env (ADR-020), or null.</summary>
    public static ILangfuseReader? LangfuseViewer(HttpClient http, TextWriter log)
    {
        var path = SecretFile.PathFor("langfuse-viewer.env", "FACTORY_LANGFUSE_VIEWER_ENV");
        var values = SecretFile.Read(path);
        if (values is null)
        {
            log.WriteLine($"note: no {path}, so the diagnosis uses the event only (docs/SETUP.md)");
            return null;
        }

        if (!values.TryGetValue("LANGFUSE_PUBLIC_KEY", out var pk) || !values.TryGetValue("LANGFUSE_SECRET_KEY", out var sk))
        {
            throw new InvalidOperationException($"{path} needs LANGFUSE_PUBLIC_KEY and LANGFUSE_SECRET_KEY (a Viewer key)");
        }

        return new HttpLangfuseReader(http, values.GetValueOrDefault("LANGFUSE_HOST", "https://cloud.langfuse.com"), pk, sk);
    }

    /// <summary>Sends, and only warns on failure: the outcome is already in the event log.</summary>
    public static async Task NotifyAsync(INotifier? notifier, Notification notification, TextWriter log, CancellationToken cancellationToken)
    {
        if (notifier is null)
        {
            return;
        }

        try
        {
            await notifier.SendAsync(notification, cancellationToken);
            log.WriteLine("notified: " + notification.Title);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            log.WriteLine($"warning: the notification wasn't sent ({ex.Message}); the outcome is in the event log");
        }
    }
}
