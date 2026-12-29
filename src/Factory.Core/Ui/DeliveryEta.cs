using System.Text.Json.Nodes;
using Factory.Core.Notify;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Core.Ui;

/// <summary>
/// How long the open tickets take (ADR-159, ADR-180): a p50–p75 range in wall-clock hours, Daniel's part included, and what it
/// can't count: <see cref="Blocked"/> tickets, held by the open issues in <see cref="BlockedBy"/> that no lane works on, and
/// <see cref="Unclaimed"/> ones. The hours are null when the history is too short (<see cref="Sufficient"/> false).
/// </summary>
public sealed record DeliveryEtaView(
    double? P50Hours, double? P75Hours, int TicketsCounted, int WaitingForYou, int Blocked, string BlockedBy, int Unclaimed,
    int SampleSize, bool CrossProductFallback, bool Sufficient, string? LimitResetNote);

/// <summary>One product's open issues, as the estimate reads them.</summary>
public sealed record EtaScope(string Repo, IReadOnlyList<StatusIssue> Issues)
{
    /// <summary>Each issue's dependencies: its plan's <c>depends_on</c> and its text's waits (ADR-079), together.</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<int>> Dependencies { get; init; } = new Dictionary<int, IReadOnlyList<int>>();

    /// <summary>Open planned or ready issues no scheduler lane will move (ADR-154).</summary>
    public IReadOnlySet<int> Unclaimed { get; init; } = new HashSet<int>();

    /// <summary>Issues the panel lists as waiting for Daniel beyond needs-human and a held merge (an approved PR without the merge gate).</summary>
    public IReadOnlySet<int> WaitingForYou { get; init; } = new HashSet<int>();
}

/// <summary>
/// A deterministic delivery ETA for the open tickets (ADR-159, ADR-180). Each pipeline segment's wall time is measured from
/// the moves of the tickets merged in the last <see cref="LookbackDays"/> days, the time they waited for Daniel included. The
/// open tickets then run <see cref="Rounds"/> times through a simulation of the scheduler's two lanes (budgets.yml wip_refining
/// and wip_in_dev, per product) inside one tick_parallel, each ticket with a segment time drawn from those samples; the
/// range is the p50 and p75 of the rounds' ends. Pure: the draws come from a fixed seed, so the same events, issues,
/// dependencies, limits and time give the same numbers.
/// </summary>
public static class DeliveryEta
{
    public const int LookbackDays = 30;

    /// <summary>The fewest merged tickets a core lane needs before its quantiles are believed.</summary>
    public const int MinSamples = 3;

    /// <summary>How many times the queue is simulated.</summary>
    public const int Rounds = 200;

    /// <summary>
    /// A usage limit that resets later than this is no note (ADR-180): providers' windows are hours to a week, so a longer block
    /// is how the factory works now, and the newest samples were measured with it.
    /// </summary>
    public static readonly TimeSpan ResetNoteWithin = TimeSpan.FromDays(7);

    public const string Merged = "merged";
    public const string UiLabel = Scheduler.UiLabel;
    private const string Planned = "planned";
    private const string Refining = "refining";
    private const string Critique = "critique";
    private const string Ready = "ready";
    private const string DesignStatus = EventReader.DesignStatus;
    private const string InDev = "in-dev";
    private const string InReview = "in-review";
    private const string ReadyToMerge = "ready-to-merge";

    /// <summary>The statuses whose tickets the automated queue counts.</summary>
    public static readonly IReadOnlySet<string> Counted = new HashSet<string>(StringComparer.Ordinal)
    {
        Planned, Refining, Critique, Ready, DesignStatus, InDev, InReview, ReadyToMerge,
    };

    /// <summary>One product's ETA: its tickets alone with the whole tick_parallel, from its own history or, too short, every product's.</summary>
    public static DeliveryEtaView Product(IReadOnlyList<JsonObject> events, EtaScope scope, DashboardLimits limits, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(scope);
        var history = History.Read(events, now);
        var own = history.For(scope.Repo);
        var fallback = !own.Sufficient;
        return Estimate(events, [scope], fallback ? history.For(null) : own, fallback, limits, now);
    }

