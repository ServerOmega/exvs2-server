namespace ServerInfinite.Matchmaking;

/// <summary>
/// Wait fallback for automatic matchmaking, and an immediate bypass for player-created rooms.
/// Connection-quality limits (link type including Wired only with no Wi-Fi ever and never-widen, minimum bars,
/// the team's weakest link and strictest filter, region, pair RTT, measured ping cap, ping-aware cap, network realm,
/// and a cross-server quality gate) are skipped once a player has been searching longer than
/// <see cref="QualityFallbackSeconds"/> and a full room of hard-compatible players is waiting. The first pass still
/// prefers a legal higher-quality room, so players who already fit are not held for this. Player-created rooms
/// (custom, private, password, friend) skip the same limits at once. Game and Client version, mode, card bans and
/// blocked players stay in force. A pair that just failed to connect is still avoided while another full room exists.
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
        a.CustomRoomId > 0 && b.CustomRoomId > 0 ||
        _qualityFallbackPass && (QualityOverdue(a, now) || QualityOverdue(b, now));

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
