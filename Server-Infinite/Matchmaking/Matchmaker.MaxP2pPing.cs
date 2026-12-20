namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-18 max P2P ping] A player's own limit on the cab-to-cab ping of the room (ONLINE_MATCHMAKING.md "Max P2P ping").
/// <list type="bullet">
/// <item>Each player picks Any / 80 / 120 / 160 / 200 ms (presence <c>maxP2pPingMs</c>; omitted = Any, so old Clients never limit
/// anyone). A team uses its strictest member.</item>
/// <item>A room forms only if every human pair is at or under the stricter of the two sides' CURRENT limits.</item>
/// <item>Pair ping: a fresh measured cab-to-cab sample when one is on file (post-battle <c>POST /tag/room/peer-rtt</c>, live
/// <c>POST /tag/room/ping</c> or pre-battle samples, the cache shared with ping-aware pairing and the hard cap), else the server
/// estimate (A's RTT + B's RTT + the server hop). Unknown never blocks.</item>
/// <item>Each side's limit loosens one choice at every <see cref="MaxP2pWidenSteps"/> of its OWN wait and is dropped at the last,
/// so waits stay bounded and a long-waiting player cannot pull a fresh strict player into a far room.</item>
/// <item>Player-created rooms ignore it. The 30 s <see cref="QualityFallback"/> drops it only when
/// <see cref="MaxP2pPastQualityFallback"/> is false (policy). The human-first relaxed pass keeps it, like the measured hard cap.</item>
/// <item>A strict player never blocks others: only rooms that include them are held, every other room is still tried.</item>
/// </list>
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>Honor players' max P2P ping (ConnectionFilter.MaxP2pPing).</summary>
    public bool MaxP2pPing { get; set; } = true;

    /// <summary>Seconds of a search's own wait at which its limit loosens one choice; dropped at the last (ConnectionFilter.MaxP2pPingWidenSteps).</summary>
    public double[] MaxP2pWidenSteps { get; set; } = (double[])Models.Config.ConnectionFilterConfigurations.DefaultMaxP2pPingWidenSteps.Clone();

    /// <summary>POLICY: true = the 30 s quality fallback leaves the max P2P ping in force until the player's own widen steps drop it
    /// (ConnectionFilter.MaxP2pPingPastQualityFallback).</summary>
    public bool MaxP2pPastQualityFallback { get; set; } = true;

    /// <summary>Minimum RTT samples behind a post-battle p50 (ConnectionFilter.PeerRttMinSamples).</summary>
    public int PeerRttMinSamples { get; set; } = 10;

    /// <summary>Oldest post-battle sample accepted, in seconds (ConnectionFilter.PeerRttMaxAgeSeconds).</summary>
    public double PeerRttMaxAgeSeconds { get; set; } = 600;

    /// <summary>Times a legal room was held back by a player's max P2P ping (diagnostics / tests).</summary>
    public int MaxP2pDefers { get; private set; }

    /// <summary>Post-battle peer samples kept (diagnostics / tests).</summary>
    public int PeerRttReports { get; private set; }

    /// <summary>Search time of searches that ended in a room, with the preference on (any limit chosen) vs off (Any).</summary>
    public sealed record MaxP2pWaitStats(int SearchesOn, double WaitOnTotal, double WaitOnMax, int SearchesOff, double WaitOffTotal, double WaitOffMax)
    {
        public double WaitOnAvg => SearchesOn == 0 ? 0 : WaitOnTotal / SearchesOn;
        public double WaitOffAvg => SearchesOff == 0 ? 0 : WaitOffTotal / SearchesOff;
    }

    private int _p2pOnN, _p2pOffN;
    private double _p2pOnSum, _p2pOnMax, _p2pOffSum, _p2pOffMax;
    private readonly HashSet<(uint, uint)> _maxP2pLogged = new();

    /// <summary>Telemetry: search time with the preference on vs off (since start).</summary>
    public MaxP2pWaitStats MaxP2pStats
    {
        get { lock (_gate) return new(_p2pOnN, _p2pOnSum, _p2pOnMax, _p2pOffN, _p2pOffSum, _p2pOffMax); }
    }

    private int MaxP2pStepCount => MaxP2pWidenSteps?.Count(s => s > 0) ?? 0;

    /// <summary>Call under <c>_gate</c>. The strictest limit (ms) a unit's humans chose through their minimum bars (0 = none), before widening.</summary>
    private int UnitMaxP2pChosen(Unit u)
    {
        var best = 0;
        foreach (var pc in UnitP2pMembers(u))
        {
            var m = ConnectionFilter.BarsP2pLimitMs(ConnectionFilter.CleanMinBars(pc.ChosenMinBars), PairBarsRttMs);
            if (m > 0 && (best == 0 || m < best)) best = m;
        }
        return best;
    }

    private IEnumerable<PlayerConn> UnitP2pMembers(Unit u)
    {
        var i = -1;
        foreach (var (c, p) in u.Clients.Zip(u.Players))
        {
            i++;
            if (!Unit.IsHuman(c)) continue;
            if (u.Remote != null) { yield return i < u.Remote.Conns.Length ? u.Remote.Conns[i] : PlayerConn.Default; continue; }
            var am = p.BanapassportAmId;
            if (ConnectionOf is null || am == 0) continue;
            PlayerConn pc;
            try { pc = ConnectionOf(am); } catch (Exception) { pc = PlayerConn.Default; }
            yield return pc;
        }
    }

    /// <summary>The bars widening steps that apply to a pair: the cross-server steps when either side is on another server.</summary>
    private IReadOnlyList<double> P2pWidenSteps(Unit a, Unit b) => IsCrossPair(a, b) ? CrossWidenSteps : ConnFilterWidenSteps;

    /// <summary>
    /// Call under <c>_gate</c>. The unit's cab-to-cab limit now (0 = none) against side <paramref name="other"/>: each member's chosen
    /// minimum bars, loosened exactly as the bars filter loosens it (one bar per widening step of the unit's OWN wait, dropped at the
    /// last step; frozen by "Never widen my search"), then turned into ms with the pair-bar thresholds. When <paramref name="relaxed"/>
    /// (the human-first relaxed pass, the wait fallback or the legacy WidenAfterSeconds skipped the connection filter for this pair),
    /// every member is judged as if every widening step had passed, so only a never-widen member keeps its limit.
    /// </summary>
    private int UnitMaxP2p(Unit u, Unit other, double now, bool relaxed)
    {
        var steps = P2pWidenSteps(u, other);
        var nSteps = steps.Count(s => s > 0);
        var own = ConnectionFilter.WidenLevel(now - u.Created, steps);
        var best = 0;
        foreach (var pc in UnitP2pMembers(u))
        {
            var level = pc.NoWiden ? 0 : relaxed ? FullyWidenedLevel : own;
            var bars = ConnectionFilter.Widen(ConnPref.Anyone, ConnectionFilter.CleanMinBars(pc.ChosenMinBars), level, nSteps).MinBars;
            var m = ConnectionFilter.BarsP2pLimitMs(bars, PairBarsRttMs);
            if (m > 0 && (best == 0 || m < best)) best = m;
        }
        return best;
    }

    /// <summary>True when this pair's connection filter was skipped by a relaxing pass, so only never-widen limits remain.</summary>
    private bool P2pRelaxed(Unit a, Unit b, double now)
    {
        if (IgnoreQualityLimits(a, b, now)) return true;
        var waited = now - Math.Min(a.Created, b.Created);
        return ConnFilterEnabled && ConnFilterWidenAfter > 0 && waited >= ConnFilterWidenAfter;
    }

    /// <summary>Call under <c>_gate</c>. Pair ping for the preference: the worst fresh measured sample between the two sides' humans,
    /// else the server estimate. Null = unknown.</summary>
    private (double? Ms, bool Measured) P2pPairRtt(Unit a, Unit b, double now)
    {
        double? worst = null;
        foreach (var amA in HumanAms(a))
            foreach (var amB in HumanAms(b))
                if (LookupPeerRtt(amA, amB, now) is double r && (worst is null || r > worst)) worst = r;
        return worst is not null ? (worst, true) : (ServerPairEstimate(a, b, now), false);
    }

    /// <summary>Call under <c>_gate</c>. False when some human pair of this grouping is over the stricter side's current limit.</summary>
    private bool MaxP2pAllows(IReadOnlyList<Unit> units, double now)
    {
        if (!MaxP2pPing || units.Count < 2) return true;
        for (var i = 0; i < units.Count; i++)
            for (var j = i + 1; j < units.Count; j++)
            {
                Unit a = units[i], b = units[j];
                var relaxed = P2pRelaxed(a, b, now);
                var li = UnitMaxP2p(a, b, now, relaxed);
                var lj = UnitMaxP2p(b, a, now, relaxed);
                var limit = li <= 0 ? lj : lj <= 0 ? li : Math.Min(li, lj);
                if (limit <= 0) continue;
                if (a.CustomRoomId > 0 && b.CustomRoomId > 0) continue;                              // player-created room
                if (a.Pair && b.Pair && a.World == OnlineTagWorld && b.World == OnlineTagWorld) continue;   // chosen partners
                if (a.ShopTag != null && a.ShopTag == b.ShopTag && InStoreWorlds.Contains(a.World)) continue;   // one shop LAN
                var (rtt, measured) = P2pPairRtt(a, b, now);
                if (rtt is null || rtt <= limit) continue;
                var key = (Math.Min(a.LeaderNode, b.LeaderNode), Math.Max(a.LeaderNode, b.LeaderNode));
                if (_maxP2pLogged.Count > 4096) _maxP2pLogged.Clear();
                if (_maxP2pLogged.Add(key))
                {
                    MaxP2pDefers++;
                    Log?.Invoke($"max-p2p: node={a.LeaderNode} (limit {Lim(li)}) and node={b.LeaderNode} (limit {Lim(lj)}) kept apart: " +
                                $"{(measured ? "measured" : "estimated")} {rtt:0} ms > {limit} ms " +
                                $"(waited {now - a.Created:0.#}s / {now - b.Created:0.#}s)");
                }
                return false;
            }
        return true;
    }

    private static string Lim(int ms) => ms > 0 ? $"{ms} ms" : "any";

    /// <summary>Call under <c>_gate</c> when a room forms: search time with the preference on vs off, and one log line when any side chose a limit.</summary>
    private void NoteMaxP2pRoom(IReadOnlyList<Unit> units, double now)
    {
        if (units.Count == 0 || units.All(u => u.CustomRoomId > 0)) return;
        NotePeerRttUse(units, now);
        var parts = new List<string>();
        foreach (var u in units)
        {
            if (!u.Clients.Any(Unit.IsHuman)) continue;
            var chosen = UnitMaxP2pChosen(u);
            var waited = Math.Max(0, now - u.Created);
            if (chosen > 0) { _p2pOnN++; _p2pOnSum += waited; _p2pOnMax = Math.Max(_p2pOnMax, waited); }
            else { _p2pOffN++; _p2pOffSum += waited; _p2pOffMax = Math.Max(_p2pOffMax, waited); }
            parts.Add($"{u.LeaderNode}:{Lim(chosen)}→{Lim(UnitMaxP2p(u, u, now, false))}/{waited:0.#}s");
        }
        if (!units.Any(u => UnitMaxP2pChosen(u) > 0)) return;
        double? worst = null; var measured = false;
        for (var i = 0; i < units.Count; i++)
            for (var j = i + 1; j < units.Count; j++)
                if (P2pPairRtt(units[i], units[j], now) is { Ms: double r } p && (worst is null || r > worst)) { worst = r; measured = p.Measured; }
        var st = new MaxP2pWaitStats(_p2pOnN, _p2pOnSum, _p2pOnMax, _p2pOffN, _p2pOffSum, _p2pOffMax);
        Log?.Invoke($"max-p2p: room [{string.Join(" ", parts)}] worst pair {(worst is null ? "unknown" : $"{(measured ? "" : "~")}{worst:0} ms")}" +
                    $"{(_qualityFallbackPass ? " (quality fallback)" : "")}; avg search on {st.WaitOnAvg:0.#}s (n={st.SearchesOn}) off {st.WaitOffAvg:0.#}s (n={st.SearchesOff})");
    }

    /// <summary>[presence reply] A searching pilot's chosen and current limit (null = not searching here).</summary>
    public (int Chosen, int Now)? SearchMaxP2p(uint pilotId, double now)
    {
        if (pilotId == 0) return null;
        lock (_gate)
        {
            var u = _queue.FirstOrDefault(x => x.Room == null && x.AmIds.Contains(pilotId));
            return u is null ? null : (UnitMaxP2pChosen(u), MaxP2pPing ? UnitMaxP2p(u, u, now, false) : 0);
        }
    }

    /// <summary>
    /// POST /tag/room/peer-rtt: after a battle, a Client reports the battle's p50 cab-to-cab RTT from its card (<paramref name="reporterPk"/>,
    /// a seat of this server's own card) to other seats (per-room serial keys). Kept as a measured sample measured <c>ageSeconds</c> ago
    /// in the shared pair-RTT cache (hashed card keys, bounded, <see cref="PingAwarePeerTtlSeconds"/>). Unknown rooms / seats, too few
    /// samples, too old or out-of-range values are ignored. Returns how many samples were kept.
    /// </summary>
    public int NoteRoomPeerRtt(uint roomId, string? reporterPk, IReadOnlyList<(string? Sk, int? P50Ms, int? Samples, double? AgeSeconds)> peers, double now) =>
        NoteRoomPeerRtt(roomId, reporterPk, peers.Select(p => (p.Sk, p.P50Ms, (int?)null, p.Samples, p.AgeSeconds)).ToList(), now);

    /// <summary>Same, with the optional battle p95 (used only by <see cref="PairSeparateMetric"/> "p95" and the log). Every peer row logs one
    /// sanitized <c>ROOM-PEERRTT</c> line (room, host, pair tag, p50 / p95 / samples / age, kept or why not); a kept row over
    /// <see cref="PairSeparateRttMs"/> records a pair separation.</summary>
    public int NoteRoomPeerRtt(uint roomId, string? reporterPk, IReadOnlyList<(string? Sk, int? P50Ms, int? P95Ms, int? Samples, double? AgeSeconds)> peers, double now)
    {
        if (roomId == 0 || reporterPk is not { Length: 16 } || peers.Count == 0) return 0;
        lock (_gate)
        {
            if (!_curRooms.TryGetValue(roomId, out var cr)) return 0;
            var reporter = cr.Seats.FirstOrDefault(s => s.PilotKey == reporterPk);
            if (reporter is not { AmId: not 0, Foreign: false }) return 0;
            var ra = PeerRttKey(reporter.AmId);
            var host = cr.Host is null || cr.Host == SelfHome ? "self" : Short(cr.Host);
            var kept = 0;
            foreach (var (sk, p50, p95, n, age) in peers.Take(8))
            {
                if (sk is not { Length: 16 }) continue;
                var target = cr.Seats.FirstOrDefault(s => s.Human && s.Serial.Length > 0 && SeatSerialKey(cr.RoomId, s.Serial) == sk);
                // a peer's seat seen from home has no card id of its own; the profile its home shared carries the pilot id
                var am = target is null ? 0 : target.AmId != 0 ? target.AmId : target.Pub?.PilotId ?? 0;
                if (am == 0 || am == reporter.AmId) continue;   // not a seat of this room: nothing to name
                int? p95c = p95 is >= 1 and <= 5000 ? p95 : null;
                string? why = p50 is not (>= 1 and <= 1000) ? "p50 out of range"
                    : n is not int samples || samples < Math.Max(1, PeerRttMinSamples) ? "too few samples"
                    : age is not double ag0 || double.IsNaN(ag0) || ag0 < 0 || ag0 > PeerRttMaxAgeSeconds ? "too old or no age"
                    : null;
                var line = $"ROOM-PEERRTT room={roomId} host={host} pair={PairTag(reporter.AmId, am)} p50={(p50?.ToString() ?? "-")} " +
                           $"p95={(p95c?.ToString() ?? "-")} n={(n?.ToString() ?? "-")} age={(age is double a1 && double.IsFinite(a1) ? $"{a1:0.#}s" : "-")}";
                if (why is not null) { Log?.Invoke(line + $" dropped ({why})"); continue; }
                var ag = age!.Value;
                RememberPeerRtt(ra, PeerRttKey(am), p50!.Value, now - ag);
                kept++;
                Log?.Invoke(line + " kept");
                NotePairSeparation(reporter.AmId, am, p50.Value, p95c, roomId, now - ag, now);
            }
            PeerRttReports += kept;
            return kept;
        }
    }
}
