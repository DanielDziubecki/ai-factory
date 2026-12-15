using Factory.Core.Stages;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Factory.Core.Transitions;

/// <summary>One row of factory/config/transitions.yml: who (<c>By</c>) may move a status, on which outcome.</summary>
public sealed record Transition(string From, string To, string By, string On);

/// <summary>The answer to "may this label move happen?", with a reason for the log either way.</summary>
public sealed record TransitionCheck(bool Allowed, string Reason);

/// <summary>The one status a move goes to (<c>To</c>), or null with the reason there is none.</summary>
public sealed record TransitionResolution(string? To, string Reason);

/// <summary>
/// The ticket state machine from factory/config/transitions.yml (ARCHITECTURE.md §2). Anything not
/// listed is rejected. Loading fails closed: a malformed file or an unknown status or actor throws
/// instead of quietly allowing less or more.
///
/// Leaving <c>needs-human</c> needs the status the escalation came from (<c>origin</c>), which the
/// executor knows from its own records, never from issue text. A human exit is allowed only if it
/// returns there: to the origin itself, or to a status the origin moves to directly. <c>rejected</c>
/// is always a way out; with an unknown origin it is the only one.
/// </summary>
public sealed class TransitionRules
{
    public const string NeedsHuman = "needs-human";
    public const string Rejected = "rejected";
    public const string HumanActor = "human";
    public const string SystemActor = "system";

    /// <summary>Outcomes that record a fact, never a decision: no exit from needs-human may follow them (ADR-032).</summary>
    public static readonly IReadOnlySet<string> Observed = new HashSet<string>(StringComparer.Ordinal) { "pr_merged" };
    private const string StatusPrefix = "status:";

    private readonly HashSet<string> statuses;
    private readonly HashSet<string> actors;

    private readonly Dictionary<Transition, string> bounds;

    private TransitionRules(IReadOnlyList<Transition> all, Dictionary<Transition, string> bounds, HashSet<string> statuses, HashSet<string> actors)
    {
        All = all;
        this.bounds = bounds;
        this.statuses = statuses;
        this.actors = actors;
    }

    public IReadOnlyList<Transition> All { get; }

    /// <summary>The budgets.yml <c>loops</c> key that bounds how often a move may repeat, or null if nothing bounds it.</summary>
    public string? BoundOf(Transition t) => bounds.GetValueOrDefault(t);

    /// <summary>Every <c>bound</c> named in transitions.yml.</summary>
    public IReadOnlyCollection<string> Bounds => bounds.Values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    /// <summary>
    /// Loads transitions.yml and checks it against the statuses in labels.yml and the roles in
    /// models.yml (plus <c>human</c> and <c>system</c>), so a typo can't make a rule unreachable,
    /// and every <c>bound</c> against the loops in budgets.yml, so a typo can't make a loop endless.
    /// </summary>
    public static TransitionRules Load(FactoryPaths paths)
    {
        var statuses = StatusesFromLabels(File.ReadAllText(Path.Combine(paths.Config, "labels.yml")));
        var actors = ModelsConfig.Load(Path.Combine(paths.Config, "models.yml")).Roles.Keys.ToHashSet(StringComparer.Ordinal);
        actors.Add(HumanActor);
        actors.Add(SystemActor);
        var rules = Parse(File.ReadAllText(Path.Combine(paths.Config, "transitions.yml")), statuses, actors);
        var loops = BudgetsConfig.Load(Path.Combine(paths.Config, "budgets.yml")).Loops;
        foreach (var bound in rules.Bounds)
        {
            _ = loops.Rounds(bound);
        }

        return rules;
    }

