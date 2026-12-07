using nue.protocol.mms;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-07 repeat-failure bench] One cab that cannot connect to its peers breaks every room it is put in (Taipei, Dec 7:
/// one cab was in 20 rooms of 3+ humans, 16 ended 33-45 s after the match; without it 175 of 187 rooms played on). The other
/// three players lost ~35 s each time and were matched with the same cab again.
///
/// A room is "failed" when two of its local humans re-enter within <see cref="RoomFailSeconds"/> of the match. Every local
/// human of a failed room extends its own run of failed rooms (a room it plays through, or a quiet <see cref="BenchWindowSeconds"/>,
/// ends the run). The matchmaker cannot see which peer link broke, so a run alone is not blame: a cab is benched only when it is
/// the clear common factor of the room, i.e. its run is at least <see cref="BenchStrikes"/> AND strictly longer than every other
/// local human's run in that room (or it is the only local human that never fetched the room). When several cabs share the same
/// history (the same four players matched again), nobody is benched until their histories differ.
///
/// A benched cab is held out of matching for <see cref="BenchSeconds"/> like a quarantined one: it stays in its queue (waiting
/// practice in the game, no error), is never put in a room, a CPU-filled room or a federated offer, and a paired team waits with
/// it. Federated rooms: only local humans are judged (a remote cab has no local history), and a room with a single local human is
/// never judged, because the culprit could be the remote cab (same rule as the rematch cooldown, which skips remote units).
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>Seconds a cab that keeps breaking rooms is held out of matching. 0 = off (default here; the config default is 600).</summary>
    public double BenchSeconds { get; set; }
    /// <summary>Failed rooms in a row before a cab can be benched.</summary>
    public int BenchStrikes { get; set; } = 3;
    /// <summary>A cab's run of failed rooms is forgotten after this many seconds without a new failure.</summary>
    public double BenchWindowSeconds { get; set; } = 1800;
    /// <summary>A room whose humans re-enter this soon after the match is a failed room (ROOM-FAIL line, bench). 0 = off.</summary>
    public double RoomFailSeconds { get; set; } = 60;
    /// <summary>One ROOM-FAIL line per failed room (ports and port-mapping words only). Logging only.</summary>
    public bool LogRoomFailNet { get; set; }
    /// <summary>The Client's router port mapping of a player with fresh presence (null = none). Set by Program.cs. Logging only.</summary>
    public Func<uint, PortMapInfo?>? PortMapOf { get; set; }

    /// <summary>Cabs benched since start (diagnostics / tests).</summary>
    public int BenchCount { get; private set; }

    private sealed class BenchState
    {
        public string Cab = "-";
        public uint Node;
        public string Ip = "";
        public int Run;
        public double LastFail;
        public bool Benched;
        public double Until;
    }

    private const int BenchMax = 4096;
    private readonly Dictionary<string, BenchState> _bench = new();

    private bool BenchOn => BenchSeconds > 0;

    private BenchState BenchOf(Client c)
    {
        var key = StatusKey(c);
        if (!_bench.TryGetValue(key, out var st)) _bench[key] = st = new BenchState();
        st.Cab = CabOf(c) ?? "-";
        st.Node = c.NodeId;
        st.Ip = ServerInfinite.Lobbies.LogMask.MaskNetwork(NetDiag.Norm(c.GlobalIpaddress));
        return st;
    }

    private bool IsBenched(Client c, double now)
    {
        if (!_bench.TryGetValue(StatusKey(c), out var st) || !st.Benched) return false;
        return now < st.Until;
    }

    /// <summary>True while one of the unit's local humans is benched (a team waits with its benched member). Never a unit in a room.</summary>
    private bool IsBenchedUnit(Unit t, double now) =>
        BenchOn && t.Room == null && t.Remote == null && t.Humans.Any(c => IsBenched(c, now));

    private string BenchLeftText(Unit t, double now)
    {
        var left = t.Humans.Where(c => IsBenched(c, now)).Select(c => _bench[StatusKey(c)].Until - now).DefaultIfEmpty(0).Max();
        return $"left={Math.Max(0, left):0}s";
    }

    /// <summary>Log once per queued unit that is benched: plain WAIT, the game shows nothing.</summary>
    private void NoteBenchedEntry(Unit t, double now)
    {
        if (!IsBenchedUnit(t, now) || t.BenchHoldLogged) return;
        t.BenchHoldLogged = true;
        foreach (var c in t.Humans.Where(c => IsBenched(c, now)))
            Log?.Invoke($"BENCH hold cab={CabOf(c) ?? "-"} node={c.NodeId} apply={t.ApplyId} answer=WAIT {BenchLeftText(t, now)}: " +
                        "kept in waiting practice, not matched");
    }

    /// <summary>Release expired benches and forget old runs. Call under <c>_gate</c> on every sweep.</summary>
    private void ExpireBench(double now)
    {
        if (_bench.Count == 0) return;
        foreach (var (key, st) in _bench.ToList())
        {
            if (st.Benched && now >= st.Until)
            {
                st.Benched = false;
                st.Run = 0;
                Log?.Invoke($"BENCH release cab={st.Cab} node={st.Node} ip={st.Ip} reason=expired after {BenchSeconds:0}s: matched like everyone else again");
            }
            if (!st.Benched && (st.Run == 0 || now - st.LastFail > BenchWindowSeconds)) _bench.Remove(key);
        }
        if (_bench.Count > BenchMax)
            foreach (var k in _bench.Where(kv => !kv.Value.Benched).OrderBy(kv => kv.Value.LastFail).Take(_bench.Count - BenchMax / 2).Select(kv => kv.Key).ToList())
                _bench.Remove(k);
    }

    /// <summary>Called by <see cref="RoomEnd"/> for every ended node of a tracked room (under the lock).</summary>
    private void BenchNoteEnd(RoomTrack tr, uint node, double now, string reason)
    {
        if (RoomFailSeconds <= 0) return;
        var kind = reason.Split(' ')[0];
        var since = now - tr.Room.At;
        var client = tr.Humans.FirstOrDefault(h => h.NodeId == node);
        if (client == null) return;
        var reentry = kind is "reentry" or "reentry-new-node";
        if (since > RoomFailSeconds)
        {
            // played through (or left on its own long after): the cab's run ends, unless this room was judged failed already
            if (BenchOn && !tr.FailJudged && (reentry || kind is "cancel" or "cancel-after-match") && _bench.TryGetValue(StatusKey(client), out var ok))
                ok.Run = 0;
            return;
        }
        if (!reentry) return;
        tr.ShortEnds++;
        if (LogRoomFailNet && !tr.FailLogged)
        {
            tr.FailLogged = true;
            Log?.Invoke(RoomFailLine(tr, now));
        }
        if (!BenchOn || tr.FailJudged || tr.ShortEnds < 2) return;
        tr.FailJudged = true;
        JudgeFailedRoom(tr, now);
    }

    private void JudgeFailedRoom(RoomTrack tr, double now)
    {
        // one entry per cab (a cab can be listed once per node)
        var members = tr.Humans.GroupBy(StatusKey).Select(g => g.First()).ToList();
        if (members.Count < 2) return;   // the culprit could be a remote cab: nothing to compare, nobody counted
        var states = new List<(Client C, BenchState S)>();
        foreach (var c in members)
        {
            var st = BenchOf(c);
            if (st.Run > 0 && now - st.LastFail > BenchWindowSeconds) st.Run = 0;
            st.Run++;
            st.LastFail = now;
            states.Add((c, st));
        }
        Client? culprit = null;
        string basis = "";
        var never = members.Where(c => !tr.Fetched.ContainsKey(c.NodeId)).ToList();
        if (never.Count == 1 && never.Count < members.Count)
        {
            culprit = never[0];
            basis = "the only cab that never fetched the room";
        }
        else
        {
            var ranked = states.OrderByDescending(x => x.S.Run).ToList();
            if (ranked[0].S.Run > ranked[1].S.Run)
            {
                culprit = ranked[0].C;
                basis = $"its run is {ranked[0].S.Run}, every other cab in the room is at {ranked[1].S.Run} or less";
            }
        }
        if (culprit == null) return;
        var cs = _bench[StatusKey(culprit)];
        if (cs.Benched || cs.Run < BenchStrikes) return;
        cs.Benched = true;
        cs.Until = now + BenchSeconds;
        BenchCount++;
        Log?.Invoke($"BENCH add cab={cs.Cab} node={cs.Node} ip={cs.Ip} room={tr.Room.RoomId} {tr.WorldName}: {cs.Run} failed rooms in a row " +
                    $"(each ended within {RoomFailSeconds:0}s of the match), {basis}; held out of matching for {BenchSeconds:0}s " +
                    "(stays in waiting practice, no CPU fill, its team waits)");
    }

    /// <summary>ROOM-FAIL: one line per failed room, one block per local cab: its game port, the port STUN saw, and what the Client's
    /// router port mapping said. Only ports and words; never an address.</summary>
    private string RoomFailLine(RoomTrack tr, double now)
    {
        var parts = new List<string>();
        foreach (var c in tr.Humans)
        {
            var stun = c.GlobalPort == c.LocalPort ? "kept" : c.GlobalPort == 0 ? "missing" : "remapped";
            var nat = $"nat={(int)c.NatMappingType}/{(int)c.NatFilteringType}";
            string pm = "portmap=none";
            if (PortMapOf != null && tr.AmByNode.TryGetValue(c.NodeId, out var am) && am != 0)
            {
                PortMapInfo? info = null;
                try { info = PortMapOf(am); } catch (Exception) { /* log only */ }
                if (info != null)
                {
                    var p = info.Ports.FirstOrDefault(x => x.Port == (int)c.LocalPort);
                    var ext = p.Port == 0 ? "no-entry" : p.Mapped ? p.ExternalPort.ToString() : "closed";
                    var vs = p.Port == 0 || !p.Mapped ? "" : p.ExternalPort == (int)c.GlobalPort ? " same-as-stun" : " differs-from-stun";
                    pm = $"portmap={info.State}{(info.Via != null ? "/" + info.Via : "")} router-port={ext}{vs}";
                }
            }
            var fetch = tr.Fetched.ContainsKey(c.NodeId) ? "fetched" : "never-fetched";
            parts.Add($"[node={c.NodeId} cab={CabOf(c) ?? "-"} game-port={c.LocalPort} stun-port={c.GlobalPort} {stun} {nat} {pm} {fetch}]");
        }
        return $"ROOM-FAIL room={tr.Room.RoomId} {tr.WorldName} humans={tr.Humans.Count} first re-entry +{now - tr.Room.At:0.#}s after the match: " +
               string.Join(" ", parts);
    }
}
