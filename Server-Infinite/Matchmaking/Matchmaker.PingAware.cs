namespace ServerInfinite.Matchmaking;

/// <summary>
/// [exvs2-lobbies 2026-11-29] Ping-aware pairing (ONLINE_MATCHMAKING.md "Ping-aware pairing"). Optional filter, off by
/// default, on top of the ping tiebreak: a room whose estimated worst-pair latency is above a member's cap is held back. Each search has its own cap,
/// which rises with its own wait so nobody waits forever, and a long-waiting player cannot pull a fresh one in.
/// <list type="bullet">
/// <item>Pair latency prefers a measured P2P sample (a previous match's <c>POST /tag/room/ping</c>, or
/// <see cref="NotePeerRtt"/>) when one is still fresh; otherwise A's RTT + B's RTT + the server hop, the same estimate
/// the ping tiebreak / cross-server filter uses.</item>
/// <item>Unknown latency never blocks (old Client, no probes, unknown hop, no peer sample).</item>
/// <item>Each unit's cap is <see cref="PingAwareStartMs"/> + <see cref="PingAwareRelaxMsPerSecond"/> × its own wait, optionally
/// clamped by <see cref="PingAwareMaxMs"/>, and dropped for that unit once its wait reaches
/// <see cref="PingAwareMaxWaitSeconds"/>. A room must be at or under every remaining cap.</item>
/// <item>Only already-legal rooms are scored: Mix still needs 4 humans and never falls back to 1v1 / CPU fill; Class
/// paired teams stay out of the solo pool; CrossWorldTeamRooms is unchanged; a waiting pair never gets a CPU fill from
/// this filter.</item>
/// </list>
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>Hold back rooms whose worst-pair latency is above the wait-relaxed cap (ConnectionFilter.PingAwarePairing).</summary>
    public bool PingAwarePairing { get; set; }

    /// <summary>Starting cap in ms (ConnectionFilter.PingAwareStartMs).</summary>
    public double PingAwareStartMs { get; set; } = 80;

    /// <summary>How many ms the cap rises per second of this search's own wait (ConnectionFilter.PingAwareRelaxMsPerSecond).</summary>
    public double PingAwareRelaxMsPerSecond { get; set; } = 4;

    /// <summary>Optional ceiling on the rising cap, until the max-wait drop (ConnectionFilter.PingAwareMaxMs; 0 = none).</summary>
    public double PingAwareMaxMs { get; set; }

    /// <summary>Once this search has waited this long, it no longer constrains the room (ConnectionFilter.PingAwareMaxWaitSeconds;
    /// 0 = never drop, the cap just keeps rising).</summary>
    public double PingAwareMaxWaitSeconds { get; set; } = 45;

    /// <summary>How long a measured P2P sample is reused for later pairings (ConnectionFilter.PingAwarePeerTtlSeconds;
    /// 0 = do not reuse).</summary>
    public double PingAwarePeerTtlSeconds { get; set; } = 1800;

    /// <summary>[2026-12-13 ping limit] Hard cap in ms on a MEASURED cab-to-cab ping (a reported pre-battle or live P2P sample) between two
    /// players of a room (ConnectionFilter.PingHardCapMs; 0 = off). The game itself refuses to start a match when its pre-battle ping
    /// check is over its limit (300 ms by default) and redoes the entry, so such a room can never start. Independent of
    /// <see cref="PingAwarePairing"/>; never relaxes with wait; a pair with no measured sample is never held.</summary>
    public double PingHardCapMs { get; set; } = 260;

    /// <summary>[2026-12-13 ping limit] Times a legal room was held back by <see cref="PingHardCapMs"/> (diagnostics / tests).</summary>
    public int PingHardCapDefers { get; private set; }
    private readonly HashSet<(uint, uint)> _pingHardCapLogged = new();

    /// <summary>Times a legal room was held back for being over the ping cap (diagnostics / tests).</summary>
    public int PingAwareDefers { get; private set; }

    /// <summary>Times a measured P2P sample was used instead of the server-RTT sum (diagnostics / tests).</summary>
    public int PingAwarePeerHits { get; private set; }

    private const int PeerRttMax = 4096;
    private readonly Dictionary<(string A, string B), (double Rtt, double At)> _peerRtt = new();
    private readonly HashSet<(uint, uint)> _pingAwareLogged = new();

    /// <summary>Stable in-memory key for a measured P2P sample. Not a card id; never logged or returned.</summary>
    public static string PeerRttKey(uint amId) => amId == 0 ? "" : Hash($"exvs2-peer-rtt-v1|{amId}");

    /// <summary>Tests / a future Client report: remember a measured P2P RTT between two pilots.</summary>
    public void NotePeerRtt(uint amA, uint amB, double rttMs, double now)
    {
        if (amA == 0 || amB == 0 || amA == amB) return;
        lock (_gate) RememberPeerRtt(PeerRttKey(amA), PeerRttKey(amB), rttMs, now);
    }

    /// <summary>Call under <c>_gate</c>.</summary>
    /// <param name="worstWithin">[2026-12-21 ping filters] Pre-battle samples: a lower sample within this many seconds of the kept one
    /// does not replace it (the other direction of the same check, or a second report of a refused room).</param>
    private void RememberPeerRtt(string a, string b, double rttMs, double now, double worstWithin = 0)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || a == b) return;
        var key = string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);
        // [2026-12-18 max P2P ping] a sample measured earlier (a post-battle report with its age) never replaces a newer one
        var had = _peerRtt.TryGetValue(key, out var old);
        if (had && old.At > now) return;
        if (had && worstWithin > 0 && now - old.At <= worstWithin && old.Rtt >= rttMs) return;
        _peerRtt[key] = (Math.Clamp(rttMs, 0, 5000), now);
        if (_peerRtt.Count <= PeerRttMax) return;
        foreach (var k in _peerRtt.OrderBy(kv => kv.Value.At).Take(_peerRtt.Count - PeerRttMax).Select(kv => kv.Key).ToList())
            _peerRtt.Remove(k);
    }

    /// <summary>Call under <c>_gate</c>.</summary>
    private double? LookupPeerRtt(uint amA, uint amB, double now)
    {
        if (amA == 0 || amB == 0 || amA == amB || PingAwarePeerTtlSeconds <= 0) return null;
        var ka = PeerRttKey(amA);
        var kb = PeerRttKey(amB);
        if (ka.Length == 0 || kb.Length == 0) return null;
        var key = string.CompareOrdinal(ka, kb) < 0 ? (ka, kb) : (kb, ka);
        if (!_peerRtt.TryGetValue(key, out var v)) return null;
        if (now - v.At > PingAwarePeerTtlSeconds) { _peerRtt.Remove(key); return null; }
        return v.Rtt;
    }

    private double? PeerRttBetween(Unit a, Unit b, double now)
    {
        double? worst = null;
        foreach (var amA in HumanAms(a))
            foreach (var amB in HumanAms(b))
                if (LookupPeerRtt(amA, amB, now) is double r && (worst is null || r > worst))
                    worst = r;
        if (worst is not null) PingAwarePeerHits++;
        return worst;
    }

    private static IEnumerable<uint> HumanAms(Unit u)
    {
        for (var i = 0; i < u.Clients.Count && i < u.Players.Count; i++)
            if (Unit.IsHuman(u.Clients[i]) && u.Players[i].BanapassportAmId != 0)
                yield return u.Players[i].BanapassportAmId;
    }

    /// <summary>Pair latency in ms (null = unknown): measured P2P when fresh, else the server-RTT sum + hop.</summary>
    private double? PairLatency(Unit a, Unit b, double now, Dictionary<Unit, double?>? cache = null)
    {
        if (PeerRttBetween(a, b, now) is double peer) return peer;
        return ServerPairEstimate(a, b, now, cache);
    }

    /// <summary>A's RTT + B's RTT + the server hop (null = unknown). Used when no peer sample is on file.</summary>
    private double? ServerPairEstimate(Unit a, Unit b, double now, Dictionary<Unit, double?>? cache = null)
    {
        var ra = PingUnitRtt(a, now, cache);
        var rb = PingUnitRtt(b, now, cache);
        if (ra is null || rb is null) return null;
        var hop = HopBetween(a, b);
        return hop is null ? null : ra + rb + hop;
    }

    private double? WorstPairLatency(IReadOnlyList<Unit> units, double now, Dictionary<Unit, double?>? cache = null)
    {
        double? worst = null;
        for (var i = 0; i < units.Count; i++)
            for (var j = i + 1; j < units.Count; j++)
                if (PairLatency(units[i], units[j], now, cache) is double e && (worst is null || e > worst))
                    worst = e;
        return worst;
    }

    /// <summary>True when this pair skips the measured ping cap, exactly as #31 on main: both in a player-created room, or the
    /// wait fallback when either side has searched longer than <see cref="QualityFallbackSeconds"/>.</summary>
    private bool PingCapExempt(Unit a, Unit b, double now) =>
        a.CustomRoomId > 0 && b.CustomRoomId > 0 ||
        _qualityFallbackPass && (QualityOverdue(a, now) || QualityOverdue(b, now));

    /// <summary>Call under <c>_gate</c>. [2026-12-13 ping limit] False when two players of this grouping have a measured ping over
    /// <see cref="PingHardCapMs"/>. Only measured samples count (never the server-RTT estimate), and the cap does not move with wait.</summary>
    private bool PingHardCapAllows(IReadOnlyList<Unit> units, double now)
    {
        if (PingHardCapMs <= 0 || units.Count < 2) return true;
        for (var i = 0; i < units.Count; i++)
            for (var j = i + 1; j < units.Count; j++)
            {
                // #31 exemptions stay as on main: custom rooms at once, and the wait fallback after 30 s.
                // The human-first relaxed pass (before 30 s) still applies the measured cap.
                if (PingCapExempt(units[i], units[j], now)) continue;
                foreach (var amA in HumanAms(units[i]))
                    foreach (var amB in HumanAms(units[j]))
                    {
                        if (LookupPeerRtt(amA, amB, now) is not double r || r <= PingHardCapMs) continue;
                        var key = (Math.Min(units[i].LeaderNode, units[j].LeaderNode), Math.Max(units[i].LeaderNode, units[j].LeaderNode));
                        if (_pingHardCapLogged.Count > 4096) _pingHardCapLogged.Clear();
                        if (_pingHardCapLogged.Add(key))
                        {
                            PingHardCapDefers++;
                            Log?.Invoke($"ping-cap: held room [{string.Join(",", units.SelectMany(u => u.NodeIds))}] (measured {r:0} ms > {PingHardCapMs:0} ms cap)");
                        }
                        return false;
                    }
            }
        return true;
    }

    /// <summary>The wait-relaxed cap for one search (null = no cap: feature off, or this search has reached the
    /// max-wait drop). The floor is the greater of <see cref="PingAwareStartMs"/> and twice this search's own server
    /// RTT, so two similarly-far players may meet at once while a low-ping player still refuses a mixed room.</summary>
    public double? PingAwareCap(double waitedSeconds, double? ownRttMs = null)
    {
        if (!PingAwarePairing) return null;
        if (PingAwareMaxWaitSeconds > 0 && waitedSeconds >= PingAwareMaxWaitSeconds) return null;
        var floor = PingAwareStartMs;
        if (ownRttMs is > 0) floor = Math.Max(floor, 2 * ownRttMs.Value);
        var cap = floor + PingAwareRelaxMsPerSecond * Math.Max(0, waitedSeconds);
        if (PingAwareMaxMs > 0) cap = Math.Min(cap, PingAwareMaxMs);
        return Math.Max(0, cap);
    }

    /// <summary>Call under <c>_gate</c>. True when this already-legal grouping may form now. Each unit has its own cap
    /// from its own wait: a long-waiting player cannot pull a fresh one into a high-ping room. A unit past
    /// <see cref="PingAwareMaxWaitSeconds"/> no longer constrains the room.</summary>
    private bool PingAwareAllows(IReadOnlyList<Unit> units, double now, Dictionary<Unit, double?>? cache = null)
    {
        if (units.Count < 2) return true;
        if (_humanFirstRelax) return true;
        if (units.All(u => u.CustomRoomId > 0)) return true;
        if (_qualityFallbackPass && units.Any(u => QualityOverdue(u, now))) return true;
        if (!PingAwarePairing) return true;
        var worst = WorstPairLatency(units, now, cache);
        if (worst is null) return true;
        var rttCache = cache ?? new Dictionary<Unit, double?>();
        double? tightest = null;
        foreach (var u in units)
        {
            var cap = PingAwareCap(now - u.Created, PingUnitRtt(u, now, rttCache));
            if (cap is null) continue;
            if (tightest is null || cap < tightest) tightest = cap;
        }
        if (tightest is null || worst <= tightest) return true;
        var a = units.Min(u => u.LeaderNode);
        var b = units.Max(u => u.LeaderNode);
        if (_pingAwareLogged.Count > 4096) _pingAwareLogged.Clear();
        if (_pingAwareLogged.Add((a, b)))
        {
            PingAwareDefers++;
            var waited = units.Max(u => now - u.Created);
            Log?.Invoke($"ping-aware: held room [{string.Join(",", units.SelectMany(u => u.NodeIds))}] " +
                        $"(~{Fmt(worst)} > {tightest:0} ms cap, longest wait {waited:0.#}s)");
        }
        return false;
    }
}
