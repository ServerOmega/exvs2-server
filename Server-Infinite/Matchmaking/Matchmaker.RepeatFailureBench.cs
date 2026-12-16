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
    /// <summary>Seconds a cab that keeps breaking rooms is held out of matching. 0 = off (default here; the config default is 15).</summary>
    public double BenchSeconds { get; set; }
    /// <summary>[2026-12-11 bench steps] Longest hold for a cab that is benched again and again: the 1st bench is
    /// <see cref="BenchSeconds"/>, the 2nd twice that, the 3rd and later four times that, never more than this (and never less
    /// than <see cref="BenchSeconds"/>). The steps start over when the cab plays a room through or after
    /// <see cref="BenchWindowSeconds"/> without a failed room.</summary>
    public double BenchMaxSeconds { get; set; } = 60;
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

    /// <summary>[2026-12-10 cross-server rooms] A room that failed is a failed room even when its traffic went through the relay:
    /// the room failure log, the runs, the bench and the failed cross-server rematch cooldown count it. The blame rules are
    /// unchanged (only the clear common factor of several failed rooms is held). Off here (tests); the config default is on.
    /// With it off (the Dec 9 behavior) a re-entry from a relayed seat is not counted at all, and with the relay on for every
    /// room the bench and the cooldown stopped working on the server that hosts cross-server rooms: on Dec 10 (4:00-8:05 AM
    /// PT) one US cab failed about 30 cross-server rooms in a row with the same players and was matched with them again each
    /// time, with no ROOM-FAIL, no bench and no cooldown on its host.</summary>
    public bool BenchCountsRelayedRooms { get; set; }

    private sealed class BenchState
    {
        public string Cab = "-";
        public uint Node;
        public string Ip = "";
        public int Run;
        public double LastFail;
        public bool Benched;
        public double Until;
        /// <summary>[2026-12-11 bench steps] Benches in this cab's current history (not reset when a bench ends; see
        /// <see cref="BenchMaxSeconds"/>).</summary>
        public int Step;
        /// <summary>[2026-12-11 bench steps] Length of the current (or last) bench, for the release line.</summary>
        public double Hold;
        /// <summary>[2026-12-11 one history per cab] The current (or last) bench was given while the cab was another server's
        /// (not offered from here) rather than this server's own (held out of matching); <see cref="Home"/> is that server.</summary>
        public bool Remote;
        public string Home = "";
    }

    private const int BenchMax = 4096;
    /// <summary>Cab key (<see cref="StatusKey"/>: pcb serial + public address) -> its run of failed rooms and its bench.
    /// [2026-12-11 one history per cab] This server's own cabs and other servers' cabs in cross-server rooms hosted here share
    /// one entry per cab: before, another server's cab was kept under "home|cab" in its own table, so a cab seen both ways (it
    /// moved servers, or its rooms were sometimes hosted here and sometimes local) had two runs that never added up.</summary>
    private readonly Dictionary<string, BenchState> _bench = new();
    /// <summary>[2026-12-08 rematch cooldown] key "home|cab" -> the last failed cross-server room hosted here with that cab:
    /// room id, when it was seen to fail, the local nodes that were in it and ([2026-12-10]) those local cabs' keys, so a cab
    /// that comes back with a new node id (a new credit) is still recognized.</summary>
    private readonly Dictionary<string, (uint Room, double At, HashSet<uint> LocalNodes, HashSet<string> LocalCabs)> _crossFails = new();

    /// <summary>[2026-12-08] Identity of another server's cab: its home server, its cab serial and its public address, like
    /// local cabs (node ids are per server). The serial alone is not enough: on Dec 8 one cab serial was used by a Paris
    /// player and by two different Taipei players at the same time.</summary>
    private static string RemoteCabKey(string home, Client c) => home + "|" + StatusKey(c);

    /// <summary>[2026-12-08 remote bench] True while one of this remote unit's humans is held out of offers from here.
    /// [2026-12-11] The same cab history as this server's own cabs (a cab benched here is not offered from here either).</summary>
    private bool IsRemoteBenched(Unit u, double now) =>
        BenchOn && BenchRemoteCabs && u.Remote != null && _bench.Count > 0 &&
        u.Clients.Any(c => Unit.IsHuman(c) && _bench.TryGetValue(StatusKey(c), out var st) && st.Benched && now < st.Until);

    private bool BenchOn => BenchSeconds > 0;

    /// <summary>[2026-12-11] The cab part of a "home|cab" key (<see cref="RemoteCabKey"/>): the key of its shared bench history.</summary>
    private static string CabKeyOfRemote(string remoteKey)
    {
        var i = remoteKey.IndexOf('|');
        return i < 0 ? remoteKey : remoteKey[(i + 1)..];
    }

    private BenchState BenchOf(Client c)
    {
        var key = StatusKey(c);
        if (!_bench.TryGetValue(key, out var st)) _bench[key] = st = new BenchState();
        st.Cab = CabOf(c) ?? "-";
        st.Node = c.NodeId;
        st.Ip = ServerInfinite.Lobbies.LogMask.MaskNetwork(NetDiag.Norm(c.GlobalIpaddress));
        return st;
    }

    /// <summary>[2026-12-11 one history per cab] Another server's cab (key "home|cab" from <see cref="RoomTrack.Remotes"/>): the
    /// same entry as when that cab is one of this server's own. The node id and home are the remote ones (log only).</summary>
    private BenchState RemoteBenchOf(string remoteKey, Client c)
    {
        var key = CabKeyOfRemote(remoteKey);
        if (!_bench.TryGetValue(key, out var st)) _bench[key] = st = new BenchState();
        st.Cab = CabOf(c) ?? "-";
        st.Node = c.NodeId;
        st.Home = remoteKey.Length > key.Length ? remoteKey[..(remoteKey.Length - key.Length - 1)] : "";
        return st;
    }

    /// <summary>[2026-12-11] A failure older than <see cref="BenchWindowSeconds"/> is forgotten: the run and the bench steps start over.</summary>
    private void ForgetOldRun(BenchState st, double now)
    {
        if ((st.Run > 0 || st.Step > 0) && now - st.LastFail > BenchWindowSeconds) { st.Run = 0; st.Step = 0; }
    }

    /// <summary>[2026-12-11 bench steps] Hold for the <paramref name="step"/>-th bench in a row: <see cref="BenchSeconds"/>, then
    /// twice that, then four times that, capped at <see cref="BenchMaxSeconds"/> (never below <see cref="BenchSeconds"/>).
    /// With the config defaults: 15 s, 30 s, 60 s, 60 s ...</summary>
    public double BenchHoldFor(int step)
    {
        if (step <= 1) return BenchSeconds;
        var cap = Math.Max(BenchSeconds, BenchMaxSeconds);
        return Math.Min(BenchSeconds * (step == 2 ? 2 : 4), cap);
    }

    /// <summary>Start a bench on <paramref name="st"/> (one more step); returns its length in seconds.</summary>
    private double StartBench(BenchState st, double now, bool remote)
    {
        st.Step++;
        st.Hold = BenchHoldFor(st.Step);
        st.Benched = true;
        st.Until = now + st.Hold;
        st.Remote = remote;
        if (remote) RemoteBenchCount++; else BenchCount++;
        return st.Hold;
    }

    /// <summary>" (bench 2 in a row)" from the 2nd bench on, for the BENCH add line.</summary>
    private static string StepText(BenchState st) => st.Step > 1 ? $" (bench {st.Step} in a row)" : "";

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
        if (_bench.Count == 0 && _crossFails.Count == 0) return;
        foreach (var (key, st) in _bench.ToList())
        {
            if (st.Benched && now >= st.Until)
            {
                // the run starts over (BenchStrikes new failed rooms before the next bench); the bench step is kept, so a cab that
                // is benched again soon is held longer (see BenchMaxSeconds)
                st.Benched = false;
                st.Run = 0;
                Log?.Invoke(st.Remote
                    ? $"BENCH release remote cab={st.Cab} node={st.Node} home={HomeShort(st.Home)} reason=expired after {st.Hold:0}s: offered from here again"
                    : $"BENCH release cab={st.Cab} node={st.Node} ip={st.Ip} reason=expired after {st.Hold:0}s: matched like everyone else again");
            }
            if (!st.Benched && ((st.Run == 0 && st.Step == 0) || now - st.LastFail > BenchWindowSeconds)) _bench.Remove(key);
        }
        foreach (var k in _crossFails.Where(kv => now - kv.Value.At > Math.Max(RematchCooldownSeconds, 60) * 4).Select(kv => kv.Key).ToList())
            _crossFails.Remove(k);
        if (_bench.Count > BenchMax)
            foreach (var k in _bench.Where(kv => !kv.Value.Benched).OrderBy(kv => kv.Value.LastFail).Take(_bench.Count - BenchMax / 2).Select(kv => kv.Key).ToList())
                _bench.Remove(k);
    }

    /// <summary>Called by <see cref="RoomEnd"/> for every ended node of a tracked room (under the lock).</summary>
    private void BenchNoteEnd(RoomTrack tr, uint node, double now, string reason)
    {
        if (RoomFailSeconds <= 0) return;
        // [2026-12-10] a 2-human online-tag pairing room (Find a Partner / Team Up wait) is not a match: the pair leaves it as soon as it
        // finds opponents, so a short stay there is normal. It is no failed room (no ROOM-FAIL, no run, no bench, no cooldown) and
        // a long one does not end a run either. Seen on Dec 10: 15 of 18 pair rooms were logged as failed.
        if (IsPairPracticeRoom(tr.Room)) return;
        var kind = reason.Split(' ')[0];
        var since = now - tr.Room.At;
        var client = tr.Humans.FirstOrDefault(h => h.NodeId == node);
        if (client == null) return;
        var reentry = kind is "reentry" or "reentry-new-node";
        if (since > RoomFailSeconds)
        {
            // played through (or left on its own long after): the cab's run ends, unless this room was judged failed already
            var played = reentry || kind is "cancel" or "cancel-after-match";
            // [2026-12-11 bench steps] and its bench steps start over
            if (BenchOn && !tr.FailJudged && played && _bench.TryGetValue(StatusKey(client), out var ok) && !ok.Benched)
            { ok.Run = 0; ok.Step = 0; }
            // [2026-12-08 remote bench] the other servers' cabs of a cross-server room that played here: their runs end too
            if (BenchOn && played && !tr.CrossFailNoted)
                foreach (var (key, _) in tr.Remotes)
                    if (_bench.TryGetValue(CabKeyOfRemote(key), out var rs) && !rs.Benched) { rs.Run = 0; rs.Step = 0; }
            return;
        }
        if (!reentry) return;
        // [2026-12-09 relay fallback] relayed: not this cab's failure; [2026-12-10] unless relayed rooms count (config default)
        if (!BenchCountsRelayedRooms && BenchIgnoresRelayed(tr.Room.RoomId, node)) return;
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
        // [2026-12-10] a cross-server room hosted here with one local cab: that cab is judged too (against the other servers' cabs)
        if (BenchOn && !tr.FailJudged && (tr.ShortEnds >= 2 || (remotes is { Count: > 0 } && LoneLocalCab(tr))))
        {
            tr.FailJudged = true;
            JudgeFailedRoom(tr, now, remotes?.Select(x => x.S.Run).DefaultIfEmpty(0).Max() ?? 0);
        }
        if (remotes is { Count: > 0 }) JudgeRemoteCabs(tr, remotes, now);
    }

    /// <summary>[2026-12-10] Host side: the room's local humans are one cab.</summary>
    private static bool LoneLocalCab(RoomTrack tr) => tr.Humans.Count > 0 && tr.Humans.Select(StatusKey).Distinct().Count() == 1;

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
        var cabs = tr.Humans.Select(StatusKey).ToHashSet();
        foreach (var (key, _) in tr.Remotes) _crossFails[key] = (tr.Room.RoomId, now, locals, cabs);
        if (_crossFails.Count > BenchMax)
            foreach (var k in _crossFails.OrderBy(kv => kv.Value.At).Take(_crossFails.Count - BenchMax / 2).Select(kv => kv.Key).ToList())
                _crossFails.Remove(k);
        if (!BenchOn || !BenchRemoteCabs) return null;
        var states = new List<(string Key, Client C, BenchState S)>();
        foreach (var (key, c) in tr.Remotes.GroupBy(x => x.Key).Select(g => g.First()))
        {
            var st = RemoteBenchOf(key, c);
            ForgetOldRun(st, now);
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
            if (tr.Humans.Count < 2 && !tr.LoneCounted) run++;
            localMax = Math.Max(localMax, run);
        }
        var top = states.OrderByDescending(x => x.S.Run).First();
        var otherRemote = states.Where(x => x.Key != top.Key).Select(x => x.S.Run).DefaultIfEmpty(0).Max();
        if (top.S.Benched || top.S.Run < BenchStrikes || top.S.Run <= localMax || top.S.Run <= otherRemote) return;
        var hold = StartBench(top.S, now, remote: true);
        Log?.Invoke($"BENCH add remote cab={top.S.Cab} node={top.S.Node} home={HomeShort(top.Key)} room={tr.Room.RoomId} {tr.WorldName}: " +
                    $"{top.S.Run} failed cross-server rooms in a row hosted here, the local players in this room are at {localMax} or less; " +
                    $"not offered from here for {hold:0}s{StepText(top.S)} (its own server keeps it searching, no CPU fill)");
    }

    /// <summary>[2026-12-08 rematch cooldown] True when a remote unit and a local unit of <paramref name="units"/> were together
    /// in a cross-server room hosted here that failed less than <see cref="RematchCooldownSeconds"/> ago.</summary>
    private bool CrossFailBlocks(IReadOnlyList<Unit> units, double now, out string why, out double rest)
    {
        why = "";
        rest = 0;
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
                    foreach (var h in l.Humans.Where(h => f.LocalNodes.Contains(h.NodeId) || f.LocalCabs.Contains(StatusKey(h))))
                    {
                        if (l.RetryRoom == f.Room) continue;
                        var n = h.NodeId;
                        pairs.Add($"{n}+{c.NodeId}@{HomeShort(r.Remote.Home)}");
                        if (left > worst) { worst = left; room = f.Room; }
                    }
            }
        if (pairs.Count == 0) return false;
        why = $"room={room} failed-cross pairs=[{string.Join(",", pairs)}] left={worst:0.#}s";
        rest = worst;
        return true;
    }

    /// <param name="remoteMax">[2026-12-08] Longest run of the other servers' cabs in this cross-server room (0 = none or
    /// not counted): a local cab is blamed only when its own run is longer than that too.</param>
    private void JudgeFailedRoom(RoomTrack tr, double now, int remoteMax = 0)
    {
        // one entry per cab (a cab can be listed once per node)
        var members = tr.Humans.GroupBy(StatusKey).Select(g => g.First()).ToList();
        if (members.Count == 1 && tr.CrossFailNoted && tr.Remotes.Count > 0 && BenchRemoteCabs)
        {
            JudgeLoneLocalCab(tr, members[0], now, remoteMax);
            return;
        }
        if (members.Count < 2) return;   // the culprit could be a remote cab: nothing to compare, nobody counted
        var states = new List<(Client C, BenchState S)>();
        foreach (var c in members)
        {
            var st = BenchOf(c);
            ForgetOldRun(st, now);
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
        var hold = StartBench(cs, now, remote: false);
        Log?.Invoke($"BENCH add cab={cs.Cab} node={cs.Node} ip={cs.Ip} room={tr.Room.RoomId} {tr.WorldName}: {cs.Run} failed rooms in a row " +
                    $"(each ended within {RoomFailSeconds:0}s of the match), {basis}; held out of matching for {hold:0}s{StepText(cs)} " +
                    "(stays in waiting practice, no CPU fill, its team waits)");
    }

    /// <summary>[2026-12-10 cross-server rooms] Host side, a failed cross-server room whose only local human is this cab. Its run
    /// grows like a remote cab's, and it is held only when it is the clear common factor: its run is at least
    /// <see cref="BenchStrikes"/> and longer than the run of every other server's cab in the room (those were counted first).
    /// Before, a lone local cab was never judged, so a host server could not hold its own cab that failed every cross-server
    /// room it was in (Dec 10, 4:00-8:05 AM PT: two US cabs were in 41 cross-server rooms with players from Asia and Europe,
    /// 1 played).</summary>
    private void JudgeLoneLocalCab(RoomTrack tr, Client c, double now, int remoteMax)
    {
        var st = BenchOf(c);
        ForgetOldRun(st, now);
        st.Run++;
        st.LastFail = now;
        tr.LoneCounted = true;
        if (st.Benched || st.Run < BenchStrikes) return;
        if (st.Run <= remoteMax)
        {
            Log?.Invoke($"BENCH skip cab={st.Cab} node={st.Node} room={tr.Room.RoomId}: its run is {st.Run}, but another server's cab " +
                        $"in this room is at {remoteMax}; not blamed");
            return;
        }
        var hold = StartBench(st, now, remote: false);
        Log?.Invoke($"BENCH add cab={st.Cab} node={st.Node} ip={st.Ip} room={tr.Room.RoomId} {tr.WorldName}: {st.Run} failed rooms in a row " +
                    $"(each ended within {RoomFailSeconds:0}s of the match), the only cab here in cross-server rooms whose other servers' " +
                    $"cabs are at {remoteMax} or less; held out of matching for {hold:0}s{StepText(st)} (stays in waiting practice, no CPU fill, its team waits)");
    }

    /// <summary>[2026-12-10 cross-server rooms] A seat that never showed up (NO-SHOW) is a failed room for that cab, and the
    /// blame is certain (it is named by the relay or by its missing fetch), so its run grows and it is held after
    /// <see cref="BenchStrikes"/> in a row like any repeat failure. Before, only the room was dropped and the cab was matched
    /// again as soon as it polled (one server, Dec 10, 7:33-7:59 AM PT: one cab was the no-show seat of 12 rooms in 26 minutes and
    /// was never held; each time three players lost ~20 s). Local cabs only; see <see cref="NoteRemoteNoShow"/>.</summary>
    private void NoteNoShowStrike(Client c, uint roomId, string world, double now)
    {
        if (!BenchOn || !Unit.IsHuman(c)) return;
        var st = BenchOf(c);
        ForgetOldRun(st, now);
        st.Run++;
        st.LastFail = now;
        if (st.Benched || st.Run < BenchStrikes) return;
        var hold = StartBench(st, now, remote: false);
        Log?.Invoke($"BENCH add cab={st.Cab} node={st.Node} ip={st.Ip} room={roomId} {world}: {st.Run} failed rooms in a row, the last " +
                    $"one because this seat never showed up; held out of matching for {hold:0}s{StepText(st)} (stays in waiting practice, no CPU fill, its team waits)");
    }

    /// <summary>[2026-12-10] Host side of <see cref="NoteNoShowStrike"/>: another server's cab that never showed up in a room hosted
    /// here. Its run of failed rooms here grows; after <see cref="BenchStrikes"/> it is not offered from here for
    /// <see cref="BenchSeconds"/> (its own server keeps it searching).</summary>
    private void NoteRemoteNoShow(RoomTrack tr, Client c, double now)
    {
        if (!BenchOn || !BenchRemoteCabs) return;
        var key = tr.Remotes.FirstOrDefault(x => ReferenceEquals(x.C, c)).Key;
        if (key == null) return;
        var st = RemoteBenchOf(key, c);
        ForgetOldRun(st, now);
        st.Run++;
        st.LastFail = now;
        if (st.Benched || st.Run < BenchStrikes) return;
        var hold = StartBench(st, now, remote: true);
        Log?.Invoke($"BENCH add remote cab={st.Cab} node={st.Node} home={HomeShort(key)} room={tr.Room.RoomId} {tr.WorldName}: " +
                    $"{st.Run} failed cross-server rooms in a row hosted here, the last one because this seat never showed up; " +
                    $"not offered from here for {hold:0}s{StepText(st)} (its own server keeps it searching, no CPU fill)");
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
