using System.Text.Json.Nodes;
using Factory.Core.Notify;
using Factory.Core.Plans;
using Factory.Core.Stages;
using Factory.Core.Transitions;

namespace Factory.Core.Ui;

/// <summary>
/// How long the open automated queue takes (ADR-159): a p50–p75 range in hours, with what is left out because it waits on
/// Daniel or on nothing that moves. The hours are null when the history is too short (<see cref="Sufficient"/> false).
/// </summary>
public sealed record DeliveryEtaView(
    double? P50Hours, double? P75Hours, int TicketsCounted, int WaitingForYou, int BlockedOnHuman, int Unclaimed,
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
/// A deterministic delivery ETA for the open tickets (ADR-159). Each pipeline segment's automated wall time is measured
/// from the moves of the tickets merged in the last <see cref="LookbackDays"/> days, with every stay in needs-human taken
/// out. The open tickets then run through a simulation of the scheduler's two lanes (budgets.yml wip_refining and
/// wip_in_dev, per product) inside one tick_parallel, once with every segment's p50 and once with its p75. Pure: the
/// same events, issues, dependencies, limits and time give the same numbers.
/// </summary>
public static class DeliveryEta
{
    public const int LookbackDays = 30;

    /// <summary>The fewest merged tickets a core lane needs before its quantiles are believed.</summary>
    public const int MinSamples = 3;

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
        var queue = new List<Ticket>();
        int waiting = 0, blocked = 0, unclaimed = 0;
        foreach (var scope in scopes)
        {
            var (tickets, w, b, u) = Classify(scope);
            queue.AddRange(tickets);
            waiting += w;
            blocked += b;
            unclaimed += u;
        }

        var note = ResetNote(events, now);
        if (!segments.Sufficient)
        {
            return new DeliveryEtaView(null, null, queue.Count, waiting, blocked, unclaimed, segments.SampleSize, fallback, false, note);
        }

        var moves = Moves(events);
        var p50 = Simulate(queue, segments.At(0.50), moves, limits, now);
        var p75 = Simulate(queue, segments.At(0.75), moves, limits, now);
        return new DeliveryEtaView(Round(p50), Round(Math.Max(p50, p75)), queue.Count, waiting, blocked, unclaimed, segments.SampleSize, fallback, true, note);
    }

    private static double Round(double hours) => Math.Round(hours, 1, MidpointRounding.AwayFromZero);

    /// <summary>A ticket of the automated queue, with the counted tickets it waits for.</summary>
    private sealed record Ticket(string Repo, int Number, string Status, bool Ui, bool High, IReadOnlyList<int> Deps);

    /// <summary>Splits a product's open issues into the automated queue and the counts left out, and why.</summary>
    private static (List<Ticket> Queue, int Waiting, int Blocked, int Unclaimed) Classify(EtaScope scope)
    {
        var open = new Dictionary<int, StatusIssue>();
        foreach (var i in scope.Issues)
        {
            open.TryAdd(i.Number, i);
        }

        string? StatusOf(StatusIssue i) => i.Statuses is [var s] ? s : null;
        bool Waits(StatusIssue i) => StatusOf(i) == TransitionRules.NeedsHuman
            || (StatusOf(i) == ReadyToMerge && i.Labels.Contains("attention:needs-human", StringComparer.Ordinal))
            || (StatusOf(i) is { } s && (Counted.Contains(s) || s == TransitionRules.NeedsHuman) && scope.WaitingForYou.Contains(i.Number));

        var waiting = open.Values.Where(Waits).Select(i => i.Number).ToHashSet();
        var candidates = open.Values.Where(i => !waiting.Contains(i.Number) && StatusOf(i) is { } s && Counted.Contains(s)).OrderBy(i => i.Number).ToList();
        var ids = candidates.Select(i => i.Number).ToHashSet();

        // a ticket already in the dev lane waits for nothing more; the rest wait for what they have not yet entered
        IReadOnlyList<int> DepsOf(StatusIssue i) => StatusOf(i) is Planned or Refining or Critique or Ready
            ? [.. (scope.Dependencies.GetValueOrDefault(i.Number) ?? []).Where(d => d != i.Number).Distinct().Order()]
            : [];

        var human = new HashSet<int>();
        var stuck = scope.Unclaimed.Where(ids.Contains).ToHashSet();
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var i in candidates.Where(i => !human.Contains(i.Number)))
            {
                foreach (var d in DepsOf(i))
                {
                    if (waiting.Contains(d) || human.Contains(d))
                    {
                        human.Add(i.Number);
                        stuck.Remove(i.Number);
                        changed = true;
                        break;
                    }

                    // an open dependency outside the queue that is not done (an idea, a proposal, a rejected issue) moves on no lane here
                    var outside = open.TryGetValue(d, out var dep) && !ids.Contains(d) && StatusOf(dep) is not (Merged or "deployed");
                    if ((outside || stuck.Contains(d)) && stuck.Add(i.Number))
                    {
                        changed = true;
                    }
                }
            }
        }

        // a dependency cycle never resolves: peel off what can finish, and what is left waits on Daniel to untangle it
        var left = candidates.Where(i => !human.Contains(i.Number) && !stuck.Contains(i.Number)).Select(i => i.Number).ToHashSet();
        var resolved = new HashSet<int>();
        changed = true;
        while (changed)
        {
            changed = false;
            foreach (var i in candidates.Where(i => left.Contains(i.Number) && !resolved.Contains(i.Number)))
            {
                if (DepsOf(i).All(d => !left.Contains(d) || resolved.Contains(d)))
                {
                    resolved.Add(i.Number);
                    changed = true;
                }
            }
        }

        human.UnionWith(left.Except(resolved));
        var queue = candidates.Where(i => resolved.Contains(i.Number))
            .Select(i => new Ticket(scope.Repo, i.Number, StatusOf(i)!, i.Labels.Contains(UiLabel, StringComparer.Ordinal),
                i.Labels.Contains(OpenIssue.PriorityLabel, StringComparer.Ordinal), [.. DepsOf(i).Where(resolved.Contains)]))
            .ToList();
        return (queue, waiting.Count, human.Count, stuck.Count);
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

    /// <summary>The automated hours of one pipeline segment, from its first move into <paramref name="from"/> to its first later move into <paramref name="to"/>.</summary>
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
        return Math.Max(0, ((b - a) - HumanTime(moves, a, b)).TotalHours);
    }

    /// <summary>The time in [<paramref name="a"/>, <paramref name="b"/>] the ticket spent in needs-human.</summary>
    private static TimeSpan HumanTime(List<(DateTimeOffset At, string? From, string To, JsonObject E)> moves, DateTimeOffset a, DateTimeOffset b)
    {
        var total = TimeSpan.Zero;
        DateTimeOffset? since = null;
        foreach (var m in moves)
        {
            if (m.To == TransitionRules.NeedsHuman)
            {
                since ??= m.At;
            }
            else if (since is { } s)
            {
                var (from, until) = (s > a ? s : a, m.At < b ? m.At : b);
                if (until > from)
                {
                    total += until - from;
                }

                since = null;
            }
        }

        return total;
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

        public Hours At(double q)
        {
            double Of(string from, string to, Func<double> fallback) =>
                Samples[from + ">" + to] is { Count: >= MinSamples } xs ? Metrics.Quantile(xs, q)!.Value : fallback();

            var spec = Of(Refining, Ready, () => 0);
            var dev = Of(InDev, Merged, () => 0);
            return new Hours(spec, Of(Critique, Ready, () => spec), Of(DesignStatus, Ready, () => Metrics.Quantile(DesignRuns, q) ?? 0),
                dev, Of(InReview, Merged, () => dev), Of(ReadyToMerge, Merged, () => dev));
        }
    }

    /// <summary>One quantile's remaining hours from each status a ticket can be in.</summary>
    private sealed record Hours(double Spec, double Critique, double Design, double Dev, double Review, double Merge);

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
        public double DesignHours { get; set; }
        public double DevHours { get; set; }
        public bool Started { get; set; }
        public double? DevAt { get; set; }
        public double? DoneAt { get; set; }
    }

    /// <summary>Runs the queue through the lanes and returns the hours until the last ticket is merged.</summary>
    private static double Simulate(List<Ticket> queue, Hours h, Dictionary<(string Repo, int Issue), List<(DateTimeOffset At, string? From, string To, JsonObject E)>> moves,
        DashboardLimits limits, DateTimeOffset now)
    {
        var slots = Math.Max(1, limits.TickParallel);
        var wipSpec = Math.Max(1, limits.WipRefining);
        var wipDev = Math.Max(1, limits.WipInDev);
        var sims = new List<Sim>();
        foreach (var t in queue)
        {
            var mine = moves.GetValueOrDefault((t.Repo, t.Number)) ?? [];
            // ADR-159: the automated time already spent in the status comes off its remaining time
            var into = mine.FindLastIndex(m => m.To == t.Status);
            var elapsed = into < 0 || mine[into].At >= now ? 0 : ((now - mine[into].At) - HumanTime(mine, mine[into].At, now)).TotalHours;
            double Left(double hours) => Math.Max(0, hours - elapsed);
            var design = t.Ui && !DesignApproved(mine) ? h.Design : 0;
            var s = new Sim(t) { DesignHours = design, DevHours = h.Dev };
            switch (t.Status)
            {
                case Planned:
                    s.Phase = Phase.WaitSpec;
                    break;
                case Refining or Critique:
                    (s.Phase, s.End, s.Started) = (Phase.Spec, Left(t.Status == Refining ? h.Spec : h.Critique), true);
                    break;
                case Ready:
                    s.Phase = Phase.WaitDev;
                    break;
                case DesignStatus:
                    (s.Phase, s.End, s.Started, s.DevAt) = (Phase.Design, Left(h.Design), true, null);
                    break;
                case InDev or InReview:
                    (s.Phase, s.End, s.Started, s.DevAt) = (Phase.Dev, Left(t.Status == InDev ? h.Dev : h.Review), true, 0);
                    break;
                default:
                    (s.Phase, s.End, s.Started, s.DevAt) = (Phase.Merge, Left(h.Merge), true, 0);
                    break;
            }

            sims.Add(s);
        }

        var byKey = sims.ToDictionary(s => (s.T.Repo, s.T.Number));
        var order = sims.OrderBy(s => s.Started ? 0 : 1).ThenBy(s => s.T.High ? 0 : 1).ThenBy(s => s.T.Repo, StringComparer.Ordinal).ThenBy(s => s.T.Number).ToList();
        double clock = 0, last = 0;
        bool Active(Sim s) => s.Phase is Phase.Spec or Phase.Design or Phase.Dev;
        for (var guard = 0; guard < 100_000; guard++)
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
                        (s.Phase, s.End, s.DevAt) = (Phase.Dev, clock + s.DevHours, clock);
                        break;
                    default:
                        (s.Phase, s.DoneAt) = (Phase.Done, clock);
                        last = Math.Max(last, clock);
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
                var lane = order.Count(o => o.T.Repo == s.T.Repo && (spec ? o.Phase == Phase.Spec : o.Phase is Phase.Design or Phase.Dev));
                var deps = s.T.Deps.Select(d => byKey[(s.T.Repo, d)]).ToList();
                // ADR-091: a spec starts once each dependency is being built; ADR-155: building once each is merged
                var met = spec ? deps.All(d => d.DevAt is not null) : deps.All(d => d.Phase == Phase.Done);
                if (!met || lane >= (spec ? wipSpec : wipDev))
                {
                    continue;
                }

                started = true;
                if (spec)
                {
                    (s.Phase, s.End) = (Phase.Spec, clock + h.Spec);
                }
                else if (s.DesignHours > 0)
                {
                    (s.Phase, s.End) = (Phase.Design, clock + s.DesignHours);
                }
                else
                {
                    (s.Phase, s.End, s.DevAt) = (Phase.Dev, clock + s.DevHours, clock);
                }
            }

            if (order.All(s => s.Phase == Phase.Done))
            {
                break;
            }

            var next = order.Where(s => s.Phase is Phase.Spec or Phase.Design or Phase.Dev or Phase.Merge).Select(s => s.End).DefaultIfEmpty(double.NaN).Min();
            if (double.IsNaN(next))
            {
                break;   // nothing runs and nothing can start: the classification left no such ticket, so this is only a guard
            }

            if (!started)
            {
                clock = next;   // a start may let another start at the same time (a dependency entered in-dev): look again first
            }
        }

        return last;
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
        var known = LimitResets.Known(events, now);
        return known.Count == 0
            ? null
            : string.Join("; ", known.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => $"{k.Key}'s usage limit resets in {StatusReport.Span(k.Value.Until - now)}"))
                + ": throughput may be slower until then";
    }
}
