namespace ServerInfinite.Matchmaking;

/// <summary>
/// [exvs2-lobbies 2026-11-23] Ping tiebreak (ONLINE_MATCHMAKING.md "Ping tiebreak"). Among rooms that already pass every
/// filter, prefer the one whose worst estimated pair ping is lower, in buckets, AFTER all-human / CPU and same-flag
/// (ranked: after level fairness) but BEFORE first-come-first-served order.
/// <list type="bullet">
/// <item>Pair estimate = A's RTT to this matchmaker + B's RTT to it + the server hop for another server's unit, the same
/// estimate the cross-server filter uses (<see cref="HopBetween"/>). A team counts as its worst member.</item>
/// <item>Unknown RTT is neutral: a pair with no estimate is left out of the room's worst pair (it neither helps nor
/// hurts); a room with no known pair scores bucket 0.</item>
/// <item>Bucketed (<see cref="PingTiebreakBucketMs"/>), so a few ms never beat queue order.</item>
/// <item>Starvation cap: a room holding a unit that has waited <see cref="PingTiebreakMaxWaitSeconds"/> or more scores
/// bucket 0, so that unit is matched by plain FIFO again.</item>
/// </list>
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>Prefer lower estimated pair ping among valid rooms (ConnectionFilter.PingTiebreak).</summary>
    public bool PingTiebreak { get; set; } = true;

    /// <summary>Bucket width in ms of the worst pair estimate (ConnectionFilter.PingTiebreakBucketMs). Differences inside
    /// one bucket don't count.</summary>
    public double PingTiebreakBucketMs { get; set; } = 20;

    /// <summary>A unit that has searched this long goes back to plain FIFO (ConnectionFilter.PingTiebreakMaxWaitSeconds;
    /// 0 = no cap).</summary>
    public double PingTiebreakMaxWaitSeconds { get; set; } = 30;

    /// <summary>Times the tiebreak picked a different room / partner than plain FIFO would have (diagnostics / tests).</summary>
    public int PingTiebreakPicks { get; private set; }

    private bool PingOn => PingTiebreak && PingTiebreakBucketMs > 0;

    private bool PingOverdue(Unit u, double now) => PingTiebreakMaxWaitSeconds > 0 && now - u.Created >= PingTiebreakMaxWaitSeconds;

    private double? PingUnitRtt(Unit u, double now, Dictionary<Unit, double?>? cache)
    {
        if (cache != null && cache.TryGetValue(u, out var hit)) return hit;
        double? r;
        try { r = UnitConn(u, now).RttMs; }
        catch (Exception) { r = null; }
        if (r is < 0) r = null;
        if (cache != null) cache[u] = r;
        return r;
    }

    /// <summary>Estimated pair ping in ms (null = unknown): A's RTT + B's RTT + the server hop between their homes.</summary>
    private double? PingPairEstimate(Unit a, Unit b, double now, Dictionary<Unit, double?>? cache = null)
    {
        var ra = PingUnitRtt(a, now, cache);
        var rb = PingUnitRtt(b, now, cache);
        if (ra is null || rb is null) return null;
        var hop = HopBetween(a, b);
        return hop is null ? null : ra + rb + hop;
    }

    /// <summary>The room's ping bucket: floor(worst known pair estimate / bucket). 0 when the tiebreak is off, when a unit
    /// is past the starvation cap, or when no pair is known.</summary>
    private double PingTerm(IReadOnlyList<Unit> units, double now, Dictionary<Unit, double?>? cache = null)
    {
        if (!PingOn) return 0;
        foreach (var u in units) if (PingOverdue(u, now)) return 0;
        double? worst = null;
        for (var i = 0; i < units.Count; i++)
            for (var j = i + 1; j < units.Count; j++)
                if (PingPairEstimate(units[i], units[j], now, cache) is double e && (worst is null || e > worst)) worst = e;
        return worst is null ? 0 : Math.Floor(worst.Value / PingTiebreakBucketMs);
    }

    /// <summary>Two-cabinet worlds (1on1, pair): candidates in FIFO order, stably re-ordered by the pair's ping bucket
    /// (FIFO when off or when <paramref name="a"/> is past the cap). Lazy, so the caller's predicate runs as before.</summary>
    private IEnumerable<Unit> PingOrder(Unit a, IEnumerable<Unit> candidates, double now)
    {
        if (!PingOn || PingOverdue(a, now)) return candidates;
        var list = candidates.ToList();
        var cache = new Dictionary<Unit, double?>();
        return list.Select((u, i) => (u, i, t: ReferenceEquals(u, a) ? 0 : PingTerm(new[] { a, u }, now, cache)))
                   .OrderBy(x => x.t).ThenBy(x => x.i).Select(x => x.u).ToList();
    }

    /// <summary>Picks the first candidate in ping order that passes <paramref name="ok"/> (the caller's predicate, run
    /// lazily in that order). Logs and counts a pick that jumped ahead of earlier (FIFO) searchers.</summary>
    private Unit? PingPick(Unit a, IEnumerable<Unit> candidates, double now, Func<Unit, bool> ok)
    {
        var list = candidates as IReadOnlyList<Unit> ?? candidates.ToList();
        var pick = PingOrder(a, list, now).FirstOrDefault(ok);
        if (pick == null || !PingOn || PingOverdue(a, now)) return pick;
        var at = -1;
        for (var i = 0; i < list.Count; i++) if (ReferenceEquals(list[i], pick)) { at = i; break; }
        var t = PingTerm(new[] { a, pick }, now);
        var jumped = list.Take(Math.Max(0, at)).Count(u => PingTerm(new[] { a, u }, now) > t);
        if (jumped > 0)
        {
            PingTiebreakPicks++;
            Log?.Invoke($"ping-tiebreak: node={a.LeaderNode} paired with node={pick.LeaderNode} (~{Fmt(PingPairEstimate(a, pick, now))}), " +
                        $"ahead of {jumped} earlier searcher(s) with a higher ping bucket");
        }
        return pick;
    }

    private static string Fmt(double? ms) => ms is null ? "?" : $"{ms:0}ms";
}
