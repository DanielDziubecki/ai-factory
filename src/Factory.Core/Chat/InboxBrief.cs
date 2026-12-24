using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Core.Attention;
using Factory.Core.Notify;
using Factory.Core.Stages;
using Factory.Core.Transitions;
using Factory.Core.Ui;

namespace Factory.Core.Chat;

/// <summary>One sentence of the brief: the wait it is about, and what it says.</summary>
public sealed record BriefSentence(string Product, int Issue, string Text);

/// <summary>
/// The brief as its file keeps it (ADR-080): the waits it was written for (<see cref="Key"/>), when, its sentences,
/// and why there are none when no model wrote it. `factory ui` shows it; `factory summary` sends it.
/// </summary>
public sealed record InboxBriefRecord
{
    public required string Key { get; init; }
    public required DateTimeOffset Ts { get; init; }

    /// <summary>The issues it was written for, without their sentences (<see cref="InboxWaits.Issues"/>, ADR-093); null in older files.</summary>
    public string? Issues { get; init; }
    public int Waits { get; init; }
    public IReadOnlyList<BriefSentence> Sentences { get; init; } = [];

    /// <summary>Why no brief was written for these waits: the factory's words, never the model's.</summary>
    public string? Error { get; init; }

    public double? CostUsd { get; init; }
    public string? Model { get; init; }
}

/// <summary>
/// The brief's file, <c>inbox/brief.json</c> under the factory's state directory: written whole through a temporary
/// file, readable only by the factory's user. A broken file reads as none.
/// </summary>
public sealed class InboxBriefStore(string path)
{
    public string Path { get; } = path;

