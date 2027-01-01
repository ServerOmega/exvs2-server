namespace ServerInfinite.Matchmaking;

/// <summary>[2026-12-21 ping filters] One piece of a ticket's pair evidence sent to a peer: seat index in the ticket, the other
/// player's pair-RTT key, the ms, the kind ("m" measured sample, "r" refused pre-battle start, "s" lag separation) and the seconds it
/// stays valid. Older peers never send or read it.</summary>
public sealed record PairEvidence(int Seat, string Peer, double Ms, string Kind, double Seconds);

/// <summary>[2026-12-21 ping filters] Host side of a cross-server offer: what the room's homes need to judge every link of it
/// (each human's pair-RTT key and unit index, the room's strictest ping limit, the strictest Avoid laggy players choice, and
/// whether the final quality-fallback pass may let an "on" separated pair meet). Sent only to peers with
/// <see cref="Matchmaker.PairEvidenceCap"/>.</summary>
public sealed record OfferRoster(IReadOnlyList<(string Key, int Unit)> Seats, int LimitMs, int AvoidLag, bool SeparationFallback);

/// <summary>
/// [2026-12-21 ping filters] Every player-to-player link of a room meets every member's ping limit and Avoid laggy players choice
/// (ONLINE_MATCHMAKING.md "Ping filters: every link of the room"). In P2P one bad link lags the whole room, so a player's limit applies
/// to all pairs of the room they would join, not only to their own links.
/// <list type="bullet">
/// <item>A member's limit is the stricter of their minimum bars (as cab-to-cab ms) and their max P2P ping, widened by their own wait;
/// "Never widen my search" freezes it and, when they chose no limit, sets <see cref="NoWidenP2pCeilingMs"/>.</item>
/// <item>A link's ping is its own fresh measured sample, else the estimate (A's RTT + B's RTT + server hop). Unknown fails when a
/// limit is in force, but only until <see cref="UnknownPingWaitSeconds"/> of searching; after that a hop estimate or the normal
/// matching rules decide.</item>
/// <item>The human-first relaxed pass never drops these limits. The wait fallback drops widening bars limits as before and the max
/// P2P ping only when <see cref="MaxP2pPastQualityFallback"/> is false.</item>
/// <item>A pre-battle ping over the refusal threshold latches the pair for <see cref="PreBattleRefusalHoldSeconds"/>: no pass may put
/// them in one room again in that time (the room would be refused again), and the refused room is let go at once.</item>
/// </list>
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>"Never widen my search" with no bars / max P2P ping chosen still keeps every link of the room at or under this
    /// (ms; ConnectionFilter.NoWidenP2pCeilingMs; 0 = off).</summary>
    public double NoWidenP2pCeilingMs { get; set; } = 275;

    /// <summary>How long a pair whose pre-battle ping was over the refusal threshold is kept apart in every pass (s;
    /// ConnectionFilter.PreBattleRefusalHoldSeconds; 0 = off).</summary>
    public double PreBattleRefusalHoldSeconds { get; set; } = 60;

    /// <summary>How long an unknown cab-to-cab ping may hold a limited room (s; ConnectionFilter.UnknownPingWaitSeconds;
    /// 0 = unknown never blocks). After this wait a hop estimate is used when one exists, otherwise normal matching rules decide.</summary>
    public double UnknownPingWaitSeconds { get; set; } = 10;

    /// <summary>A pre-battle sample over this refuses the start (ms): the hard cap when set, else the game's 300 ms.</summary>
    private double PreBattleRefusalMs => PingHardCapMs > 0 ? PingHardCapMs : 300;

    /// <summary>Pre-battle samples within this many seconds keep the worst one (the game refuses on the worst direction).</summary>
    private const double PreBattleWorstWindowSeconds = 120;

    /// <summary>Federation capability for pair evidence on tickets, rosters on offers and the home's "refused" answer.</summary>
    public const string PairEvidenceCap = "fed-pair-evidence-v1";

    /// <summary>Most pair-evidence entries per ticket (and veto entries per answer) on the wire.</summary>
    public const int PairEvidenceMaxWire = 32;

    public int PreBattleRefusals { get; private set; }
    public int PreBattleRefusalHolds { get; private set; }
    public int RosterVetoes { get; private set; }

    private readonly Dictionary<(string A, string B), (double Until, double Ms, uint Room)> _preBattleRefusals = new();
    private readonly HashSet<(string, string)> _refusalLogged = new();

    private readonly record struct LinkMember(Unit U, uint Am, PlayerConn Conn);

    /// <summary>Call under <c>_gate</c>. The room may form: measured hard cap, refused pairs, every member's ping limit and Avoid laggy
    /// players on every link. Player-created rooms skip all of it.</summary>
    private bool RoomLinksAllowed(IReadOnlyList<Unit> units, double now)
    {
        if (units.Count < 2 || units.All(u => u.CustomRoomId > 0)) return true;
        return PingHardCapAllows(units, now) && RefusalLatchAllows(units, now) && MaxP2pAllows(units, now) && RoomAvoidLagAllows(units, now);
    }

    private List<LinkMember> LinkMembers(Unit u)
    {
        var list = new List<LinkMember>();
        for (var i = 0; i < u.Clients.Count && i < u.Players.Count; i++)
        {
            if (!Unit.IsHuman(u.Clients[i])) continue;
            var am = u.Players[i].BanapassportAmId;
            if (am == 0) continue;
            PlayerConn pc;
            if (u.Remote != null) pc = i < u.Remote.Conns.Length ? u.Remote.Conns[i] : PlayerConn.Default;
            else if (ConnectionOf is null) pc = PlayerConn.Default;
            else try { pc = ConnectionOf(am); } catch (Exception) { pc = PlayerConn.Default; }
            list.Add(new LinkMember(u, am, pc));
        }
        return list;
    }

    /// <summary>A member's cab-to-cab limit now (0 = none): the stricter of the minimum bars (as ms) and the max P2P ping, each widened
    /// by the member's own wait; frozen by never widen, which also sets <see cref="NoWidenP2pCeilingMs"/> when nothing was chosen.</summary>
    private int MemberP2pLimit(PlayerConn pc, double waited, IReadOnlyList<double> barSteps, bool barsRelaxed, bool msRelaxed)
    {
        var nBars = barSteps.Count(s => s > 0);
        var bLevel = pc.NoWiden ? 0 : barsRelaxed ? FullyWidenedLevel : ConnectionFilter.WidenLevel(waited, barSteps);
        var bars = ConnectionFilter.Widen(ConnPref.Anyone, ConnectionFilter.CleanMinBars(pc.ChosenMinBars), bLevel, nBars).MinBars;
        var lb = ConnectionFilter.BarsP2pLimitMs(bars, PairBarsRttMs);
        var mSteps = (IReadOnlyList<double>?)MaxP2pWidenSteps ?? Array.Empty<double>();
        var mLevel = pc.NoWiden ? 0 : msRelaxed ? FullyWidenedLevel : ConnectionFilter.WidenLevel(waited, mSteps);
        var lm = ConnectionFilter.WidenMaxP2p(pc.MaxP2pMs, mLevel, MaxP2pStepCount);
        var lim = lb <= 0 ? lm : lm <= 0 ? lb : Math.Min(lb, lm);
        if (lim <= 0 && pc.NoWiden && NoWidenP2pCeilingMs > 0) lim = (int)Math.Round(NoWidenP2pCeilingMs);
        return lim;
    }

    private static int Stricter(int a, int b) => a <= 0 ? b : b <= 0 ? a : Math.Min(a, b);

    /// <summary>The bars limits of this room are dropped (the wait fallback with an overdue member, or the legacy WidenAfterSeconds).</summary>
    private bool RoomBarsRelaxed(IReadOnlyList<Unit> units, double now) =>
        _qualityFallbackPass && units.Any(u => QualityOverdue(u, now)) ||
        ConnFilterEnabled && ConnFilterWidenAfter > 0 && units.Any(u => now - u.Created >= ConnFilterWidenAfter);

    /// <summary>Each unit's strictest member limit for a room of these units (0 = none).</summary>
    private int[] UnitLinkLimits(IReadOnlyList<Unit> units, IReadOnlyList<List<LinkMember>> members, double now)
    {
        var cross = units.Any(u => u.Remote != null);
        var barSteps = cross ? CrossWidenSteps : (IReadOnlyList<double>?)ConnFilterWidenSteps ?? Array.Empty<double>();
        var barsRelaxed = RoomBarsRelaxed(units, now);
        var msRelaxed = !MaxP2pPastQualityFallback && _qualityFallbackPass && units.Any(u => QualityOverdue(u, now));
        var lim = new int[units.Count];
        for (var i = 0; i < units.Count; i++)
            foreach (var m in members[i])
                lim[i] = Stricter(lim[i], MemberP2pLimit(m.Conn, now - units[i].Created, barSteps, barsRelaxed, msRelaxed));
        return lim;
    }

    /// <summary>Two units whose link says nothing about the room's quality: chosen online-tag partners, one shop's LAN.</summary>
    private bool LinkExempt(Unit a, Unit b) =>
        a.CustomRoomId > 0 && b.CustomRoomId > 0 ||
        a.Pair && b.Pair && a.World == OnlineTagWorld && b.World == OnlineTagWorld ||
        a.ShopTag != null && a.ShopTag == b.ShopTag && InStoreWorlds.Contains(a.World);

    /// <summary>Call under <c>_gate</c>. One link's ping: its own fresh measured sample, else A's RTT + B's RTT + the hop (null = unknown).</summary>
    private (double? Ms, bool Measured) LinkRtt(LinkMember x, LinkMember y, double now)
    {
        if (LookupPeerRtt(x.Am, y.Am, now) is double r) return (r, true);
        if (x.Conn.RttMs is double rx && rx >= 0 && y.Conn.RttMs is double ry && ry >= 0 && HopBetween(x.U, y.U) is double hop)
            return (rx + ry + hop, false);
        return (null, false);
    }

    /// <summary>Call under <c>_gate</c>. False when any human link of the room (teammates included) is over the strictest limit that
    /// applies to it, or unknown while a limit is in force and no searcher has waited <see cref="UnknownPingWaitSeconds"/>. Links
    /// between units use the strictest limit of the room; a team's own link uses the strictest limit of the OTHER units (a team chose
    /// each other).</summary>
    private bool MaxP2pAllows(IReadOnlyList<Unit> units, double now)
    {
        if (!MaxP2pPing || units.Count < 2 || units.All(u => u.CustomRoomId > 0)) return true;
        var members = units.Select(LinkMembers).ToList();
        var lim = UnitLinkLimits(units, members, now);
        if (lim.All(l => l <= 0)) return true;
        for (var i = 0; i < units.Count; i++)
        {
            // a team's own link: the limits of the units that are not exempt with it
            var other = 0;
            for (var k = 0; k < units.Count; k++)
                if (k != i && !LinkExempt(units[i], units[k])) other = Stricter(other, lim[k]);
            if (other > 0)
                for (var p = 0; p < members[i].Count; p++)
                    for (var q = p + 1; q < members[i].Count; q++)
                        if (!LinkOk(units, lim, i, i, members[i][p], members[i][q], other, now)) return false;
            for (var j = i + 1; j < units.Count; j++)
            {
                if (LinkExempt(units[i], units[j])) continue;
                var room = 0;
                for (var k = 0; k < units.Count; k++)
                    if (k == i || k == j || (!LinkExempt(units[i], units[k]) && !LinkExempt(units[j], units[k]))) room = Stricter(room, lim[k]);
                if (room <= 0) continue;
                foreach (var x in members[i])
                    foreach (var y in members[j])
                        if (!LinkOk(units, lim, i, j, x, y, room, now)) return false;
            }
        }
        return true;
    }

    private bool LinkOk(IReadOnlyList<Unit> units, int[] lim, int i, int j, LinkMember x, LinkMember y, int limit, double now)
    {
        if (x.Am == y.Am) return true;
        var (rtt, measured) = LinkRtt(x, y, now);
        if (rtt is double r && r <= limit) return true;
        if (rtt is null && UnknownPingWaitElapsed(units, now)) return true;
        Unit a = units[i], b = units[j];
        var key = (Math.Min(a.LeaderNode, b.LeaderNode), Math.Max(a.LeaderNode, b.LeaderNode));
        if (_maxP2pLogged.Count > 4096) _maxP2pLogged.Clear();
        if (_maxP2pLogged.Add(key))
        {
            MaxP2pDefers++;
            var strict = Enumerable.Range(0, units.Count).Where(k => lim[k] == limit).Select(k => units[k].LeaderNode).FirstOrDefault();
            Log?.Invoke($"max-p2p: node={a.LeaderNode} (limit {Lim(lim[i])}) and node={b.LeaderNode} (limit {Lim(lim[j])}) kept apart: " +
                        (rtt is null ? "ping unknown" : $"{(measured ? "measured" : "estimated")} {rtt:0} ms") + $" > {limit} ms" +
                        (strict != a.LeaderNode && strict != b.LeaderNode ? $" (room limit of node={strict})" : "") +
                        $" (waited {now - a.Created:0.#}s / {now - b.Created:0.#}s)");
        }
        return false;
    }

    /// <summary>Unknown ping may stop blocking: 0 = never wait; otherwise once any searcher in the room has waited the configured time.</summary>
    private bool UnknownPingWaitElapsed(IReadOnlyList<Unit> units, double now) =>
        UnknownPingWaitSeconds <= 0 || units.Any(u => now - u.Created >= UnknownPingWaitSeconds);

    /// <summary>Call under <c>_gate</c>. "Avoid laggy players" of ANY member keeps every separated pair of the room apart, not only
    /// that member's own pairs (teammates excepted). "on" lets them meet only in the final quality-fallback pass after the hold.</summary>
    private bool RoomAvoidLagAllows(IReadOnlyList<Unit> units, double now)
    {
        if (!PairSeparateOn || _pairSeparations.Count == 0 || units.Count < 2) return true;
        var choice = units.Max(UnitAvoidLag);
        if (choice == 0) return true;
        var fallback = choice == 1 && _qualityFallbackFailedPairs && units.Any(u => QualityOverdue(u, now)) &&
                       units.Max(u => now - u.Created) >= PairSeparateHoldSeconds;
        for (var i = 0; i < units.Count; i++)
            for (var j = i + 1; j < units.Count; j++)
            {
                if (units[i].CustomRoomId > 0 && units[j].CustomRoomId > 0) continue;
                foreach (var amA in HumanAms(units[i]))
                    foreach (var amB in HumanAms(units[j]))
                    {
                        if (amA == amB) continue;
                        var key = PairKey(PeerRttKey(amA), PeerRttKey(amB));
                        if (!_pairSeparations.TryGetValue(key, out var s)) continue;
                        if (s.Until <= now) { _pairSeparations.Remove(key); continue; }
                        if (fallback) continue;
                        if (_pairSeparationLogged.Count > 4096) _pairSeparationLogged.Clear();
                        if (_pairSeparationLogged.Add((key.Item1 + "|room", key.Item2)))
                        {
                            PairSeparationHolds++;
                            Log?.Invoke($"pair-separate: pair={PairTag(amA, amB)} node={units[i].LeaderNode} and node={units[j].LeaderNode} kept apart " +
                                        $"({s.Metric} {s.Ms} ms, {Math.Max(0, s.Until - now) / 60:0} min left): another player of the room chose " +
                                        $"Avoid laggy players ({ConnectionFilter.AvoidLagName(choice)})");
                        }
                        return false;
                    }
            }
        return true;
    }

    // ---- refused pre-battle starts ----

    /// <summary>Call under <c>_gate</c>. Latch a pair whose pre-battle ping refused (or would refuse) the start. Never lowered or shortened.</summary>
    private void NoteRefusal(string a, string b, double ms, uint roomId, double until)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || a == b || PreBattleRefusalHoldSeconds <= 0) return;
        var key = PairKey(a, b);
        if (_preBattleRefusals.TryGetValue(key, out var old))
            _preBattleRefusals[key] = (Math.Max(old.Until, until), Math.Max(old.Ms, ms), old.Room != 0 ? old.Room : roomId);
        else
        {
            _preBattleRefusals[key] = (until, ms, roomId);
            PreBattleRefusals++;
        }
        _refusalLogged.Remove(key);
        if (_preBattleRefusals.Count > PairSeparateMax)
            foreach (var k in _preBattleRefusals.OrderBy(kv => kv.Value.Until).Take(_preBattleRefusals.Count - PairSeparateMax).Select(kv => kv.Key).ToList())
                _preBattleRefusals.Remove(k);
    }

    /// <summary>Call under <c>_gate</c>. False when two players of different units of this room have a refused pre-battle start on
    /// file. No pass relaxes it (the game would refuse the room again).</summary>
    private bool RefusalLatchAllows(IReadOnlyList<Unit> units, double now)
    {
        if (_preBattleRefusals.Count == 0 || PreBattleRefusalHoldSeconds <= 0 || units.Count < 2) return true;
        for (var i = 0; i < units.Count; i++)
            for (var j = i + 1; j < units.Count; j++)
                foreach (var amA in HumanAms(units[i]))
                    foreach (var amB in HumanAms(units[j]))
                    {
                        if (amA == amB) continue;
                        var key = PairKey(PeerRttKey(amA), PeerRttKey(amB));
                        if (!_preBattleRefusals.TryGetValue(key, out var r)) continue;
                        if (r.Until <= now) { _preBattleRefusals.Remove(key); continue; }
                        if (_refusalLogged.Count > 4096) _refusalLogged.Clear();
                        if (_refusalLogged.Add(key))
                        {
                            PreBattleRefusalHolds++;
                            Log?.Invoke($"ping-refusal: pair={PairTag(amA, amB)} node={units[i].LeaderNode} and node={units[j].LeaderNode} kept apart: " +
                                        $"pre-battle ping {r.Ms:0} ms > {PreBattleRefusalMs:0} ms{(r.Room != 0 ? $" in room={r.Room}" : "")}, " +
                                        $"{Math.Max(0, r.Until - now):0}s left (every pass)");
                        }
                        return false;
                    }
        return true;
    }

    /// <summary>Tests / tools: a refused pre-battle start between two pilots.</summary>
    public void NotePreBattleRefusal(uint amA, uint amB, double ms, double now)
    {
        if (amA == 0 || amB == 0 || amA == amB) return;
        lock (_gate) NoteRefusal(PeerRttKey(amA), PeerRttKey(amB), ms, 0, now + PreBattleRefusalHoldSeconds);
    }

    /// <summary>Call under <c>_gate</c> from a pre-battle report: the room cannot start, so it is let go at once (its cabs search again
    /// instead of being handed it back while it "loads").</summary>
    private void ReleaseRefusedRoom(uint roomId, double now)
    {
        if (!_rooms.TryGetValue(roomId, out var tr) || tr.Released) return;
        tr.Released = true;
        Log?.Invoke($"PAIR-SEARCH release-refused-room room={roomId} {tr.WorldName} age={now - tr.Room.At:0.#}s: a pre-battle ping was over " +
                    $"{PreBattleRefusalMs:0} ms, the game refuses the start; the room is not kept for its cabs");
    }

    // ---- federation: pair evidence and the home's check of the final roster ----

    /// <summary>Call under <c>_gate</c>. Every pair-evidence entry this server holds, indexed by pair-RTT key (built once per export).</summary>
    private Dictionary<string, List<(string Peer, double Ms, string Kind, double Seconds)>> PairEvidenceIndex(double now)
    {
        var idx = new Dictionary<string, List<(string, double, string, double)>>(StringComparer.Ordinal);
        void Add(string a, string b, double ms, string kind, double left)
        {
            if (left <= 0 || !double.IsFinite(ms)) return;
            if (!idx.TryGetValue(a, out var la)) idx[a] = la = new();
            la.Add((b, ms, kind, left));
            if (!idx.TryGetValue(b, out var lb)) idx[b] = lb = new();
            lb.Add((a, ms, kind, left));
        }
        foreach (var kv in _preBattleRefusals) Add(kv.Key.A, kv.Key.B, kv.Value.Ms, "r", kv.Value.Until - now);
        if (PairSeparateOn) foreach (var kv in _pairSeparations) Add(kv.Key.A, kv.Key.B, kv.Value.Ms, "s", kv.Value.Until - now);
        if (PingAwarePeerTtlSeconds > 0) foreach (var kv in _peerRtt) Add(kv.Key.A, kv.Key.B, kv.Value.Rtt, "m", PingAwarePeerTtlSeconds - (now - kv.Value.At));
        return idx;
    }

    /// <summary>Call under <c>_gate</c>. A ticket's pair evidence for peers: refusals first, then separations, then the highest measured samples.</summary>
    private PairEvidence[] ExportPairEvidence(Unit u, Dictionary<string, List<(string Peer, double Ms, string Kind, double Seconds)>> idx)
    {
        if (idx.Count == 0) return Array.Empty<PairEvidence>();
        var list = new List<PairEvidence>();
        for (var i = 0; i < u.Clients.Count && i < u.Players.Count; i++)
        {
            if (!Unit.IsHuman(u.Clients[i]) || u.Players[i].BanapassportAmId == 0) continue;
            if (!idx.TryGetValue(PeerRttKey(u.Players[i].BanapassportAmId), out var l)) continue;
            list.AddRange(l.Select(e => new PairEvidence(i, e.Peer, Math.Round(e.Ms), e.Kind, Math.Round(e.Seconds, 1))));
        }
        static int Rank(string k) => k == "r" ? 0 : k == "s" ? 1 : 2;
        return list.OrderBy(e => Rank(e.Kind)).ThenByDescending(e => e.Ms).Take(PairEvidenceMaxWire).ToArray();
    }

    internal static bool IsPairKey(string? k) => k is { Length: 16 } && k.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>Call under <c>_gate</c>. Merge one evidence entry between two pair-RTT keys (a peer's ticket or a home's veto).</summary>
    private void MergePairEvidence(string a, string b, double ms, string kind, double seconds, double now)
    {
        if (!IsPairKey(a) || !IsPairKey(b) || a == b || !double.IsFinite(ms) || ms < 0 || ms > 5000 || !double.IsFinite(seconds) || seconds <= 0) return;
        switch (kind)
        {
            case "r":
                NoteRefusal(a, b, ms, 0, now + Math.Min(seconds, Math.Max(PreBattleRefusalHoldSeconds, 0)));
                break;
            case "s":
                if (!PairSeparateOn) return;
                var key = PairKey(a, b);
                var until = now + Math.Min(seconds, PairSeparateCooldownSeconds);
                if (_pairSeparations.TryGetValue(key, out var old) && old.Until >= until) return;
                _pairSeparations[key] = (until, (int)Math.Round(ms), "peer", old.Room);
                if (_pairSeparations.Count > PairSeparateMax)
                    foreach (var k in _pairSeparations.OrderBy(kv => kv.Value.Until).Take(_pairSeparations.Count - PairSeparateMax).Select(kv => kv.Key).ToList())
                        _pairSeparations.Remove(k);
                break;
            case "m":
                if (PingAwarePeerTtlSeconds <= 0) return;
                RememberPeerRtt(a, b, ms, now - Math.Max(0, PingAwarePeerTtlSeconds - seconds));
                break;
        }
    }

    /// <summary>Call under <c>_gate</c> (ticket ingest). A peer speaks only for its own ticket's seats: each entry is tied to one of them.</summary>
    private void IngestPairEvidence(Unit u, IReadOnlyList<PairEvidence>? ev, double now)
    {
        if (ev is null) return;
        foreach (var e in ev.Take(PairEvidenceMaxWire))
        {
            if (e.Seat < 0 || e.Seat >= u.Clients.Count || e.Seat >= u.Players.Count || !Unit.IsHuman(u.Clients[e.Seat])) continue;
            var am = u.Players[e.Seat].BanapassportAmId;
            if (am == 0) continue;
            MergePairEvidence(PeerRttKey(am), e.Peer, e.Ms, e.Kind, e.Seconds, now);
        }
    }

    /// <summary>Call under <c>_gate</c> (host, proposing). What the homes need to check every link of this room.</summary>
    private OfferRoster BuildOfferRoster(IReadOnlyList<Unit> units, double now)
    {
        var seats = new List<(string, int)>();
        for (var i = 0; i < units.Count; i++)
            foreach (var am in HumanAms(units[i])) seats.Add((PeerRttKey(am), i));
        var lim = MaxP2pPing ? UnitLinkLimits(units, units.Select(LinkMembers).ToList(), now).Aggregate(0, Stricter) : 0;
        var al = PairSeparateOn ? units.Max(UnitAvoidLag) : 0;
        var fb = al == 1 && _qualityFallbackFailedPairs && units.Any(u => QualityOverdue(u, now)) &&
                 units.Max(u => now - u.Created) >= PairSeparateHoldSeconds;
        return new OfferRoster(seats, lim, al, fb);
    }

    /// <summary>The roster the host sends with an offer (null = unknown offer or a player-created room).</summary>
    public OfferRoster? ProposalRoster(string offerId)
    {
        lock (_gate) return _proposals.TryGetValue(offerId, out var p) ? p.Roster : null;
    }

    /// <summary>Call under <c>_gate</c> (home, answering an offer). The links of the final roster this home's own evidence rules out:
    /// a refused pre-battle start, a separated pair while a player chose Avoid laggy players, or a measured sample over the room's
    /// limit. Teammates are not judged against each other.</summary>
    private List<(string A, string B, double Ms, string Kind, double Seconds)> RosterConflicts(OfferRoster roster, double now)
    {
        var bad = new List<(string, string, double, string, double)>();
        var seats = roster.Seats.Where(s => IsPairKey(s.Key)).Take(8).ToList();
        for (var i = 0; i < seats.Count; i++)
            for (var j = i + 1; j < seats.Count; j++)
            {
                if (seats[i].Unit == seats[j].Unit || seats[i].Key == seats[j].Key) continue;
                var key = PairKey(seats[i].Key, seats[j].Key);
                if (PreBattleRefusalHoldSeconds > 0 && _preBattleRefusals.TryGetValue(key, out var r) && r.Until > now)
                    bad.Add((key.Item1, key.Item2, r.Ms, "r", r.Until - now));
                else if (roster.AvoidLag > 0 && !(roster.AvoidLag == 1 && roster.SeparationFallback) && PairSeparateOn &&
                         _pairSeparations.TryGetValue(key, out var s) && s.Until > now)
                    bad.Add((key.Item1, key.Item2, s.Ms, "s", s.Until - now));
                else if (roster.LimitMs > 0 && PingAwarePeerTtlSeconds > 0 && _peerRtt.TryGetValue(key, out var m) &&
                         now - m.At <= PingAwarePeerTtlSeconds && m.Rtt > roster.LimitMs)
                    bad.Add((key.Item1, key.Item2, m.Rtt, "m", PingAwarePeerTtlSeconds - (now - m.At)));
            }
        return bad;
    }

    /// <summary>Host: a home refused an offer for links it knows are bad. Its evidence is merged (only links between two players of this
    /// offer's roster, so a home cannot touch unrelated pairs), so the host does not offer the same room again.</summary>
    public void HostNoteVeto(string offerId, string home, IReadOnlyList<(string A, string B, double Ms, string Kind, double Seconds)> veto, double now)
    {
        lock (_gate)
        {
            if (!_proposals.TryGetValue(offerId, out var p) || p.Roster is null || !p.Homes.ContainsKey(home)) return;
            var inRoom = p.Roster.Seats.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
            var n = 0;
            foreach (var (a, b, ms, kind, seconds) in veto.Take(PairEvidenceMaxWire))
                if (inRoom.Contains(a) && inRoom.Contains(b)) { MergePairEvidence(a, b, ms, kind, seconds, now); n++; }
            if (n > 0)
                Log?.Invoke($"XMATCH-VETO offer={offerId[..Math.Min(8, offerId.Length)]} room={p.RoomId} home={Short(home)}: {n} bad link(s) the home knew; kept apart here too");
        }
    }
}