    /// <summary>The whole factory's ETA: every product's tickets together, each in its own lanes, all in one tick_parallel.</summary>
    public static DeliveryEtaView Whole(IReadOnlyList<JsonObject> events, IReadOnlyList<EtaScope> scopes, DashboardLimits limits, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(scopes);
        return Estimate(events, scopes, History.Read(events, now).For(null), false, limits, now);
    }

    private static DeliveryEtaView Estimate(IReadOnlyList<JsonObject> events, IReadOnlyList<EtaScope> scopes, Segments segments, bool fallback,
        DashboardLimits limits, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(limits);
        var moves = Moves(events);
        var queue = new List<Ticket>();
        int waiting = 0, unclaimed = 0, blocked = 0;
        var blockers = new List<string>();
        foreach (var scope in scopes)
        {
            var c = Classify(scope, moves);
            queue.AddRange(c.Queue);
            waiting += c.Waiting;
            unclaimed += c.Unclaimed;
            blocked += c.Blocked;
            blockers.AddRange(c.Blockers.Select(b => (scopes.Count > 1 ? scope.Repo.Split('/')[^1] : "") + "#" + b.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        var by = string.Join(", ", blockers);
        var note = ResetNote(events, now);
        if (!segments.Sufficient)
        {
            return new DeliveryEtaView(null, null, queue.Count, waiting, blocked, by, unclaimed, segments.SampleSize, fallback, false, note);
        }

        var ends = Simulate(queue, segments, moves, limits, now);
        return new DeliveryEtaView(Round(Metrics.Quantile(ends, 0.50)!.Value), Round(Metrics.Quantile(ends, 0.75)!.Value), queue.Count, waiting, blocked, by, unclaimed,
            segments.SampleSize, fallback, true, note);
    }

    private static double Round(double hours) => Math.Round(hours, 1, MidpointRounding.AwayFromZero);

    /// <summary>A ticket the simulation runs, in the status its work goes on from, with the counted tickets it waits for.</summary>
    private sealed record Ticket(string Repo, int Number, string Status, bool Ui, bool High, IReadOnlyList<int> Deps);

    private sealed record Split(List<Ticket> Queue, int Waiting, int Unclaimed, int Blocked, IReadOnlyList<int> Blockers);

    /// <summary>Splits a product's open issues into the tickets the simulation runs and the ones it can't, and why.</summary>
    private static Split Classify(EtaScope scope, Dictionary<(string Repo, int Issue), List<(DateTimeOffset At, string? From, string To, JsonObject E)>> moves)
    {
        var open = new Dictionary<int, StatusIssue>();
        foreach (var i in scope.Issues)
        {
            open.TryAdd(i.Number, i);
        }

        string? StatusOf(StatusIssue i) => i.Statuses is [var s] ? s : null;
        bool Waits(StatusIssue i) => StatusOf(i) == TransitionRules.NeedsHuman
            || (StatusOf(i) == ReadyToMerge && i.Labels.Contains("attention:needs-human", StringComparer.Ordinal))
            || (StatusOf(i) is { } s && Counted.Contains(s) && scope.WaitingForYou.Contains(i.Number));

        // ADR-180: a ticket in needs-human still has its work ahead; it goes on from where it was escalated
        string? WorkOf(StatusIssue i) => StatusOf(i) == TransitionRules.NeedsHuman
            ? moves.GetValueOrDefault((scope.Repo, i.Number))?.LastOrDefault(m => m.To == TransitionRules.NeedsHuman).From
            : StatusOf(i);

        var waiting = open.Values.Count(Waits);
        var candidates = open.Values.Where(i => WorkOf(i) is { } s && Counted.Contains(s)).OrderBy(i => i.Number).ToList();
        var ids = candidates.Select(i => i.Number).ToHashSet();

        // a ticket already in the dev lane waits for nothing more; the rest wait for what they have not yet entered
        var deps = candidates.ToDictionary(i => i.Number, i => (IReadOnlyList<int>)(WorkOf(i) is Planned or Refining or Critique or Ready
            ? [.. (scope.Dependencies.GetValueOrDefault(i.Number) ?? []).Where(d => d != i.Number).Distinct().Order()]
            : []));

        // an open dependency no lane works on (a decision, an idea, a plan) holds its tickets for a time nobody can measure
        bool Outside(int d) => open.TryGetValue(d, out var dep) && !ids.Contains(d) && StatusOf(dep) is not (Merged or "deployed");
        var unclaimed = scope.Unclaimed.Where(ids.Contains).ToHashSet();
        var stuck = new HashSet<int>(unclaimed);
        var blockers = new SortedSet<int>();
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var i in candidates)
            {
                var holds = deps[i.Number].Where(d => Outside(d) || unclaimed.Contains(d)).ToList();
                blockers.UnionWith(holds);
                if ((holds.Count > 0 || deps[i.Number].Any(stuck.Contains)) && stuck.Add(i.Number))
                {
                    changed = true;
                }
            }
        }

        // a dependency cycle never resolves: peel off what can finish, and what is left holds itself
        var left = ids.Except(stuck).ToHashSet();
        var resolved = new HashSet<int>();
        changed = true;
        while (changed)
        {
            changed = false;
            foreach (var n in left.Where(n => !resolved.Contains(n) && deps[n].All(d => !left.Contains(d) || resolved.Contains(d))).ToList())
            {
                changed |= resolved.Add(n);
            }
        }

        var cycle = left.Except(resolved).ToList();
        stuck.UnionWith(cycle);
        blockers.UnionWith(cycle);
        var queue = candidates.Where(i => resolved.Contains(i.Number))
            .Select(i => new Ticket(scope.Repo, i.Number, WorkOf(i)!, i.Labels.Contains(UiLabel, StringComparer.Ordinal),
                i.Labels.Contains(OpenIssue.PriorityLabel, StringComparer.Ordinal), [.. deps[i.Number].Where(resolved.Contains)]))
            .ToList();
        return new Split(queue, waiting, unclaimed.Count, stuck.Count - unclaimed.Count, [.. blockers]);
    }

    /// <summary>Each issue's moves (to_status) in time order, by repo and issue.</summary>
    private static Dictionary<(string Repo, int Issue), List<(DateTimeOffset At, string? From, string To, JsonObject E)>> Moves(IReadOnlyList<JsonObject> events)
    {
        var moves = new Dictionary<(string, int), List<(DateTimeOffset, string?, string, JsonObject)>>();
        foreach (var e in events)
        {
            if (e["to_status"]?.ToString() is not { Length: > 0 } to || Spend.Ts(e) is not { } at
                || e["issue"] is not JsonValue v || !v.TryGetValue<int>(out var issue))
            {
                continue;
            }

            var key = (e["repo"]?.ToString() ?? "", issue);
            if (!moves.TryGetValue(key, out var list))
            {
                moves[key] = list = [];
            }

            list.Add((at, e["from_status"]?.ToString(), to, e));
        }

        foreach (var list in moves.Values)
        {
            // the same events in any order give the same moves: by time, ties by their JSON
            list.Sort((a, b) => a.Item1 != b.Item1 ? a.Item1.CompareTo(b.Item1) : string.CompareOrdinal(a.Item4.ToJsonString(), b.Item4.ToJsonString()));
        }

        return moves;
    }

    /// <summary>The wall-clock hours of one pipeline segment, from its first move into <paramref name="from"/> to its first later move into <paramref name="to"/>.</summary>
    private static double? Segment(List<(DateTimeOffset At, string? From, string To, JsonObject E)> moves, string from, string to)
    {
        var start = moves.FindIndex(m => m.To == from);
        if (start < 0)
        {
            return null;
        }

        var end = moves.FindIndex(start + 1, m => m.To == to);
        if (end < 0)
        {
            return null;
        }

        var (a, b) = (moves[start].At, moves[end].At);
        return Math.Max(0, (b - a).TotalHours);
    }

    /// <summary>The segments' samples, from the tickets merged in the window, for one repo or every repo.</summary>
    private sealed class History
    {
        private readonly List<(string Repo, Dictionary<string, double> Hours)> _merged = [];
        private readonly List<(string Repo, double Hours)> _designRuns = [];

        public static History Read(IReadOnlyList<JsonObject> events, DateTimeOffset now)
        {
            var from = now.AddDays(-LookbackDays);
            var h = new History();
            foreach (var ((repo, _), moves) in Moves(events).OrderBy(m => m.Key.Repo, StringComparer.Ordinal).ThenBy(m => m.Key.Issue))
            {
                if (!moves.Any(m => m.To == Merged && m.At >= from && m.At < now))
                {
                    continue;
                }

                var hours = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (var (a, b) in Pairs)
                {
                    if (Segment(moves, a, b) is { } x)
                    {
                        hours[a + ">" + b] = x;
                    }
                }

                h._merged.Add((repo, hours));
            }

            foreach (var e in events)
            {
                if (e["stage"]?.ToString() == "ux_designer" && e["model"] is JsonValue && Spend.Ts(e) is { } at && at >= from && at < now
                    && e["duration_ms"] is JsonValue d && d.TryGetValue<long>(out var ms))
                {
                    h._designRuns.Add((e["repo"]?.ToString() ?? "", ms / 3_600_000.0));
                }
            }

            return h;
        }

        public Segments For(string? repo)
        {
            bool Mine(string r) => repo is null || r == repo;
            var samples = Pairs.ToDictionary(p => p.From + ">" + p.To,
                p => (IReadOnlyList<double>)[.. _merged.Where(m => Mine(m.Repo) && m.Hours.ContainsKey(p.From + ">" + p.To)).Select(m => m.Hours[p.From + ">" + p.To])],
                StringComparer.Ordinal);
            return new Segments(samples, [.. _designRuns.Where(d => Mine(d.Repo)).Select(d => d.Hours)]);
        }
    }

    private static readonly IReadOnlyList<(string From, string To)> Pairs =
    [
        (Refining, Ready), (Critique, Ready), (DesignStatus, Ready), (InDev, Merged), (InReview, Merged), (ReadyToMerge, Merged),
    ];

    /// <summary>One sample set's quantiles per segment.</summary>
    private sealed record Segments(IReadOnlyDictionary<string, IReadOnlyList<double>> Samples, IReadOnlyList<double> DesignRuns)
    {
        public int SampleSize => Math.Min(Samples[Refining + ">" + Ready].Count, Samples[InDev + ">" + Merged].Count);

        public bool Sufficient => SampleSize >= MinSamples;

        /// <summary>Each segment's samples; one with too few takes its lane's.</summary>
        public Pools All()
        {
            IReadOnlyList<double> Of(string from, string to, IReadOnlyList<double> fallback) =>
                Samples[from + ">" + to] is { Count: >= MinSamples } xs ? xs : fallback;

            var spec = Of(Refining, Ready, []);
            var dev = Of(InDev, Merged, []);
            return new Pools(spec, Of(Critique, Ready, spec), Of(DesignStatus, Ready, DesignRuns), dev, Of(InReview, Merged, dev), Of(ReadyToMerge, Merged, dev));
        }
    }

    /// <summary>The measured hours from each status a ticket can be in to the end of its lane.</summary>
    private sealed record Pools(IReadOnlyList<double> Spec, IReadOnlyList<double> Critique, IReadOnlyList<double> Design, IReadOnlyList<double> Dev,
        IReadOnlyList<double> Review, IReadOnlyList<double> Merge);

    /// <summary>
    /// A drawn time, less what already passed. Only the samples that took longer than that say how long is left; past every
    /// sample nothing does, and a fresh draw is a fairer guess than "done now".
    /// </summary>
    private static double Draw(IReadOnlyList<double> pool, double elapsed, ref uint state)
    {
        if (pool.Count == 0)
        {
            return 0;
        }

        state = unchecked((state * 1664525u) + 1013904223u);   // a fixed generator, so a runtime update can't change the numbers
        var u = state / 4294967296.0;
        var longer = elapsed <= 0 ? pool : [.. pool.Where(x => x > elapsed)];
        return longer.Count == 0 ? pool[(int)(u * pool.Count)] : longer[(int)(u * longer.Count)] - Math.Max(0, elapsed);
    }

    private enum Phase
    {
        WaitSpec,
        Spec,
        WaitDev,
        Design,
        Dev,
        Merge,
        Done,
    }

    private sealed class Sim(Ticket t)
    {
        public Ticket T { get; } = t;
        public Phase Phase { get; set; }
        public double End { get; set; }
        public double SpecHours { get; set; }
        public double DesignHours { get; set; }
        public double DevHours { get; set; }
        public bool Started { get; set; }
        public bool Building { get; set; }
        public IReadOnlyList<Sim> Deps { get; set; } = [];
    }

    /// <summary>Runs the queue through the lanes <see cref="Rounds"/> times; each round's hours until its last ticket is merged.</summary>
    private static List<double> Simulate(List<Ticket> queue, Segments segments, Dictionary<(string Repo, int Issue), List<(DateTimeOffset At, string? From, string To, JsonObject E)>> moves,
        DashboardLimits limits, DateTimeOffset now)
    {
        var pools = segments.All();
        var facts = queue.Select(t =>
        {
            // the samples run from the first move into a status, so the time already spent does too
            var mine = moves.GetValueOrDefault((t.Repo, t.Number)) ?? [];
            var into = mine.FindIndex(m => m.To == t.Status);
            return (Ticket: t, Elapsed: into < 0 || mine[into].At >= now ? 0 : (now - mine[into].At).TotalHours, Design: t.Ui && !DesignApproved(mine));
        }).ToList();
        var state = 159u;
        var ends = new List<double>(Rounds);
        for (var round = 0; round < Rounds; round++)
        {
            var sims = new List<Sim>(facts.Count);
            foreach (var (t, elapsed, design) in facts)
            {
                var s = new Sim(t) { SpecHours = Draw(pools.Spec, 0, ref state), DesignHours = design ? Draw(pools.Design, 0, ref state) : 0, DevHours = Draw(pools.Dev, 0, ref state) };
                (s.Phase, var pool) = t.Status switch
                {
                    Planned => (Phase.WaitSpec, null),
                    Ready => (Phase.WaitDev, null),
                    Refining => (Phase.Spec, pools.Spec),
                    Critique => (Phase.Spec, pools.Critique),
                    DesignStatus => (Phase.Design, pools.Design),
                    InDev => (Phase.Dev, pools.Dev),
                    InReview => (Phase.Dev, pools.Review),
                    _ => (Phase.Merge, pools.Merge),
                };
                (s.Started, s.Building) = (pool is not null, s.Phase is Phase.Dev or Phase.Merge);
                s.End = pool is null ? 0 : Draw(pool, elapsed, ref state);
                sims.Add(s);
            }

            ends.Add(Run(sims, limits));
        }

        return ends;
    }

    /// <summary>One round: the hours until its last ticket is merged.</summary>
    private static double Run(List<Sim> sims, DashboardLimits limits)
    {
        var slots = Math.Max(1, limits.TickParallel);
        var wipSpec = Math.Max(1, limits.WipRefining);
        var wipDev = Math.Max(1, limits.WipInDev);
        var byKey = sims.ToDictionary(s => (s.T.Repo, s.T.Number));
        foreach (var s in sims)
        {
            s.Deps = [.. s.T.Deps.Select(d => byKey[(s.T.Repo, d)])];
        }

        var order = sims.OrderBy(s => s.Started ? 0 : 1).ThenBy(s => s.T.High ? 0 : 1).ThenBy(s => s.T.Repo, StringComparer.Ordinal).ThenBy(s => s.T.Number).ToList();
        double clock = 0, last = 0;
        bool Active(Sim s) => s.Phase is Phase.Spec or Phase.Design or Phase.Dev;
        while (true)
        {
            // finish what ends now
            foreach (var s in order.Where(s => s.Phase is Phase.Spec or Phase.Design or Phase.Dev or Phase.Merge && s.End <= clock))
            {
                switch (s.Phase)
                {
                    case Phase.Spec:
                        s.Phase = Phase.WaitDev;
                        break;
                    case Phase.Design:
                        (s.Phase, s.End, s.Building) = (Phase.Dev, clock + s.DevHours, true);
                        break;
                    default:
                        s.Phase = Phase.Done;
                        last = clock;
                        break;
                }
            }

            // start what may start now, in order
            var started = false;
            foreach (var s in order.Where(s => s.Phase is Phase.WaitSpec or Phase.WaitDev))
            {
                if (order.Count(Active) >= slots)
                {
                    break;
                }

                var spec = s.Phase == Phase.WaitSpec;
                // ADR-091: a spec starts once each dependency is being built; ADR-155: building once each is merged
                var met = spec ? s.Deps.All(d => d.Building) : s.Deps.All(d => d.Phase == Phase.Done);
                if (!met || order.Count(o => o.T.Repo == s.T.Repo && (spec ? o.Phase == Phase.Spec : o.Phase is Phase.Design or Phase.Dev)) >= (spec ? wipSpec : wipDev))
                {
                    continue;
                }

                started = true;
                if (spec)
                {
                    (s.Phase, s.End) = (Phase.Spec, clock + s.SpecHours);
                }
                else if (s.DesignHours > 0)
                {
                    (s.Phase, s.End) = (Phase.Design, clock + s.DesignHours);
                }
                else
                {
                    (s.Phase, s.End, s.Building) = (Phase.Dev, clock + s.DevHours, true);
                }
            }

            if (started)
            {
                continue;   // a start may let another start at the same time (a dependency entered in-dev): look again first
            }

            var running = order.Where(s => s.Phase is Phase.Spec or Phase.Design or Phase.Dev or Phase.Merge).Select(s => s.End).DefaultIfEmpty(double.NaN).Min();
            if (double.IsNaN(running))
            {
                return last;   // all done; the classification left no ticket that can't start
            }

            clock = running;
        }
    }

    /// <summary>Whether the ticket's design was approved since its last move into design, as <c>EventReader.DesignOf</c> reads it.</summary>
    private static bool DesignApproved(List<(DateTimeOffset At, string? From, string To, JsonObject E)> moves)
    {
        var approved = false;
        string? escalatedFrom = null;
        foreach (var m in moves)
        {
            if (m.To == DesignStatus)
            {
                approved = false;
            }

            if (m.To == TransitionRules.NeedsHuman)
            {
                escalatedFrom = m.From;
            }
            else if (m.From == TransitionRules.NeedsHuman && m.To == Ready && escalatedFrom == DesignStatus)
            {
                approved = true;
            }
            else if (m.From == DesignStatus && m.To == Ready && m.E["outcome"]?.ToString() == "style_approved")
            {
                approved = true;
            }
        }

        return approved;
    }

    /// <summary>Each provider family's active usage-limit reset (ADR-152), as a fact; null with none.</summary>
    private static string? ResetNote(IReadOnlyList<JsonObject> events, DateTimeOffset now)
    {
        var known = LimitResets.Known(events, now).Where(k => k.Value.Until - now <= ResetNoteWithin).ToList();
        return known.Count == 0
            ? null
            : string.Join("; ", known.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => $"{k.Key}'s usage limit resets in {StatusReport.Span(k.Value.Until - now)}"))
                + ": throughput may be slower until then";
    }
}