    public InboxBriefRecord? Load()
    {
        try
        {
            return File.Exists(Path) ? JsonSerializer.Deserialize<InboxBriefRecord>(File.ReadAllText(Path), ChatStore.Json) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    public void Save(InboxBriefRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var dir = System.IO.Path.GetDirectoryName(Path)!;
        Directory.CreateDirectory(dir);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(record, ChatStore.Json));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(tmp, Path, overwrite: true);
    }
}

/// <summary>
/// The brief (ADR-080): at most five plain sentences on what needs Daniel across every product, ordered by what
/// unblocks the most work, each naming its issue and the one action it needs. Written by the <c>inbox_brief</c> role
/// (no tools) from the waits' titles and the page's sentences; cached per set of waits (<see cref="InboxWaits.Key"/>),
/// so a page refresh runs no model and only a changed wait does. Brakes as a chat turn: the budgets and the chats'
/// daily limit (<see cref="ChatBudget"/>), the injection gate on the titles by non-writers. A title is trusted when its
/// author has write access to its repo (<paramref name="writers"/>, asked only when a new brief is written; ADR-161);
/// without that seam nobody is. A failed brief isn't tried again for the same waits for <see cref="RetryAfter"/>.
/// </summary>
public sealed class InboxBriefWriter(ChatRole role, Func<IReadOnlyList<StageInput>, CancellationToken, Task<GateVerdict>> gate, IAgentRunner runner,
    InboxBriefStore store, EventLog events, SchemaValidator schemas, TimeProvider? clock = null,
    Func<IReadOnlyList<InboxWait>, CancellationToken, Task<IReadOnlyDictionary<string, IReadOnlySet<string>>>>? writers = null)
{
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> Nobody = new Dictionary<string, IReadOnlySet<string>>();

    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long a brief serves the same issues after their sentences change (ADR-093): a new wait's summary arrives
    /// moments after the wait, and each brief costs a gate and a model run against the daily limit.
    /// </summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMinutes(30);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// Whether the stored brief serves these waits: written for them, or failed for them too recently to try again; or
    /// written for the same issues (<paramref name="issues"/>) less than <see cref="Settle"/> ago (ADR-093).
    /// </summary>
    public static bool Fresh(InboxBriefRecord? stored, string key, DateTimeOffset now, string? issues = null) =>
        stored is not null
        && (stored.Key == key && (stored.Error is null || now - stored.Ts < RetryAfter)
            || issues is not null && stored.Issues == issues && stored.Error is null && now - stored.Ts < Settle);

    /// <summary>The brief for these waits: the stored one when it is <see cref="Fresh"/>, otherwise a new one, stored.</summary>
    public async Task<InboxBriefRecord> WriteAsync(IReadOnlyList<InboxWait> waits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(waits);
        var key = InboxWaits.Key(waits);
        var issues = InboxWaits.Issues(waits);
        var now = _clock.GetUtcNow();
        if (store.Load() is { } stored && Fresh(stored, key, now, issues))
        {
            return stored;
        }

        var record = waits.Count == 0
            ? new InboxBriefRecord { Key = key, Ts = now, Waits = 0 }
            : await NewAsync(key, waits, cancellationToken);
        record = record with { Issues = issues };
        store.Save(record);
        return record;
    }

    private async Task<InboxBriefRecord> NewAsync(string key, IReadOnlyList<InboxWait> waits, CancellationToken cancellationToken)
    {
        InboxBriefRecord Failed(string error, PiOutput? pi = null) =>
            new() { Key = key, Ts = _clock.GetUtcNow(), Waits = waits.Count, Error = ChatTurn.Cut(SecretMasker.Mask(error)), CostUsd = pi?.CostUsd };

        if (ChatBudget.Refusal(new EventReader(events.Path).All(), role.Budgets, Dashboard.FactoryWide, null, _clock.GetUtcNow()) is { } refused)
        {
            Record(IssueChat.Refused, TransitionRules.SystemActor, error: refused);
            return Failed($"no model ran: {refused}");
        }

        var inputs = InboxWaits.BriefInputs(waits, writers is null ? Nobody : await writers(waits, cancellationToken));
        var verdict = await gate(inputs, cancellationToken);
        Record(IssueChat.GatePrefix + verdict.Outcome.ToString().ToLowerInvariant(), TransitionRules.SystemActor,
            error: verdict.Model is null ? verdict.Reason : $"{verdict.Reason} [{verdict.Model}]");
        if (verdict.Outcome != GateOutcome.Clean)
        {
            return Failed($"the injection gate {(verdict.Outcome == GateOutcome.Suspected ? "suspects a waiting issue's title" : "couldn't ask Jev")} ({verdict.Reason}), so no model wrote a brief");
        }

        var (pi, error, took) = await ChatTurn.RunPiAsync(role, runner, Prompt(role, waits, inputs), null, new ChatLive(Inbox.BriefMarker), cancellationToken);
        Record(error is null ? IssueChat.Replied : IssueChat.Failed, Inbox.BriefRole, error: error, pi: pi, duration: took);
        if (error is not null)
        {
            return Failed(error, pi);
        }

        var (_, block) = ChatReply.Split(pi!.Text, Inbox.BriefMarker);
        var (sentences, problem) = Check(block, waits, schemas);
        return problem is not null
            ? Failed(problem, pi)
            : new InboxBriefRecord { Key = key, Ts = _clock.GetUtcNow(), Waits = waits.Count, Sentences = sentences, CostUsd = pi.CostUsd, Model = role.Model };
    }

    /// <summary>The brief's prompt: the role and the schema, the factory's facts on the waits, their inputs in untrusted blocks, then the task.</summary>
    public static string Prompt(ChatRole role, IReadOnlyList<InboxWait> waits, IReadOnlyList<StageInput> inputs, string? boundary = null)
    {
        ArgumentNullException.ThrowIfNull(role);
        var head = role.Prompt.Trim() + "\n\n## Brief schema\nThe JSON object in the ```brief block must match this JSON Schema:\n```json\n" + role.Schema.Trim() + "\n```";
        var sb = new StringBuilder(PromptBuilder.Build(head, "## Facts from the factory\n" + InboxWaits.Facts(waits).Trim(), null, inputs, boundary));
        sb.AppendLine().AppendLine("## Your task");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Write the brief for these {waits.Count.ToString(CultureInfo.InvariantCulture)} wait(s) now: one ```brief block and nothing else.");
        return sb.ToString();
    }

    /// <summary>
    /// The brief's block, checked: one JSON object matching its schema, at most <see cref="Inbox.SentencesMax"/>
    /// sentences, each about a wait it was given (a sentence about any other issue is left out), one line, masked and
    /// cut. Null sentences and why, in the factory's words, when nothing usable is left.
    /// </summary>
    public static (IReadOnlyList<BriefSentence> Sentences, string? Error) Check(string? block, IReadOnlyList<InboxWait> waits, SchemaValidator schemas)
    {
        ArgumentNullException.ThrowIfNull(waits);
        ArgumentNullException.ThrowIfNull(schemas);
        if (block is null)
        {
            return ([], "the answer held no ```brief block");
        }

        JsonObject? json;
        try
        {
            json = JsonNode.Parse(block) as JsonObject;
        }
        catch (JsonException)
        {
            json = null;
        }

        if (json is null)
        {
            return ([], "the brief block holds no JSON object");
        }

        DropExtraFields(json);
        var errors = schemas.ValidateAnswer(Inbox.BriefSchema, json);
        if (errors.Count > 0)
        {
            return ([], "the brief doesn't match its schema: " + string.Join("; ", errors.Take(3)));
        }

        var sentences = json["sentences"]!.AsArray().OfType<JsonObject>()
            .Select(s => new BriefSentence(s["product"]!.GetValue<string>(), s["issue"]!.GetValue<int>(), Dashboard.Clean(s["text"]!.GetValue<string>(), Inbox.SentenceMax)))
            .Where(s => waits.Any(w => w.Product == s.Product && w.Issue == s.Issue) && s.Text.Length > 0)
            .Take(Inbox.SentencesMax)
            .ToList();
        return sentences.Count == 0 ? ([], "no sentence of the brief named a wait it was given") : (sentences, null);
    }