    public static TransitionRules Parse(string yaml, IReadOnlySet<string> statuses, IReadOnlySet<string> actors)
    {
        RulesDto? dto;
        try
        {
            // no IgnoreUnmatchedProperties: a key this code doesn't know (a condition it would
            // silently skip) fails loading
            dto = new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .Build()
                .Deserialize<RulesDto>(yaml);
        }
        catch (YamlException ex)
        {
            throw new FormatException($"transitions.yml: {ex.Message}", ex);
        }

        if (dto?.Transitions is not { Count: > 0 } rows)
        {
            throw new FormatException("transitions.yml: no transitions");
        }

        var all = new List<Transition>(rows.Count);
        var bounds = new Dictionary<Transition, string>();
        foreach (var (row, index) in rows.Select((r, i) => (r, i + 1)))
        {
            var t = new Transition(
                Field(row.From, "from", index),
                Field(row.To, "to", index),
                Field(row.By, "by", index),
                Field(row.On, "on", index));
            foreach (var status in new[] { t.From, t.To }.Where(s => !statuses.Contains(s)))
            {
                throw new FormatException($"transitions.yml row {index}: '{status}' is not a status in labels.yml");
            }

            if (!actors.Contains(t.By))
            {
                throw new FormatException($"transitions.yml row {index}: '{t.By}' is not a role in models.yml, '{HumanActor}' or '{SystemActor}'");
            }

            if (t.From == t.To)
            {
                throw new FormatException($"transitions.yml row {index}: '{t.From}' to itself is not a move");
            }

            if (row.Bound is { } bound)
            {
                if (string.IsNullOrWhiteSpace(bound))
                {
                    throw new FormatException($"transitions.yml row {index}: an empty 'bound'");
                }

                bounds[t] = bound;
            }

            all.Add(t);
        }

        // a bound on one copy of a row bounds every copy: a duplicate without it can't unbind the move
        foreach (var (row, index) in rows.Select((r, i) => (r, i + 1)))
        {
            if (row.Bound is { } b && bounds[new Transition(row.From!, row.To!, row.By!, row.On!)] != b)
            {
                throw new FormatException($"transitions.yml row {index}: the same move has two different bounds");
            }
        }

        return new TransitionRules(all, bounds, statuses.ToHashSet(StringComparer.Ordinal), actors.ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>The bare names of the <c>status:*</c> labels in labels.yml.</summary>
    public static HashSet<string> StatusesFromLabels(string labelsYaml)
    {
        var dto = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build()
            .Deserialize<LabelsDto>(labelsYaml);
        return (dto?.Labels ?? [])
            .Select(l => l.Name ?? "")
            .Where(n => n.StartsWith(StatusPrefix, StringComparison.Ordinal) && n.Length > StatusPrefix.Length)
            .Select(n => n[StatusPrefix.Length..])
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>"status:planned" → "planned"; anything else is returned as it is.</summary>
    public static string BareStatus(string label) =>
        label.StartsWith(StatusPrefix, StringComparison.Ordinal) ? label[StatusPrefix.Length..] : label;

    /// <summary>
    /// May <paramref name="by"/> move an issue from <paramref name="from"/> to <paramref name="to"/>
    /// on <paramref name="on"/>? Names match exactly (bare status names, as in transitions.yml).
    /// <paramref name="origin"/> is needed only to leave <c>needs-human</c>.
    /// </summary>
    public TransitionCheck Check(string from, string to, string by, string on, string? origin = null)
    {
        if (!statuses.Contains(from))
        {
            return No("from is not a status in labels.yml");
        }

        if (!statuses.Contains(to))
        {
            return No("to is not a status in labels.yml");
        }

        if (!actors.Contains(by))
        {
            return No($"by is not a role, '{HumanActor}' or '{SystemActor}'");
        }

        if (from == to)
        {
            return No($"'{from}' to the same status is not a move");
        }

        if (!All.Contains(new Transition(from, to, by, on)))
        {
            // `on` is echoed only if the file knows it: the reason may end up in a log or comment
            var outcome = All.Any(t => t.On == on) ? on : "an unknown outcome";
            return No($"{from} -> {to} by {by} on {outcome} is not in transitions.yml");
        }

        // the system recording a merge a human already made on GitHub (ADR-044): the merge was the decision
        if (from == NeedsHuman && by == SystemActor && Observed.Contains(on))
        {
            return Yes($"{from} -> {to} by {by} on {on}: a human already merged it");
        }

        if (from != NeedsHuman || to == Rejected)
        {
            return Yes($"{from} -> {to} by {by} on {on}");
        }

        if (origin is null)
        {
            return No($"the escalation's origin is unknown, so only {NeedsHuman} -> {Rejected} is allowed");
        }

        if (!statuses.Contains(origin))
        {
            return No("the escalation's origin is not a status in labels.yml");
        }

        if (!All.Any(t => t.From == origin && t.To == NeedsHuman))
        {
            return No($"no escalation comes from '{origin}' in transitions.yml, so it can't be the origin");
        }

        // a row that only records what happened outside (a human merged the PR) is not a decision a
        // command can make: /approve after a review escalation must not mark an unmerged PR merged
        return to == origin || All.Any(t => t.From == origin && t.To == to && !Observed.Contains(t.On))
            ? Yes($"{from} -> {to} by {by} on {on}, back to where the escalation came from ({origin})")
            : No($"the escalation came from '{origin}'; {NeedsHuman} may return only there, to a status '{origin}' moves to, or to {Rejected}");
    }

    /// <summary>
    /// Where may <paramref name="by"/> move an issue from <paramref name="from"/> on
    /// <paramref name="on"/>? For a human command, which names an outcome but no target. The
    /// target is the one listed move that <see cref="Check"/> allows; none, or more than one, is no
    /// target.
    /// </summary>
    public TransitionResolution Resolve(string from, string by, string on, string? origin = null)
    {
        if (!statuses.Contains(from))
        {
            return new(null, "the issue's status is not a status in labels.yml");
        }

        var candidates = All.Where(t => t.From == from && t.By == by && t.On == on).Select(t => t.To).Distinct().ToList();
        if (candidates.Count == 0)
        {
            var outcome = All.Any(t => t.On == on) ? on : "an unknown outcome";
            var actor = actors.Contains(by) ? by : "an unknown actor";
            return new(null, $"transitions.yml has no move from {from} by {actor} on {outcome}");
        }

        var checks = candidates.Select(to => (To: to, Check: Check(from, to, by, on, origin))).ToList();
        var allowed = checks.Where(c => c.Check.Allowed).ToList();
        return allowed.Count switch
        {
            1 => new(allowed[0].To, allowed[0].Check.Reason),
            0 => new(null, checks[0].Check.Reason),
            _ => new(null, $"{from} on {on} could go to {string.Join(" or ", allowed.Select(a => a.To))}; transitions.yml must make it one"),
        };
    }

    private static TransitionCheck Yes(string reason) => new(true, reason);

    private static TransitionCheck No(string reason) => new(false, reason);

    private static string Field(string? value, string name, int row) =>
        string.IsNullOrWhiteSpace(value) ? throw new FormatException($"transitions.yml row {row}: no '{name}'") : value;

    // YAML DTOs (mutable for the deserializer)
    private sealed class RulesDto
    {
        public List<RowDto>? Transitions { get; set; }
    }

    private sealed class RowDto
    {
        public string? From { get; set; }
        public string? To { get; set; }
        public string? By { get; set; }
        public string? On { get; set; }
        public string? Bound { get; set; }
    }

    private sealed class LabelsDto
    {
        public List<LabelDto>? Labels { get; set; }
    }

    private sealed class LabelDto
    {
        public string? Name { get; set; }
    }
}
