using nue.protocol.mms;
using System.Text.Json.Serialization;
using ServerInfinite.RelayFallback;

namespace ServerInfinite.Matchmaking;

/// <summary>[2026-12-11 room issues] One seat's trouble words as they travel between servers (plain code words only: never an address
/// or a port number). [2026-12-13 room disconnect v2] <paramref name="With"/>: with "pair", the other seat's per-room key.</summary>
public sealed record SeatIssueWire(string Pk, IReadOnlyList<string> Codes, string? DeadKind, string? With = null);

/// <summary>[2026-12-11 room issues] Trouble words of a room to send to another server of it (taken once by the federation loop).</summary>
public sealed record IssueNotice(string To, uint RoomId, IReadOnlyList<SeatIssueWire> Seats);

/// <summary>[2026-12-11 room issues] One seat of <see cref="LastRoomView"/>: its per-room pilot key, whether it is the asking
/// player's own seat, and its trouble words. [2026-12-13] <c>pairWith</c>: with "pair", the other seat of the pair.</summary>
public sealed record LastRoomSeatView(
    [property: JsonPropertyName("pk")] string Pk,
    [property: JsonPropertyName("you")] bool You,
    [property: JsonPropertyName("issues")] IReadOnlyList<string> Issues,
    [property: JsonPropertyName("deadKind"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DeadKind,
    [property: JsonPropertyName("pairWith"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PairWith = null);

/// <summary>[2026-12-11 room issues] "lastRoom" of GET /tag/room/{pilotId} when the card is not in a room any more: why the last room
/// had trouble, per seat. Left out when there is nothing to say.</summary>
public sealed record LastRoomView(
    [property: JsonPropertyName("roomId")] uint RoomId,
    [property: JsonPropertyName("seats")] IReadOnlyList<LastRoomSeatView> Seats);

/// <summary>
/// [2026-12-11 room issues] What went wrong with which seat of a room that did not start, kept like the room outcome (after the
/// room view is gone, until it is evicted with the outcome), so a player's Client can say who was missing and why.
/// <list type="bullet">
/// <item><c>noshow_fetch</c>: the seat's cab never asked for the room. <c>noshow_relay</c>: it never reached the relay.
/// <c>no_relay_support</c>: its hook has no relay support.</item>
/// <item>[2026-12-13 room disconnect v2] <c>dead</c>: two or more other cabs could not hear it in the FIRST WAVE of DEAD reports
/// (<see cref="DeadWaveSeconds"/> from the first one), counting only first-hand reasons (a cab passing on another cab's report is not a
/// second reporter), and never counting a report from a seat that is itself named. <c>deadKind</c>: "silent" (heard, then lost),
/// "unreachable" (nothing ever came through) or "left" (its hook left the relay). Reports after the wave, or in a room that was
/// already let go for another reason, are the cascade of cabs giving up and name nobody.</item>
/// <item>[2026-12-13] <c>pair</c> (with <c>pairWith</c>): the only reports about two seats are each other's: those two could not
/// connect to each other, and neither is blamed.</item>
/// <item><c>port_closed</c> / <c>port_remapped</c>: the seat's own Client could not open (or keep) its game port automatically. That
/// alone proves nothing (a manual forward or IPv6 works without it), so [2026-12-13] it is only ever shown to that seat's OWN player,
/// and only when other players could not reach that seat (dead "unreachable" or a pair). It never travels to other servers.</item>
/// <item>Words only; keys are the per-room hashes already in the room view. No ids, addresses or ports.</item>
/// </list>
/// Cross-server rooms: the host (it alone hears the relay's DEAD reports) sends its words to the other servers of the room as a full
/// snapshot (the dead and pair words there are replaced by the host's).
/// </summary>
public sealed partial class Matchmaker
{
    public const string IssueNoShowFetch = "noshow_fetch", IssueNoShowRelay = "noshow_relay", IssueNoRelaySupport = "no_relay_support",
        IssueDead = "dead", IssuePair = "pair", IssuePortClosed = "port_closed", IssuePortRemapped = "port_remapped";
    public const string DeadKindSilent = "silent", DeadKindUnreachable = "unreachable", DeadKindLeft = "left";

    /// <summary>Different cabs that must report a seat dead before its Client may be told it was the one (a lone report names nobody).</summary>
    public int DeadSeatIssueReporters { get; set; } = 2;

    /// <summary>[2026-12-13 room disconnect v2] Only DEAD reports this soon after the room's first one can name a seat; later ones are
    /// cabs that saw the others give up.</summary>
    public double DeadWaveSeconds { get; set; } = 4.0;

    private static readonly string[] IssueOrder =
        { IssueNoShowFetch, IssueNoShowRelay, IssueNoRelaySupport, IssueDead, IssuePair, IssuePortClosed, IssuePortRemapped };
    private static bool KnownIssue(string? c) => c is not null && IssueOrder.Contains(c);
    private static bool IsPortIssue(string c) => c is IssuePortClosed or IssuePortRemapped;
    private static bool IsDeadOrPair(string c) => c is IssueDead or IssuePair;
    private bool IsOwnHome(CurSeat s) => s.Home is null ? !s.Foreign : s.Home == SelfHome || s.Home == FedSelfId;

    /// <summary>[2026-12-13] First-hand DEAD reasons: this cab itself could not hear the seat. "Another cab said so" (the hook's
    /// peer-said, 4) is not an independent reporter.</summary>
    public static bool IsFirstHandDeadReason(int reason) =>
        reason is RelayWire.DeadRelaySilent or RelayWire.DeadWentSilent or RelayWire.DeadRelayDropped or RelayWire.DeadNeverCame or RelayWire.DeadTest;

    private sealed class SeatIssues
    {
        public readonly HashSet<string> Codes = new(StringComparer.Ordinal);
        public string? DeadKind;
        public string? PairWith;
    }

    private readonly record struct DeadEdge(string From, string To, int Reason);

    private sealed class RoomIssues
    {
        public double At;
        public bool PortsNoted;
        /// <summary>[2026-12-13] Time of the first counted DEAD report (-1 = none yet), and every counted report (reporter -> seat).</summary>
        public double WaveStart = -1;
        public readonly List<DeadEdge> Edges = new();
        public readonly Dictionary<string, SeatIssues> Seats = new(StringComparer.Ordinal);
    }

    /// <summary>roomId -> per-seat trouble words, by per-room pilot key. Kept as long as the room outcome is.</summary>
    private readonly Dictionary<uint, RoomIssues> _roomIssues = new();
    private readonly List<IssueNotice> _issueOut = new();

    /// <summary>Call under _gate. The room's record (made when the first word comes in); the oldest go beyond <c>RoomOutcomeMax</c>.</summary>
    private RoomIssues IssuesOf(uint roomId, double now)
    {
        if (_roomIssues.TryGetValue(roomId, out var ri)) return ri;
        _roomIssues[roomId] = ri = new RoomIssues { At = now };
        if (_roomIssues.Count > RoomOutcomeMax)
            foreach (var k in _roomIssues.OrderBy(kv => kv.Value.At).Take(_roomIssues.Count - RoomOutcomeMax).Select(kv => kv.Key).ToList())
                if (k != roomId) _roomIssues.Remove(k);
        return ri;
    }

    /// <summary>Call under _gate. True when this added a word (or a dead kind) that was not there.</summary>
    private bool NoteSeatIssue(uint roomId, string? pk, string code, string? deadKind, double now, string? pairWith = null)
    {
        if (roomId == 0 || !Hex16(pk) || !KnownIssue(code)) return false;
        if (code == IssuePair && (!Hex16(pairWith) || pairWith == pk)) return false;
        var ri = IssuesOf(roomId, now);
        ri.At = now;
        if (!ri.Seats.TryGetValue(pk!, out var si)) ri.Seats[pk!] = si = new SeatIssues();
        var added = si.Codes.Add(code);
        if (code == IssueDead && si.DeadKind is null && deadKind is DeadKindSilent or DeadKindUnreachable or DeadKindLeft) { si.DeadKind = deadKind; added = true; }
        if (code == IssuePair && si.PairWith != pairWith) { si.PairWith = pairWith; added = true; }
        return added;
    }

    /// <summary>Call under _gate: the per-room pilot key of the seat of this cab (the room view's seat, else the card it entered with).</summary>
    private string? SeatKeyOfNode(uint roomId, uint nodeId)
    {
        if (_curRooms.TryGetValue(roomId, out var cr) && cr.Seats.FirstOrDefault(s => s.NodeId == nodeId && s.Human)?.PilotKey is { } pk) return pk;
        if (_rooms.TryGetValue(roomId, out var tr) && tr.AmByNode.TryGetValue(nodeId, out var am) && am != 0) return SeatPilotKey(roomId, am);
        return null;
    }

    /// <summary>Call under _gate, from the no-show judgment: which absent seat was absent for which reason.</summary>
    private void NoteNoShowIssues(RoomTrack tr, IEnumerable<uint> absentNodes, List<Client>? noRelay, bool byFetch, double now)
    {
        var roomId = tr.Room.RoomId;
        var changed = false;
        foreach (var node in absentNodes.Distinct())
        {
            var code = noRelay != null && noRelay.Any(c => c.NodeId == node) ? IssueNoRelaySupport : byFetch ? IssueNoShowFetch : IssueNoShowRelay;
            changed |= NoteSeatIssue(roomId, SeatKeyOfNode(roomId, node), code, null, now);
        }
        if (!changed) return;
        NotePortStatus(roomId, now);
        QueueIssues(roomId, null);
    }

    /// <summary>
    /// Call under _gate, from a DEAD report. [2026-12-13 room disconnect v2] Only first-hand reports of the first wave count, never in a
    /// room let go before its first report, and never from a seat that is itself named. Then the words are worked out again from every
    /// counted report: a seat at least <see cref="DeadSeatIssueReporters"/> cabs could not hear is "dead"; two seats whose only reports
    /// are each other's are a "pair" (neither is blamed).
    /// </summary>
    private void NoteDeadIssues(RoomTrack tr, RelayDeadReport rep, double now)
    {
        if (DeadSeatIssueReporters <= 0) return;
        var room = tr.Room;
        var why = RelayWire.DeadReasonText(rep.Reason);
        if (!IsFirstHandDeadReason(rep.Reason))
        {
            Log?.Invoke($"ROOM-ISSUES room={room.RoomId} from seat {rep.ReporterSlot} reason={why}: passed on from another cab, not counted");
            return;
        }
        if (tr.ReleasedBeforeDead)
        {
            Log?.Invoke($"ROOM-ISSUES room={room.RoomId} from seat {rep.ReporterSlot} reason={why}: the room was let go before any DEAD report, not counted");
            return;
        }
        var ri = IssuesOf(room.RoomId, now);
        if (ri.WaveStart >= 0 && now - ri.WaveStart > DeadWaveSeconds)
        {
            Log?.Invoke($"ROOM-ISSUES room={room.RoomId} from seat {rep.ReporterSlot} reason={why}: {now - ri.WaveStart:0.#}s after the first report (cabs giving up), not counted");
            return;
        }
        var from = SeatKeyOfSlot(room, rep.ReporterSlot);
        if (from is null) return;
        if (DeadVerdict(ri).Named.ContainsKey(from))
        {
            Log?.Invoke($"ROOM-ISSUES room={room.RoomId} from seat {rep.ReporterSlot} reason={why}: the reporting seat is itself named, not counted");
            return;
        }
        if (ri.WaveStart < 0) ri.WaveStart = now;
        var added = false;
        foreach (var (slot, _) in rep.Dead)
        {
            var to = SeatKeyOfSlot(room, slot);
            if (to is null || to == from || ri.Edges.Any(e => e.From == from && e.To == to)) continue;
            ri.Edges.Add(new DeadEdge(from, to, rep.Reason));
            added = true;
        }
        if (!added || !ApplyDeadVerdict(room.RoomId, ri, now)) return;
        NotePortStatus(room.RoomId, now);
        QueueIssues(room.RoomId, null);
    }

    /// <summary>Call under _gate: the per-room pilot key of a human seat by its relay slot (the room's client order).</summary>
    private string? SeatKeyOfSlot(Room room, int slot)
    {
        if (slot < 0 || slot >= room.Clients.Count) return null;
        var c = room.Clients[slot].Client;
        return Unit.IsHuman(c) ? SeatKeyOfNode(room.RoomId, c.NodeId) : null;
    }

    /// <summary>[2026-12-13] Who the counted reports name, and how ("silent" / "unreachable" / "left"), plus the pairs that only named each
    /// other. Seats with the most reporters are judged first; a named seat's own reports never count against anyone else.</summary>
    private (Dictionary<string, string> Named, List<(string A, string B)> Pairs) DeadVerdict(RoomIssues ri)
    {
        var named = new Dictionary<string, string>(StringComparer.Ordinal);
        var pairs = new List<(string, string)>();
        if (ri.Edges.Count == 0 || DeadSeatIssueReporters <= 0) return (named, pairs);
        var byTo = ri.Edges.GroupBy(e => e.To, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var to in byTo.OrderByDescending(kv => kv.Value.Select(e => e.From).Distinct().Count()).ThenBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key))
        {
            var eff = byTo[to].Where(e => !named.ContainsKey(e.From)).ToList();
            if (eff.Select(e => e.From).Distinct(StringComparer.Ordinal).Count() < DeadSeatIssueReporters) continue;
            named[to] = eff.Any(e => e.Reason == RelayWire.DeadRelayDropped) ? DeadKindLeft
                : eff.Any(e => e.Reason == RelayWire.DeadWentSilent) ? DeadKindSilent : DeadKindUnreachable;
        }
        List<string> Reporters(string to) => byTo.TryGetValue(to, out var l)
            ? l.Select(e => e.From).Where(f => !named.ContainsKey(f)).Distinct(StringComparer.Ordinal).ToList() : new List<string>();
        foreach (var e in ri.Edges)
        {
            if (named.ContainsKey(e.From) || named.ContainsKey(e.To) || string.CompareOrdinal(e.From, e.To) >= 0) continue;
            var ra = Reporters(e.From);
            var rb = Reporters(e.To);
            if (ra.Count == 1 && ra[0] == e.To && rb.Count == 1 && rb[0] == e.From && !pairs.Contains((e.From, e.To))) pairs.Add((e.From, e.To));
        }
        return (named, pairs);
    }

    /// <summary>Call under _gate: replaces the dead and pair words of the room's seats with <see cref="DeadVerdict"/>. True when anything changed.</summary>
    private bool ApplyDeadVerdict(uint roomId, RoomIssues ri, double now)
    {
        var (named, pairs) = DeadVerdict(ri);
        var partner = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (a, b) in pairs) { partner[a] = b; partner[b] = a; }
        var changed = false;
        foreach (var pk in ri.Seats.Keys.Concat(named.Keys).Concat(partner.Keys).Distinct(StringComparer.Ordinal).ToList())
        {
            if (!ri.Seats.TryGetValue(pk, out var si)) ri.Seats[pk] = si = new SeatIssues();
            var kind = named.TryGetValue(pk, out var k) ? k : null;
            var with = partner.TryGetValue(pk, out var w) ? w : null;
            if (si.Codes.Contains(IssueDead) != (kind != null) || si.DeadKind != kind) changed = true;
            if (si.Codes.Contains(IssuePair) != (with != null) || si.PairWith != with) changed = true;
            si.Codes.Remove(IssueDead); si.Codes.Remove(IssuePair);
            si.DeadKind = kind; si.PairWith = with;
            if (kind != null) si.Codes.Add(IssueDead);
            if (with != null) si.Codes.Add(IssuePair);
        }
        if (changed) ri.At = now;
        return changed;
    }

    /// <summary>The router words for one local cab, or null: <c>port_closed</c> when the Client's port mapping says the game port was
    /// not opened on the router, <c>port_remapped</c> when the router (or NAT) changed the game port and no mapping keeps it.
    /// [2026-12-13] Only a hint about automatic port opening: a manual forward or IPv6 works without it, so it is never shown on its own.</summary>
    private string? PortIssueOf(Client c, uint am)
    {
        PortMapInfo? info = null;
        if (PortMapOf != null && am != 0) try { info = PortMapOf(am); } catch (Exception) { /* no report */ }
        var local = (int)c.LocalPort; var global = (int)c.GlobalPort;
        var fine = info is { State: "working" or "shared" };
        if (info != null && !fine)
        {
            var p = info.Ports.FirstOrDefault(x => x.Port == local);
            if (info.State == "failed" || p.Port != 0 && !p.Mapped) return IssuePortClosed;
            if (p.Port != 0 && p.Mapped && global != 0 && p.ExternalPort != global) return IssuePortRemapped;
        }
        if (!fine && local != 0 && global != 0 && global != local && (info == null || info.Ports.All(x => x.Port != local || !x.Mapped)))
            return IssuePortRemapped;
        return null;
    }

    /// <summary>Call under _gate: note the router state of this server's own cabs of the room, once (the Client's port mapping is only
    /// known here). Needs the room's tracking; a room this server no longer tracks says nothing.</summary>
    private bool NotePortStatus(uint roomId, double now)
    {
        var added = false;
        if (!_rooms.TryGetValue(roomId, out var tr)) return false;
        var ri = IssuesOf(roomId, now);
        if (ri.PortsNoted) return false;
        ri.PortsNoted = true;
        foreach (var c in tr.Humans.Where(h => Unit.IsHuman(h) && !tr.Room.IsForeign(h)))
        {
            if (!tr.AmByNode.TryGetValue(c.NodeId, out var am) || am == 0) continue;
            if (PortIssueOf(c, am) is { } code) added |= NoteSeatIssue(roomId, SeatPilotKey(roomId, am), code, null, now);
        }
        return added;
    }

    // ---------------------------------------------------------------- federation

    private static List<string> InOrder(IEnumerable<string> codes) => IssueOrder.Where(codes.Contains).ToList();

    /// <summary>Call under _gate, in a cross-server room. The host tells the other servers of the room every word so far except router
    /// words (those are only for a seat's own player, on its own server). [2026-12-13] Other servers send nothing back.</summary>
    private void QueueIssues(uint roomId, string? except)
    {
        if (!FedEnabled || string.IsNullOrEmpty(FedSelfId)) return;
        if (!_curRooms.TryGetValue(roomId, out var cr) || !cr.Cross) return;
        if (!_roomIssues.TryGetValue(roomId, out var ri)) return;
        if (cr.Host != SelfHome && cr.Host != FedSelfId) return;
        var seats = ri.Seats.Select(kv => new SeatIssueWire(kv.Key, InOrder(kv.Value.Codes.Where(c => !IsPortIssue(c))),
                kv.Value.Codes.Contains(IssueDead) ? kv.Value.DeadKind : null, kv.Value.Codes.Contains(IssuePair) ? kv.Value.PairWith : null))
            .Where(s => s.Codes.Count > 0).Take(8).ToList();
        var to = cr.Seats.Select(s => s.Home).Where(h => h is { Length: > 0 } && h != SelfHome && h != FedSelfId && h != except).Distinct().ToList();
        // an empty snapshot still goes out once words were sent, so the other servers drop dead / pair words the host took back
        if (seats.Count == 0 && ri.Edges.Count == 0) return;
        foreach (var h in to) _issueOut.Add(new IssueNotice(h!, roomId, seats));
    }

    /// <summary>Issue words to send to other servers (taken once).</summary>
    public List<IssueNotice> TakeIssueNotices()
    {
        lock (_gate)
        {
            var l = _issueOut.ToList();
            _issueOut.Clear();
            return l;
        }
    }

    /// <summary>The host of a room says which seats had trouble (only the host, or a server with a seat in the room; a room this server
    /// already forgot is still known through the cards it had in it). [2026-12-13] Router words from another server are never taken (they
    /// are only for that seat's own player); the host's dead and pair words replace the ones here (it alone hears the DEAD reports).</summary>
    public bool ApplyPeerIssues(string from, int fromBlock, uint roomId, IReadOnlyCollection<SeatIssueWire> seats, double now)
    {
        if (roomId == 0) return false;
        lock (_gate)
        {
            var known = _curRooms.TryGetValue(roomId, out var cr)
                ? cr.Host == from || cr.Seats.Any(s => s.Home == from)
                : _roomOutcome.ContainsKey(roomId) || _lastRoomByAm.ContainsValue(roomId);
            if (!known) return false;
            var snapshot = cr is null || cr.Host == from;
            var changed = false;
            if (snapshot && _roomIssues.TryGetValue(roomId, out var have))
            {
                var incoming = seats.Take(8).Where(s => Hex16(s.Pk)).ToDictionary(s => s.Pk, s => s, StringComparer.Ordinal);
                foreach (var (pk, si) in have.Seats)
                {
                    var w = incoming.TryGetValue(pk, out var x) ? x : null;
                    if (si.Codes.Contains(IssueDead) && (w is null || !w.Codes.Contains(IssueDead))) { si.Codes.Remove(IssueDead); si.DeadKind = null; changed = true; }
                    if (si.Codes.Contains(IssuePair) && (w is null || !w.Codes.Contains(IssuePair) || w.With != si.PairWith)) { si.Codes.Remove(IssuePair); si.PairWith = null; changed = true; }
                }
            }
            foreach (var s in seats.Take(8))
            {
                if (!Hex16(s.Pk)) continue;
                foreach (var c in s.Codes.Take(6))
                {
                    if (!KnownIssue(c) || IsPortIssue(c) || IsDeadOrPair(c) && !snapshot) continue;
                    changed |= NoteSeatIssue(roomId, s.Pk, c, c == IssueDead ? s.DeadKind : null, now, c == IssuePair ? s.With : null);
                }
            }
            if (changed)
            {
                NotePortStatus(roomId, now);
                QueueIssues(roomId, from);   // the host passes new words on to the others
                Log?.Invoke($"ROOM-ISSUES room={roomId} from {Short(from)}: seat words noted");
            }
            return true;
        }
    }

    // ---------------------------------------------------------------- reading

    /// <summary>Call under _gate: the words of one seat of a room. Router words only for the seat's own player (<paramref name="own"/>), and
    /// only when other players could not reach that seat. A room with a battle report is not a failed room: no words.</summary>
    private (IReadOnlyList<string>? Codes, string? DeadKind, string? PairWith) IssueWordsOf(uint roomId, string? pk, bool own)
    {
        if (pk is null || !_roomIssues.TryGetValue(roomId, out var ri) || !ri.Seats.TryGetValue(pk, out var si)) return (null, null, null);
        if (_roomOutcome.TryGetValue(roomId, out var o) && o.Reason == "played") return (null, null, null);
        var unreachable = si.Codes.Contains(IssueDead) && si.DeadKind == DeadKindUnreachable || si.Codes.Contains(IssuePair);
        var list = InOrder(si.Codes.Where(c => !IsPortIssue(c) || own && unreachable)).Take(4).ToList();
        return list.Count == 0 ? (null, null, null)
            : (list, list.Contains(IssueDead) ? si.DeadKind : null, list.Contains(IssuePair) ? si.PairWith : null);
    }

    /// <summary>Call under _gate: the words of one seat of the asking card's current room (<paramref name="you"/> = the asking card's seat).</summary>
    private (IReadOnlyList<string>? Codes, string? DeadKind, string? PairWith) IssueWordsForSeat(CurRoom cr, CurSeat s, bool you) =>
        s.Human ? IssueWordsOf(cr.RoomId, s.PilotKey, you) : (null, null, null);

    /// <summary>The trouble words of the card's last room, for when its room view is gone (null = nothing to say).</summary>
    public LastRoomView? LastRoomIssuesOf(uint pilotId)
    {
        if (pilotId == 0) return null;
        lock (_gate)
        {
            uint roomId;
            if (_curByAm.TryGetValue(pilotId, out var cur)) roomId = cur;
            else if (!_lastRoomByAm.TryGetValue(pilotId, out roomId)) return null;
            // [2026-12-11] the card already searched again and is in a new room that has nothing to say: the words of the room
            // before it are still its last room's (they are kept until evicted with the outcome)
            if (!_roomIssues.ContainsKey(roomId) && _lastRoomByAm.TryGetValue(pilotId, out var before) && before != roomId) roomId = before;
            if (!_roomIssues.TryGetValue(roomId, out var ri)) return null;
            var own = SeatPilotKey(roomId, pilotId);   // the asking card's own seat ("you")
            var seats = new List<LastRoomSeatView>();
            foreach (var pk in ri.Seats.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList())
            {
                var (codes, dk, pw) = IssueWordsOf(roomId, pk, pk == own);
                if (codes != null) seats.Add(new LastRoomSeatView(pk, pk == own, codes, dk, pw));
            }
            return seats.Count == 0 ? null : new LastRoomView(roomId, seats);
        }
    }
}
