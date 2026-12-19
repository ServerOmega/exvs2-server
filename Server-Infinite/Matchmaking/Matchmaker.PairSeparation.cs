namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-19 lag separation] "Avoid laggy players" (ONLINE_MATCHMAKING.md "Avoid laggy players"): when a post-battle report
/// (POST /tag/room/peer-rtt) says two players' cab-to-cab ping was over <see cref="PairSeparateRttMs"/> (default 290 ms, battle p50),
/// the server remembers that pair for <see cref="PairSeparateCooldownSeconds"/> (default 60 min). While either player of the pair has
/// chosen "Avoid laggy players" (presence <c>avoidLagPairs</c>), the matchmaker keeps them out of the same room, so one bad link does
/// not lag a whole 4-player room.
/// <list type="bullet">
/// <item>"on" (recommended): every other room is tried first; once either side has searched <see cref="PairSeparateHoldSeconds"/>
/// (default 30 s) and the pair is the only way to fill a room, the final quality-fallback pass lets them meet.</item>
/// <item>"always": never in the same room during the cooldown (the search may time out). <see cref="PairSeparateAllowAlways"/> = false
/// turns "always" into "on" (policy for ServerOmega).</item>
/// <item>The stricter of the two players' choices applies. The human-first relaxed pass keeps the hold. Player-created rooms ignore it.</item>
/// <item>The pair record is kept whatever the players chose (keys are the salted card hashes of the pair-RTT cache; memory only;
/// at most <see cref="PairSeparateMax"/> pairs).</item>
/// </list>
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>Separate a pair whose reported battle ping is over this (ms). 0 = off (ConnectionFilter.PairSeparateRttMs).</summary>
    public double PairSeparateRttMs { get; set; } = 290;

    /// <summary>"p50" (default) or "p95": which battle statistic is compared (ConnectionFilter.PairSeparateMetric). p95 falls back to
    /// p50 when a Client sends no p95.</summary>
    public string PairSeparateMetric { get; set; } = "p50";

    /// <summary>How long a separation lasts (s) (ConnectionFilter.PairSeparateCooldownSeconds; 0 = off).</summary>
    public double PairSeparateCooldownSeconds { get; set; } = 3600;

    /// <summary>"on": how long either side must have searched before a separated pair may meet as the only full room
    /// (ConnectionFilter.PairSeparateHoldSeconds). Applied in the final quality-fallback pass, so never earlier than QualityFallbackSeconds.</summary>
    public double PairSeparateHoldSeconds { get; set; } = 30;

    /// <summary>POLICY: players may pick "always" (never meet during the cooldown). false = "always" acts as "on"
    /// (ConnectionFilter.PairSeparateAllowAlways).</summary>
    public bool PairSeparateAllowAlways { get; set; } = true;

    /// <summary>The strictest "Avoid laggy players" choice of a unit's humans (0 off, 1 on, 2 always).</summary>
    private int UnitAvoidLag(Unit u)
    {
        var best = 0;
        for (var i = 0; i < u.Clients.Count && i < u.Players.Count; i++)
        {
            if (!Unit.IsHuman(u.Clients[i])) continue;
            PlayerConn pc;
            if (u.Remote != null) pc = i < u.Remote.Conns.Length ? u.Remote.Conns[i] : PlayerConn.Default;
            else
            {
                var am = u.Players[i].BanapassportAmId;
                if (ConnectionOf is null || am == 0) continue;
                try { pc = ConnectionOf(am); } catch (Exception) { pc = PlayerConn.Default; }
            }
            best = Math.Max(best, Math.Clamp(pc.AvoidLag, 0, 2));
        }
        return !PairSeparateAllowAlways && best > 1 ? 1 : best;
    }

    public const int PairSeparateMax = 4096;

    /// <summary>Separations recorded / rooms skipped for one / fallback rooms that let a separated pair meet (diagnostics / tests).</summary>
    public int PairSeparations { get; private set; }
    public int PairSeparationHolds { get; private set; }
    public int PairSeparationFallbacks { get; private set; }

    private readonly Dictionary<(string A, string B), (double Until, int Ms, string Metric, uint Room)> _pairSeparations = new();
    private readonly HashSet<(string, string)> _pairSeparationLogged = new();

    private static (string, string) PairKey(string a, string b) => string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);

    /// <summary>Short, salted tag of a pair for logs (never a card id; the same pair always gets the same tag).</summary>
    private static string PairTag(uint amA, uint amB)
    {
        var (a, b) = PairKey(PeerRttKey(amA), PeerRttKey(amB));
        return Hash($"exvs2-pair-log-v1|{a}|{b}")[..8];
    }

    private bool PairSeparateOn => PairSeparateRttMs > 0 && PairSeparateCooldownSeconds > 0;

    /// <summary>Call under <c>_gate</c>. A kept post-battle sample: record a separation when it is over the threshold.</summary>
    private void NotePairSeparation(uint amA, uint amB, int p50, int? p95, uint roomId, double measuredAt, double now)
    {
        if (!PairSeparateOn) return;
        var useP95 = string.Equals(PairSeparateMetric, "p95", StringComparison.OrdinalIgnoreCase) && p95 is not null;
        var ms = useP95 ? p95!.Value : p50;
        if (ms <= PairSeparateRttMs) return;
        var until = measuredAt + PairSeparateCooldownSeconds;
        if (until <= now) return;
        var key = PairKey(PeerRttKey(amA), PeerRttKey(amB));
        if (_pairSeparations.TryGetValue(key, out var old) && old.Until >= until) return;
        _pairSeparations[key] = (until, ms, useP95 ? "p95" : "p50", roomId);
        _pairSeparationLogged.Remove(key);
        PairSeparations++;
        if (_pairSeparations.Count > PairSeparateMax)
            foreach (var k in _pairSeparations.OrderBy(kv => kv.Value.Until).Take(_pairSeparations.Count - PairSeparateMax).Select(kv => kv.Key).ToList())
                _pairSeparations.Remove(k);
        Log?.Invoke($"pair-separate: pair={PairTag(amA, amB)} recorded from room={roomId} ({(useP95 ? "p95" : "p50")} {ms} ms > {PairSeparateRttMs:0} ms), " +
                    $"remembered for {Math.Max(0, until - now) / 60:0} min (kept apart when either player chose Avoid laggy players)");
    }

    /// <summary>Tests / tools: record a separation directly (as a post-battle report over the threshold would).</summary>
    public void NotePairSeparation(uint amA, uint amB, int rttMs, double now)
    {
        if (amA == 0 || amB == 0 || amA == amB) return;
        lock (_gate) NotePairSeparation(amA, amB, rttMs, null, 0, now, now);
    }

    /// <summary>Call under <c>_gate</c> (from <see cref="Compatible"/>). False while a separated pair would share this room.</summary>
    private bool PairSeparationAllowed(Unit a, Unit b, double now)
    {
        if (!PairSeparateOn || _pairSeparations.Count == 0) return true;
        if (a.CustomRoomId > 0 && b.CustomRoomId > 0) return true;
        var choice = Math.Max(UnitAvoidLag(a), UnitAvoidLag(b));
        if (choice == 0) return true;
        foreach (var amA in HumanAms(a))
            foreach (var amB in HumanAms(b))
            {
                if (amA == amB) continue;
                var key = PairKey(PeerRttKey(amA), PeerRttKey(amB));
                if (!_pairSeparations.TryGetValue(key, out var s)) continue;
                if (s.Until <= now) { _pairSeparations.Remove(key); continue; }
                // "on": the final fallback pass (a player is past the quality wait and no other full room was found) after the hold
                var fallback = choice == 1 && _qualityFallbackFailedPairs && (QualityOverdue(a, now) || QualityOverdue(b, now)) &&
                               Math.Max(now - a.Created, now - b.Created) >= PairSeparateHoldSeconds;
                if (_pairSeparationLogged.Count > 4096) _pairSeparationLogged.Clear();
                if (fallback)
                {
                    if (_pairSeparationLogged.Add((key.Item1 + "|fb", key.Item2)))
                        Log?.Invoke($"pair-separate: pair={PairTag(amA, amB)} node={a.LeaderNode} and node={b.LeaderNode} allowed: only room after the " +
                                    $"{Math.Max(PairSeparateHoldSeconds, QualityFallbackLimit):0} s hold ({s.Metric} {s.Ms} ms, {Math.Max(0, s.Until - now) / 60:0} min left)");
                    continue;
                }
                if (_pairSeparationLogged.Add(key))
                {
                    PairSeparationHolds++;
                    Log?.Invoke($"pair-separate: pair={PairTag(amA, amB)} node={a.LeaderNode} and node={b.LeaderNode} kept apart " +
                                $"({s.Metric} {s.Ms} ms > {PairSeparateRttMs:0} ms in room={s.Room}, {Math.Max(0, s.Until - now) / 60:0} min left, " +
                                $"choice {ConnectionFilter.AvoidLagName(choice)})");
                }
                return false;
            }
        return true;
    }

    /// <summary>Call under <c>_gate</c> when a room forms: one line when the pair-RTT cache had a measured sample for any pair of it,
    /// and a count when a separated pair was let in by the final fallback.</summary>
    private void NotePeerRttUse(IReadOnlyList<Unit> units, double now)
    {
        var parts = new List<string>();
        var separated = false;
        for (var i = 0; i < units.Count; i++)
            for (var j = i + 1; j < units.Count; j++)
                foreach (var amA in HumanAms(units[i]))
                    foreach (var amB in HumanAms(units[j]))
                    {
                        if (amA == amB) continue;
                        if (LookupPeerRtt(amA, amB, now) is double r) parts.Add($"{PairTag(amA, amB)}={r:0}ms");
                        if (PairSeparateOn && _pairSeparations.TryGetValue(PairKey(PeerRttKey(amA), PeerRttKey(amB)), out var s) && s.Until > now)
                            separated = true;
                    }
        if (separated) PairSeparationFallbacks++;
        if (parts.Count == 0 && !separated) return;
        Log?.Invoke($"peer-rtt: room [{string.Join(",", units.SelectMany(u => u.NodeIds))}] measured pairs {(parts.Count == 0 ? "none" : string.Join(" ", parts))}" +
                    (separated ? " (includes a separated pair: quality fallback)" : ""));
    }
}