    // A sentence is read by its three fields and shown as text: a field the model adds of its own (`product_note`,
    // 2026-12-24) is left out like a sentence about another issue, not a reason to show no brief for half an hour.
    private static void DropExtraFields(JsonObject json)
    {
        foreach (var sentence in (json["sentences"] as JsonArray ?? []).OfType<JsonObject>())
        {
            foreach (var extra in sentence.Select(f => f.Key).Where(k => k is not ("product" or "issue" or "text")).ToList())
            {
                sentence.Remove(extra);
            }
        }
    }

    private void Record(string outcome, string actor, string? error = null, PiOutput? pi = null, TimeSpan? duration = null) =>
        events.Append(new StageEvent
        {
            Ts = _clock.GetUtcNow(),
            Repo = Dashboard.FactoryWide,
            Issue = 0,
            Stage = Inbox.BriefRole,
            Actor = actor,
            Family = actor == Inbox.BriefRole ? role.Provider.Provider : null,
            Model = actor == Inbox.BriefRole ? role.Model : null,
            Outcome = outcome,
            TokensIn = pi?.InputTokens,
            TokensOut = pi?.OutputTokens,
            Load = pi?.Load,
            CostUsd = pi?.CostUsd,
            DurationMs = duration is { } d ? (long)d.TotalMilliseconds : null,
            Error = error is null ? null : ChatTurn.Cut(SecretMasker.Mask(error)),
        });
}

/// <summary>The brief as the page and the daily push show it (ADR-080).</summary>
public sealed record InboxBriefView(IReadOnlyList<BriefSentence> Sentences, DateTimeOffset? At, bool Current, bool Writing, string? Error)
{
    /// <summary>
    /// The brief for the page: the stored one, marked current when it was written for the waits shown now, and
    /// whether a new one is being written. With no waits, none.
    /// </summary>
    public static InboxBriefView? Of(InboxBriefRecord? stored, string key, int waits, bool writing, bool current = false)
    {
        if (waits == 0)
        {
            return null;
        }

        return stored is null
            ? new InboxBriefView([], null, false, writing, null)
            : new InboxBriefView(stored.Sentences, stored.Ts, current || stored.Key == key, writing, stored.Key == key ? stored.Error : null);
    }

    /// <summary>The brief's lines in the daily push: its sentences with how old it is, or nothing when no brief was written.</summary>
    public static IReadOnlyList<string> Lines(InboxBriefRecord? stored, DateTimeOffset now)
    {
        if (stored is null)
        {
            return [];
        }

        if (stored.Waits == 0 && stored.Error is null)
        {
            return ["What needs you: nothing waits for you."];
        }

        var age = now - stored.Ts;
        var when = stored.Ts.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";
        var lines = new List<string> { $"What needs you ({stored.Waits.ToString(CultureInfo.InvariantCulture)} wait(s); the panel's brief of {when}{(age > TimeSpan.FromHours(24) ? ", over a day old" : "")}):" };
        if (stored.Sentences.Count == 0)
        {
            lines.Add("- no brief: " + (stored.Error ?? "none was written"));
        }

        lines.AddRange(stored.Sentences.Select(s => "- " + s.Text));
        return lines;
    }
}
