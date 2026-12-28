namespace ServerInfinite.Matchmaking;

/// <summary>
/// Wait fallback for automatic matchmaking, and an immediate bypass for player-created rooms.
/// Connection-quality limits (link type, minimum bars, the team's weakest link and strictest filter, region, pair RTT,
/// measured ping cap, ping-aware cap, network realm, and a cross-server quality gate) are skipped once a player has been
/// searching longer than <see cref="QualityFallbackSeconds"/> and a full room of hard-compatible players is waiting.
/// The preferences that never loosen stay in force (Wired only with no Wi-Fi ever, "Same region only", and with
/// never-widen the minimum bars): see <see cref="ExplicitPrefsAllowed"/>. The first pass still prefers a legal
/// higher-quality room, so players who already fit are not held for this. Player-created rooms (custom, private,
/// password, friend) skip all of these limits at once. Game and Client version, mode, card bans and blocked players
/// stay in force. A pair that just failed to connect is still avoided while another full room exists.
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>ConnectionFilter.QualityFallback. On in server.json. The engine default matches that.</summary>
    public bool QualityFallback { get; set; } = true;

    /// <summary>Seconds a player must have been searching before the fallback (strictly longer). Default 30, under the 150 s match timeout.</summary>
    public double QualityFallbackSeconds { get; set; } = 30;

    /// <summary>Rooms formed by the wait fallback (not custom rooms, which never wait). Operator status.</summary>
    public int QualityFallbackRooms { get; private set; }

    private bool _qualityFallbackPass;
    private bool _qualityFallbackFailedPairs;

    private double QualityFallbackLimit => QualityFallbackSeconds <= 0 ? 0 : Math.Min(QualityFallbackSeconds, 3600);

    private bool QualityOverdue(Unit u, double now) =>
        QualityFallback && u.CustomRoomId <= 0 && now - u.Created > QualityFallbackLimit;

    /// <summary>True when this pair's connection-quality limits are not applied. Custom rooms always; the wait fallback when either side is overdue.</summary>
    private bool IgnoreQualityLimits(Unit a, Unit b, double now) =>
        _humanFirstRelax ||
        PlayerCreatedRoom(a, b) ||
        _qualityFallbackPass && (QualityOverdue(a, now) || QualityOverdue(b, now));

    private static bool PlayerCreatedRoom(Unit a, Unit b) => a.CustomRoomId > 0 && b.CustomRoomId > 0;

    private const int FullyWidenedLevel = 1 << 20;

    /// <summary>
    /// The preferences that never loosen, checked even when the human-first relaxed pass, the wait
    /// fallback or WidenAfterSeconds skip the rest of the connection filter: "Wired only, no Wi-Fi ever"
    /// (StrictWired), "Same region only" (whether or not the player chose never-widen), and with "Never widen my
    /// search" (NoWiden) the minimum bars. Each side is judged as if every widening step had passed, so only those
    /// preferences remain. Player-created rooms and chosen partners (online tag pair, same-shop in-store) are
    /// exempted by the callers before this.
    /// </summary>
    private bool ExplicitPrefsAllowed(Unit a, Unit b, double now, bool cross)
    {
        var steps = cross ? CrossWidenSteps : ConnFilterWidenSteps;
        var ca = UnitConn(a, now, steps, fullyWidened: true);
        var cb = UnitConn(b, now, steps, fullyWidened: true);
        var pairBarsOk = true;
        if (cross)
        {
            var need = Math.Max(ca.MinBars, cb.MinBars);
            var hop = HopBetween(a, b);
            double? pair = ca.RttMs is null || cb.RttMs is null || hop is null ? null : ca.RttMs + cb.RttMs + hop;
            pairBarsOk = need <= 0 || PairBars(pair) >= need;
        }
        var regionOk = ConnectionFilter.RegionAllowed(ca, cb);
        if (ConnectionFilter.PairAllowed(ca, cb) && ConnectionFilter.BarsAllowed(ca, cb) && pairBarsOk && regionOk) return true;
        ConnFilterBlocks++;
        var key = (Math.Min(a.LeaderNode, b.LeaderNode) | 0x40000000u, Math.Max(a.LeaderNode, b.LeaderNode));
        if (_connLogged.Count > 4096) _connLogged.Clear();
        if (_connLogged.Add(key))
            Log?.Invoke($"conn-filter (never-widen{(cross ? ", cross" : "")}): node={a.LeaderNode} ({ConnectionFilter.Name(ca.Kind)} {ca.Bars}b, {ConnectionFilter.Name(ca.Pref)} min{ca.MinBars}b) " +
                        $"and node={b.LeaderNode} ({ConnectionFilter.Name(cb.Kind)} {cb.Bars}b, {ConnectionFilter.Name(cb.Pref)} min{cb.MinBars}b) kept apart" +
                        (regionOk ? "" : $" (region {ca.Region ?? "-"}/{cb.Region ?? "-"})") + (pairBarsOk ? "" : " (pair bars)") +
                        (_humanFirstRelax ? " in human-first" : _qualityFallbackPass ? " in quality-fallback" : ""));
        return false;
    }

    private bool QualityFallbackDue(double now)
    {
        if (!QualityFallback) return false;
        foreach (var u in _queue)
            if (u.Room == null && QualityOverdue(u, now)) return true;
        foreach (var u in _remote.Values)
            if (u.Room == null && QualityOverdue(u, now)) return true;
        return false;
    }

    private bool FailedPairsPending() =>
        _failedPairHistory.Count > 0 || _pairSeparations.Count > 0 ||
        _queue.Any(u => u.FailedPairAvoidances.Length > 0) ||
        _remote.Values.Any(u => u.FailedPairAvoidances.Length > 0);

    /// <summary>Quarantine and the repeat-failure bench. A player-created room does not keep a member out.</summary>
    private bool PastFailureHeld(Unit u, double now) => u.CustomRoomId <= 0 && IsQuarantinedUnit(u, now);

    /// <summary>One line per fallback room: pilot ids only.</summary>
    private void NoteQualityFallback(IReadOnlyList<Unit> units, double now)
    {
        NoteMaxP2pRoom(units, now);   // [2026-12-18 max P2P ping] telemetry; called for every room this server forms or proposes
        if (!_qualityFallbackPass || units.Count == 0 || units.All(u => u.CustomRoomId > 0)) return;
        QualityFallbackRooms++;
        var pilots = new List<uint>();
        foreach (var id in units.SelectMany(HumanAms))
            if (id != 0 && !pilots.Contains(id)) pilots.Add(id);
        pilots.Sort();
        var waited = units.Max(u => now - u.Created);
        Log?.Invoke($"quality-fallback: pilots={string.Join(",", pilots)} waited={waited:0.#}s");
    }

    /// <summary>Called at the end of <see cref="TryMatch"/>, after every quality-legal room has already been made.</summary>
    private void RunQualityFallback(double now)
    {
        if (_qualityFallbackPass || !QualityFallbackDue(now)) return;
        _qualityFallbackPass = true;
        try { TryMatch(now); }
        finally { _qualityFallbackPass = false; }
        // The pass above still avoids a pair that just failed. If that pair is the only full room, allow it.
        if (!QualityFallbackDue(now) || !FailedPairsPending()) return;
        _qualityFallbackPass = true;
        _qualityFallbackFailedPairs = true;
        try { TryMatch(now); }
        finally { _qualityFallbackPass = false; _qualityFallbackFailedPairs = false; }
    }
}
