namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-18 max P2P ping] A player's own limit on the cab-to-cab ping of the room (ONLINE_MATCHMAKING.md "Max P2P ping").
/// <list type="bullet">
/// <item>Each player picks Any / 80 / 120 / 160 / 200 ms (presence <c>maxP2pPingMs</c>; omitted = Any, so old Clients never limit
/// anyone). A team uses its strictest member.</item>
/// <item>[2026-12-21 ping filters] A room forms only if EVERY human link of it (teammates and the other players' links included) is
/// at or under the strictest CURRENT limit of the room's players (<see cref="MaxP2pAllows"/>, Matchmaker.RoomLinks.cs).</item>
/// <item>Link ping: that link's own fresh measured cab-to-cab sample when one is on file (post-battle <c>POST /tag/room/peer-rtt</c>,
/// live <c>POST /tag/room/ping</c> or pre-battle samples, the cache shared with ping-aware pairing and the hard cap), else the server
/// estimate (A's RTT + B's RTT + the server hop). Unknown fails while a limit is in force, until
/// <see cref="UnknownPingWaitSeconds"/> of searching; after that a hop estimate or the normal matching rules decide.</item>
/// <item>Each side's max P2P ping loosens one choice at every <see cref="MaxP2pWidenSteps"/> of its OWN wait and is dropped at the last;
/// the bars limit widens with the bars filter. "Never widen my search" freezes both.</item>
/// <item>Player-created rooms ignore it. The 30 s <see cref="QualityFallback"/> drops the max P2P ping only when
/// <see cref="MaxP2pPastQualityFallback"/> is false (policy). The human-first relaxed pass keeps every limit.</item>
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

    /// <summary>Call under <c>_gate</c>. The strictest limit (ms) a unit's humans chose (minimum bars as ms, or max P2P ping; 0 = none), before widening.</summary>
    private int UnitMaxP2pChosen(Unit u)
    {
        var best = 0;
        foreach (var m in LinkMembers(u))
        {
            best = Stricter(best, ConnectionFilter.BarsP2pLimitMs(ConnectionFilter.CleanMinBars(m.Conn.ChosenMinBars), PairBarsRttMs));
            best = Stricter(best, ConnectionFilter.CleanMaxP2pMs(m.Conn.MaxP2pMs));
            if (best <= 0 && m.Conn.NoWiden && NoWidenP2pCeilingMs > 0) best = (int)Math.Round(NoWidenP2pCeilingMs);
        }
        return best;
    }

    /// <summary>Call under <c>_gate</c>. The unit's limit now on its own (0 = none): see <see cref="MemberP2pLimit"/>.</summary>
    private int UnitMaxP2p(Unit u, double now) => UnitLinkLimits(new[] { u }, new[] { LinkMembers(u) }, now)[0];

    /// <summary>Call under <c>_gate</c>. The worst link of a room: each human link's own measured sample, else its estimate.</summary>
    private (double? Ms, bool Measured) WorstLinkRtt(IReadOnlyList<Unit> units, double now)
    {
        double? worst = null; var measured = false;
        var members = units.SelectMany(LinkMembers).ToList();
        for (var i = 0; i < members.Count; i++)
            for (var j = i + 1; j < members.Count; j++)
                if (members[i].Am != members[j].Am && LinkRtt(members[i], members[j], now) is { Ms: double r } p && (worst is null || r > worst))
                { worst = r; measured = p.Measured; }
        return (worst, measured);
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
            parts.Add($"{u.LeaderNode}:{Lim(chosen)}→{Lim(UnitMaxP2p(u, now))}/{waited:0.#}s");
        }
        if (!units.Any(u => UnitMaxP2pChosen(u) > 0)) return;
        var (worst, measured) = WorstLinkRtt(units, now);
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
            return u is null ? null : (UnitMaxP2pChosen(u), MaxP2pPing ? UnitMaxP2p(u, now) : 0);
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
