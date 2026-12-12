using nue.protocol.mms;
using System.Text.Json.Serialization;
using ServerInfinite.RelayFallback;

namespace ServerInfinite.Matchmaking;

/// <summary>[2026-12-11 room issues] One seat's trouble words as they travel between servers (plain code words only, router words
/// included: never an address or a port number).</summary>
public sealed record SeatIssueWire(string Pk, IReadOnlyList<string> Codes, string? DeadKind);

/// <summary>[2026-12-11 room issues] Trouble words of a room to send to another server of it (taken once by the federation loop).</summary>
public sealed record IssueNotice(string To, uint RoomId, IReadOnlyList<SeatIssueWire> Seats);

/// <summary>[2026-12-11 room issues] One seat of <see cref="LastRoomView"/>: its per-room pilot key, whether it is the asking
/// player's own seat, and its trouble words.</summary>
public sealed record LastRoomSeatView(
    [property: JsonPropertyName("pk")] string Pk,
    [property: JsonPropertyName("you")] bool You,
    [property: JsonPropertyName("issues")] IReadOnlyList<string> Issues,
    [property: JsonPropertyName("deadKind"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DeadKind);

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
/// <c>no_relay_support</c>: its hook has no relay support. <c>dead</c>: two or more other cabs could not hear it (a lone report
/// names nobody), with <c>deadKind</c> "silent" (it was heard, then stopped) or "unreachable" (nothing came through).</item>
/// <item><c>port_closed</c> / <c>port_remapped</c>: the seat's own router did not open or kept its game port. [2026-12-12] Shown on the
/// affected seat to EVERY player of the room (so nobody has to guess who has the bad network setup). Only the word travels: the
/// fix hint stays on the player's own Client, and no address or port number ever leaves the server.</item>
/// <item>Words only; keys are the per-room hashes already in the room view. No ids, addresses or ports.</item>
/// </list>
/// Cross-server rooms: the host passes all words (router words too) to the other servers of the room, and every other server tells the
/// host the router words of its own seats (federation <c>/issues</c>, older peers answer "not found" and are skipped for a while).
/// </summary>
public sealed partial class Matchmaker
{
    public const string IssueNoShowFetch = "noshow_fetch", IssueNoShowRelay = "noshow_relay", IssueNoRelaySupport = "no_relay_support",
        IssueDead = "dead", IssuePortClosed = "port_closed", IssuePortRemapped = "port_remapped";
    public const string DeadKindSilent = "silent", DeadKindUnreachable = "unreachable";

    /// <summary>Different cabs that must report a seat dead before its Client may be told it was the one (a lone report names nobody).</summary>
    public int DeadSeatIssueReporters { get; set; } = 2;

    private static readonly string[] IssueOrder =
        { IssueNoShowFetch, IssueNoShowRelay, IssueNoRelaySupport, IssueDead, IssuePortClosed, IssuePortRemapped };
    private static bool KnownIssue(string? c) => c is not null && IssueOrder.Contains(c);
    private static bool IsPortIssue(string c) => c is IssuePortClosed or IssuePortRemapped;
    private bool IsOwnHome(CurSeat s) => s.Home is null ? !s.Foreign : s.Home == SelfHome || s.Home == FedSelfId;

    private sealed class SeatIssues
    {
        public readonly HashSet<string> Codes = new(StringComparer.Ordinal);
        public string? DeadKind;
    }

    private sealed class RoomIssues
    {
        public double At;
        public bool PortsNoted;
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
    private bool NoteSeatIssue(uint roomId, string? pk, string code, string? deadKind, double now)
    {
        if (roomId == 0 || !Hex16(pk) || !KnownIssue(code)) return false;
        var ri = IssuesOf(roomId, now);
        ri.At = now;
        if (!ri.Seats.TryGetValue(pk!, out var si)) ri.Seats[pk!] = si = new SeatIssues();
        var added = si.Codes.Add(code);
        if (code == IssueDead && si.DeadKind is null && deadKind is DeadKindSilent or DeadKindUnreachable) { si.DeadKind = deadKind; added = true; }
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

    /// <summary>Call under _gate, from a DEAD report: a seat that at least <see cref="DeadSeatIssueReporters"/> cabs could not hear is named.
    /// "silent" = it was heard and then stopped; anything else = nothing came through from it.</summary>
    private void NoteDeadIssues(RoomTrack tr, RelayDeadReport rep, double now)
    {
        if (DeadSeatIssueReporters <= 0) return;
        var room = tr.Room;
        var kind = rep.Reason == RelayWire.DeadWentSilent ? DeadKindSilent : DeadKindUnreachable;
        var changed = false;
        foreach (var (slot, reporters) in rep.Dead)
        {
            if (reporters < DeadSeatIssueReporters || slot < 0 || slot >= room.Clients.Count) continue;
            var c = room.Clients[slot].Client;
            if (!Unit.IsHuman(c)) continue;
            changed |= NoteSeatIssue(room.RoomId, SeatKeyOfNode(room.RoomId, c.NodeId), IssueDead, kind, now);
        }
        if (!changed) return;
        NotePortStatus(room.RoomId, now);
        QueueIssues(room.RoomId, null);
    }

    /// <summary>The router words for one local cab, or null: <c>port_closed</c> when the Client's port mapping says the game port was
    /// not opened on the router, <c>port_remapped</c> when the router (or NAT) changed the game port and no mapping keeps it.</summary>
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

    /// <summary>Call under _gate, in a cross-server room. The host tells the other servers of the room every word so far (router words
    /// included); any other server tells the host the router words of its own seats (its Client's port mapping is only known here).</summary>
    private void QueueIssues(uint roomId, string? except)
    {
        if (!FedEnabled || string.IsNullOrEmpty(FedSelfId)) return;
        if (!_curRooms.TryGetValue(roomId, out var cr) || !cr.Cross) return;
        if (!_roomIssues.TryGetValue(roomId, out var ri)) return;
        if (cr.Host == SelfHome || cr.Host == FedSelfId)
        {
            var seats = ri.Seats.Select(kv => new SeatIssueWire(kv.Key, InOrder(kv.Value.Codes), kv.Value.DeadKind))
                .Where(s => s.Codes.Count > 0).Take(8).ToList();
            if (seats.Count == 0) return;
            var to = cr.Seats.Select(s => s.Home).Where(h => h is { Length: > 0 } && h != SelfHome && h != FedSelfId && h != except).Distinct().ToList();
            foreach (var h in to) _issueOut.Add(new IssueNotice(h!, roomId, seats));
            return;
        }
        if (string.IsNullOrEmpty(cr.Host) || cr.Host == except) return;
        var own = cr.Seats.Where(s => s.Human && s.PilotKey is not null && IsOwnHome(s)).Select(s => s.PilotKey!).ToHashSet(StringComparer.Ordinal);
        var mine = ri.Seats.Where(kv => own.Contains(kv.Key))
            .Select(kv => new SeatIssueWire(kv.Key, InOrder(kv.Value.Codes.Where(IsPortIssue)), null))
            .Where(s => s.Codes.Count > 0).Take(8).ToList();
        if (mine.Count > 0) _issueOut.Add(new IssueNotice(cr.Host!, roomId, mine));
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
    /// already forgot is still known through the cards it had in it). A router word is taken only from the room's host or from the server
    /// the seat belongs to (it alone knows that router); it is only ever a code word.</summary>
    public bool ApplyPeerIssues(string from, int fromBlock, uint roomId, IReadOnlyCollection<SeatIssueWire> seats, double now)
    {
        if (roomId == 0) return false;
        lock (_gate)
        {
            var known = _curRooms.TryGetValue(roomId, out var cr)
                ? cr.Host == from || cr.Seats.Any(s => s.Home == from)
                : _roomOutcome.ContainsKey(roomId) || _lastRoomByAm.ContainsValue(roomId);
            if (!known) return false;
            var changed = false;
            foreach (var s in seats.Take(8))
            {
                if (!Hex16(s.Pk)) continue;
                var seatHome = cr?.Seats.FirstOrDefault(z => z.PilotKey == s.Pk)?.Home;
                var portsOk = cr is null || cr.Host == from || seatHome == from;
                foreach (var c in s.Codes.Take(6))
                    if (KnownIssue(c) && (!IsPortIssue(c) || portsOk)) changed |= NoteSeatIssue(roomId, s.Pk, c, c == IssueDead ? s.DeadKind : null, now);
            }
            if (changed)
            {
                NotePortStatus(roomId, now);
                QueueIssues(roomId, null);   // the host passes new words on to the others; another server tells the host its own router words
                Log?.Invoke($"ROOM-ISSUES room={roomId} from {Short(from)}: seat words noted");
            }
            return true;
        }
    }

    // ---------------------------------------------------------------- reading

    /// <summary>Call under _gate: the words of one seat of a room, the same for every player of the room (router words included, so
    /// nobody has to guess who has the bad network setup). A room with a battle report is not a failed room: no words.</summary>
    private (IReadOnlyList<string>? Codes, string? DeadKind) IssueWordsOf(uint roomId, string? pk)
    {
        if (pk is null || !_roomIssues.TryGetValue(roomId, out var ri) || !ri.Seats.TryGetValue(pk, out var si)) return (null, null);
        if (_roomOutcome.TryGetValue(roomId, out var o) && o.Reason == "played") return (null, null);
        var list = InOrder(si.Codes).Take(4).ToList();
        return list.Count == 0 ? (null, null) : (list, list.Contains(IssueDead) ? si.DeadKind : null);
    }

    /// <summary>Call under _gate: the words of one seat of the asking card's current room.</summary>
    private (IReadOnlyList<string>? Codes, string? DeadKind) IssueWordsForSeat(CurRoom cr, CurSeat s) =>
        s.Human ? IssueWordsOf(cr.RoomId, s.PilotKey) : (null, null);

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
                var (codes, dk) = IssueWordsOf(roomId, pk);
                if (codes != null) seats.Add(new LastRoomSeatView(pk, pk == own, codes, dk));
            }
            return seats.Count == 0 ? null : new LastRoomView(roomId, seats);
        }
    }
}
