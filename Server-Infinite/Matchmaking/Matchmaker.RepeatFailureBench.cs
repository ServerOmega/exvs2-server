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
/// it. Federated rooms: a room with a single local human is never judged here, because the culprit could be the remote cab. In a
/// cross-server room hosted here, the remote cabs' runs (failed cross-server rooms hosted here) are counted first, and a local
/// cab is blamed only when its run is also longer than every remote cab's run in the room ([2026-12-08], see NoteCrossFail).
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

    /// <summary>[2026-12-08 remote bench] Also judge other servers' cabs in cross-server rooms hosted here (needs
    /// <see cref="BenchSeconds"/> &gt; 0). Off by default here; the config default is on.</summary>
    public bool BenchRemoteCabs { get; set; }
    /// <summary>Other servers' cabs held out of offers since start (diagnostics / tests).</summary>
    public int RemoteBenchCount { get; private set; }

    /// <summary>[2026-12-09 lone home cab] On this cab's home server: a quick re-entry in a cross-server room hosted elsewhere, where
    /// this server's cab is the only local human, counts as a failed room for that cab, but only when its Client reported the router
    /// port mapping as failed or shared/CGNAT. Same strikes, hold and window as the bench; blamed only when its run is strictly
    /// longer than every other human's run in the room (ties are skipped). Needs <see cref="BenchSeconds"/> &gt; 0. Off by default
    /// here; the config default is on.</summary>
    public bool BenchLoneHomeCabs { get; set; }
    /// <summary>Cabs benched by the lone-home rule since start (diagnostics / tests).</summary>
    public int LoneBenchCount { get; private set; }

    /// <summary>[2026-12-09 local bench test] TEST ONLY, default off. For a local two-matchmaker test of the lone-home rule with
    /// the same few cabs: the lone cab's port mapping is treated as bad even when it worked or was not reported, and the tie
    /// rule (its run must be strictly longer than every other human's) is not applied. Never turn this on for players.</summary>
    public bool BenchLoneTestBypass { get; set; }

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
    /// <summary>[2026-12-08 remote bench] key "home|cab" -> run of failed cross-server rooms hosted here.</summary>
    private readonly Dictionary<string, BenchState> _remoteBench = new();
    /// <summary>[2026-12-09 lone home cab] key "cab" (serial|public address) -> run of failed cross-server rooms hosted elsewhere
    /// that this server was home to, for the other servers' humans in them. Only the tie rule reads it; they are never benched here.</summary>
    private readonly Dictionary<string, BenchState> _lonePeers = new();
    /// <summary>[2026-12-08 rematch cooldown] key "home|cab" -> the last failed cross-server room hosted here with that cab:
    /// room id, when it was seen to fail, and the local nodes that were in it.</summary>
    private readonly Dictionary<string, (uint Room, double At, HashSet<uint> LocalNodes)> _crossFails = new();

    /// <summary>[2026-12-08] Identity of another server's cab: its home server, its cab serial and its public address, like
    /// local cabs (node ids are per server). The serial alone is not enough: on Dec 8 one cab serial was used by a Paris
    /// player and by two different Taipei players at the same time.</summary>
    private static string RemoteCabKey(string home, Client c) => home + "|" + StatusKey(c);

    /// <summary>[2026-12-08 remote bench] True while one of this remote unit's humans is held out of offers from here.</summary>
    private bool IsRemoteBenched(Unit u, double now) =>
        BenchOn && BenchRemoteCabs && u.Remote != null && _remoteBench.Count > 0 &&
        u.Clients.Any(c => Unit.IsHuman(c) && _remoteBench.TryGetValue(RemoteCabKey(u.Remote.Home, c), out var st) && st.Benched && now < st.Until);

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
        if (_bench.Count == 0 && _remoteBench.Count == 0 && _crossFails.Count == 0 && _lonePeers.Count == 0) return;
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
        foreach (var (key, st) in _remoteBench.ToList())
        {
            if (st.Benched && now >= st.Until)
            {
                st.Benched = false;
                st.Run = 0;
                Log?.Invoke($"BENCH release remote cab={st.Cab} node={st.Node} home={HomeShort(key)} reason=expired after {BenchSeconds:0}s: offered from here again");
            }
            if (!st.Benched && (st.Run == 0 || now - st.LastFail > BenchWindowSeconds)) _remoteBench.Remove(key);
        }
        foreach (var k in _crossFails.Where(kv => now - kv.Value.At > Math.Max(RematchCooldownSeconds, 60) * 4).Select(kv => kv.Key).ToList())
            _crossFails.Remove(k);
        foreach (var (key, st) in _lonePeers.ToList())
            if (st.Run == 0 || now - st.LastFail > BenchWindowSeconds) _lonePeers.Remove(key);
        if (_lonePeers.Count > BenchMax)
            foreach (var k in _lonePeers.OrderBy(kv => kv.Value.LastFail).Take(_lonePeers.Count - BenchMax / 2).Select(kv => kv.Key).ToList())
                _lonePeers.Remove(k);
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
            var played = reentry || kind is "cancel" or "cancel-after-match";
            if (BenchOn && !tr.FailJudged && played && _bench.TryGetValue(StatusKey(client), out var ok))
                ok.Run = 0;
            // [2026-12-08 remote bench] the other servers' cabs of a cross-server room that played here: their runs end too
            if (BenchOn && played && !tr.CrossFailNoted)
                foreach (var (key, _) in tr.Remotes)
                    if (_remoteBench.TryGetValue(key, out var rs) && !rs.Benched) rs.Run = 0;
            // [2026-12-09 lone home cab] a cross-server room hosted elsewhere that our cab played through: the others' runs end too
            if (BenchOn && BenchLoneHomeCabs && played && tr.HomeCross && !tr.FailJudged)
                foreach (var (key, _) in tr.Peers)
                    if (_lonePeers.TryGetValue(key, out var ps)) ps.Run = 0;
            return;
        }
        if (!reentry) return;
        tr.ShortEnds++;
        if (LogRoomFailNet && !tr.FailLogged)
        {
            tr.FailLogged = true;
            Log?.Invoke(RoomFailLine(tr, now));
        }
        // [2026-12-08] a cross-server room hosted here failed: two local re-entries, or the only local one. Its remote cabs'
        // runs are counted first, so the local cabs are judged against them (Taipei, Dec 8: one Paris cab broke rooms with
        // changing groups of Taipei players, and the local-only judge benched two Taipei players instead of it).
        List<(string Key, Client C, BenchState S)>? remotes = null;
        if (tr.Remotes.Count > 0 && !tr.CrossFailNoted && tr.ShortEnds >= Math.Min(2, tr.Humans.Count))
        {
            tr.CrossFailNoted = true;
            remotes = NoteCrossFail(tr, now);
        }
        if (BenchOn && !tr.FailJudged && tr.ShortEnds >= 2)
        {
            tr.FailJudged = true;
            JudgeFailedRoom(tr, now, remotes?.Select(x => x.S.Run).DefaultIfEmpty(0).Max() ?? 0);
        }
        // [2026-12-09 lone home cab] hosted elsewhere and our cab is the only local human: the local judge never sees it
        if (BenchOn && BenchLoneHomeCabs && !tr.FailJudged && tr.HomeCross && tr.Humans.Count == 1)
        {
            tr.FailJudged = true;
            JudgeLoneHomeCab(tr, now);
        }
        if (remotes is { Count: > 0 }) JudgeRemoteCabs(tr, remotes, now);
    }

    private static string HomeShort(string key) { var h = key.Split('|')[0]; return h.Length > 10 ? h[..10] : h; }

    /// <summary>[2026-12-08] A cross-server room hosted here failed. Rematch cooldown: its local and remote players are kept
    /// apart for <see cref="RematchCooldownSeconds"/>. Remote bench: each remote cab's run of failed rooms hosted here grows;
    /// a room here that it plays through ends it. A remote cab is held out of offers from here for <see cref="BenchSeconds"/>
    /// only when it is the clear common factor: its run is at least <see cref="BenchStrikes"/> and strictly longer than every
    /// local player's run in the room (theirs end when they play rooms in between) and every other remote cab's run. Only
    /// offers made here are affected: its own server keeps it searching (waiting practice in the game, no CPU fill).</summary>
    private List<(string Key, Client C, BenchState S)>? NoteCrossFail(RoomTrack tr, double now)
    {
        var locals = tr.Humans.Select(h => h.NodeId).ToHashSet();
        foreach (var (key, _) in tr.Remotes) _crossFails[key] = (tr.Room.RoomId, now, locals);
        if (_crossFails.Count > BenchMax)
            foreach (var k in _crossFails.OrderBy(kv => kv.Value.At).Take(_crossFails.Count - BenchMax / 2).Select(kv => kv.Key).ToList())
                _crossFails.Remove(k);
        if (!BenchOn || !BenchRemoteCabs) return null;
        var states = new List<(string Key, Client C, BenchState S)>();
        foreach (var (key, c) in tr.Remotes.GroupBy(x => x.Key).Select(g => g.First()))
        {
            if (!_remoteBench.TryGetValue(key, out var st)) _remoteBench[key] = st = new BenchState();
            st.Cab = CabOf(c) ?? "-";
            st.Node = c.NodeId;
            if (st.Run > 0 && now - st.LastFail > BenchWindowSeconds) st.Run = 0;
            st.Run++;
            st.LastFail = now;
            states.Add((key, c, st));
        }
        return states;
    }

    /// <summary>[2026-12-08] Second half of <see cref="NoteCrossFail"/>, after the local cabs of the room were judged.</summary>
    private void JudgeRemoteCabs(RoomTrack tr, List<(string Key, Client C, BenchState S)> states, double now)
    {
        // the local players' runs after this room (JudgeFailedRoom counted them when 2+ local cabs were in it; a lone
        // local cab is not counted there, so use what its run would be)
        var localMax = 0;
        foreach (var h in tr.Humans)
        {
            var run = _bench.TryGetValue(StatusKey(h), out var ls) && now - ls.LastFail <= BenchWindowSeconds ? ls.Run : 0;
            if (tr.Humans.Count < 2) run++;
            localMax = Math.Max(localMax, run);
        }
        var top = states.OrderByDescending(x => x.S.Run).First();
        var otherRemote = states.Where(x => x.Key != top.Key).Select(x => x.S.Run).DefaultIfEmpty(0).Max();
        if (top.S.Benched || top.S.Run < BenchStrikes || top.S.Run <= localMax || top.S.Run <= otherRemote) return;
        top.S.Benched = true;
        top.S.Until = now + BenchSeconds;
        RemoteBenchCount++;
        Log?.Invoke($"BENCH add remote cab={top.S.Cab} node={top.S.Node} home={HomeShort(top.Key)} room={tr.Room.RoomId} {tr.WorldName}: " +
                    $"{top.S.Run} failed cross-server rooms in a row hosted here, the local players in this room are at {localMax} or less; " +
                    $"not offered from here for {BenchSeconds:0}s (its own server keeps it searching, no CPU fill)");
    }

    /// <summary>[2026-12-08 rematch cooldown] True when a remote unit and a local unit of <paramref name="units"/> were together
    /// in a cross-server room hosted here that failed less than <see cref="RematchCooldownSeconds"/> ago.</summary>
    private bool CrossFailBlocks(IReadOnlyList<Unit> units, double now, out string why)
    {
        why = "";
        if (_crossFails.Count == 0) return false;
        double worst = 0; uint room = 0;
        var pairs = new List<string>();
        foreach (var r in units.Where(u => u.Remote != null))
            foreach (var c in r.Clients.Where(Unit.IsHuman))
            {
                if (!_crossFails.TryGetValue(RemoteCabKey(r.Remote!.Home, c), out var f)) continue;
                var left = RematchCooldownSeconds - (now - f.At);
                if (left <= 0) continue;
                foreach (var l in units.Where(u => u.Remote == null))
                    foreach (var n in l.NodeIds.Where(f.LocalNodes.Contains))
                    {
                        pairs.Add($"{n}+{c.NodeId}@{HomeShort(r.Remote.Home)}");
                        if (left > worst) { worst = left; room = f.Room; }
                    }
            }
        if (pairs.Count == 0) return false;
        why = $"room={room} failed-cross pairs=[{string.Join(",", pairs)}] left={worst:0.#}s";
        return true;
    }

    /// <param name="remoteMax">[2026-12-08] Longest run of the other servers' cabs in this cross-server room (0 = none or
    /// not counted): a local cab is blamed only when its own run is longer than that too.</param>
    private void JudgeFailedRoom(RoomTrack tr, double now, int remoteMax = 0)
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
            if (ranked[0].S.Run > ranked[1].S.Run && ranked[0].S.Run > remoteMax)
            {
                culprit = ranked[0].C;
                basis = $"its run is {ranked[0].S.Run}, every other cab in the room is at {Math.Max(ranked[1].S.Run, remoteMax)} or less";
            }
            else if (ranked[0].S.Run > ranked[1].S.Run && ranked[0].S.Run >= BenchStrikes)
                Log?.Invoke($"BENCH skip cab={CabOf(ranked[0].C) ?? "-"} node={ranked[0].C.NodeId} room={tr.Room.RoomId}: its run is " +
                            $"{ranked[0].S.Run}, but another server's cab in this room is at {remoteMax}; not blamed");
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

    /// <summary>[2026-12-09 lone home cab] The Client's router port mapping of this cab, as reported in presence: true when it
    /// failed or the router's public address is shared/CGNAT (state "failed" or "shared", or "partial" with this cab's port closed).
    /// No report, a stale report, "mapped" and "working" are not bad. <paramref name="word"/> is the state word for the log.</summary>
    private bool BadPortMap(RoomTrack tr, Client c, out string word)
    {
        word = "none";
        if (PortMapOf == null || !tr.AmByNode.TryGetValue(c.NodeId, out var am) || am == 0) return false;
        PortMapInfo? info = null;
        try { info = PortMapOf(am); } catch (Exception) { return false; }
        if (info == null) return false;
        var via = info.Via != null ? "/" + info.Via : "";
        word = info.State + via;
        switch (info.State)
        {
            case "failed":
            case "shared":
                return true;
            case "partial":
                var p = info.Ports.FirstOrDefault(x => x.Port == (int)c.LocalPort);
                return p.Port != 0 && !p.Mapped;
            default:
                return false;
        }
    }

    /// <summary>[2026-12-09 lone home cab] A cross-server room hosted elsewhere failed and this server's cab was its only local
    /// human, so the local judge could not compare it with anyone. The other servers' humans in the room get a run too (kept here
    /// for the tie rule only). The cab itself is counted only when its port mapping failed or is shared/CGNAT, and benched only
    /// when its run is at least <see cref="BenchStrikes"/> and strictly longer than every other human's run in the room; equal
    /// runs mean the same players keep failing together, and nobody is blamed until their histories differ.</summary>
    private void JudgeLoneHomeCab(RoomTrack tr, double now)
    {
        var c = tr.Humans[0];
        var peerMax = 0;
        foreach (var (key, pc) in tr.Peers.GroupBy(x => x.Key).Select(g => g.First()))
        {
            if (!_lonePeers.TryGetValue(key, out var ps)) _lonePeers[key] = ps = new BenchState();
            ps.Cab = CabOf(pc) ?? "-";
            ps.Node = pc.NodeId;
            if (ps.Run > 0 && now - ps.LastFail > BenchWindowSeconds) ps.Run = 0;
            ps.Run++;
            ps.LastFail = now;
            peerMax = Math.Max(peerMax, ps.Run);
        }
        var bad = BadPortMap(tr, c, out var pm);
        if (!bad && BenchLoneTestBypass) { bad = true; pm += " (test bypass)"; }
        if (!bad) return;   // mapping worked or unknown: not counted, as before this rule
        var st = BenchOf(c);
        if (st.Run > 0 && now - st.LastFail > BenchWindowSeconds) st.Run = 0;
        st.Run++;
        st.LastFail = now;
        Log?.Invoke($"BENCH lone cab={st.Cab} node={st.Node} room={tr.Room.RoomId} {tr.WorldName}: failed cross-server room hosted elsewhere, " +
                    $"this server's cab was the only local human; port mapping {pm}; counted {st.Run}/{BenchStrikes} (BenchLoneHomeCabs)");
        if (st.Benched || st.Run < BenchStrikes) return;
        if (st.Run <= peerMax && BenchLoneTestBypass)
            Log?.Invoke($"BENCH test cab={st.Cab} node={st.Node} room={tr.Room.RoomId}: tie (its run is {st.Run}, another server's cab in this room is at " +
                        $"{peerMax}) ignored because BenchLoneTestBypass is on (test only)");
        if (st.Run <= peerMax && !BenchLoneTestBypass)
        {
            Log?.Invoke($"BENCH skip cab={st.Cab} node={st.Node} room={tr.Room.RoomId}: lone cab of this server (port mapping {pm}), its run is " +
                        $"{st.Run}, but another server's cab in this room is at {peerMax}; not blamed");
            return;
        }
        st.Benched = true;
        st.Until = now + BenchSeconds;
        BenchCount++;
        LoneBenchCount++;
        Log?.Invoke($"BENCH add cab={st.Cab} node={st.Node} ip={st.Ip} room={tr.Room.RoomId} {tr.WorldName}: {st.Run} failed rooms in a row " +
                    $"(each ended within {RoomFailSeconds:0}s of the match), lone cab of this server in cross-server rooms hosted elsewhere with " +
                    $"port mapping {pm} (BenchLoneHomeCabs), its run is {st.Run}, every other cab in the room is at {peerMax} or less; " +
                    $"held out of matching for {BenchSeconds:0}s (stays in waiting practice, no CPU fill, its team waits)");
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
