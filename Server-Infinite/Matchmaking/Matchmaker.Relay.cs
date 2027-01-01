using System.Text.Json.Nodes;
using nue.protocol.mms;
using ServerInfinite.RelayFallback;

namespace ServerInfinite.Matchmaking;

/// <summary>A relay grant for one card's seat: the room, the seat's per-room serial key (the Client finds the cab folder
/// with it) and the grant text the Client writes for that cab's hook.</summary>
public sealed record RelayGrant(uint RoomId, string Sk, string Grant);

/// <summary>
/// [2026-12-09 relay fallback] Rooms get a relay session (docs/RELAY-FALLBACK.md). Local rooms: when the room forms here.
/// Cross-server rooms: the host makes it at commit time when every home of the room supports the relay (fed-relay-v1),
/// and sends each home its own seats' part; otherwise the room has no relay and plays direct, as before.
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>Null = relay off (no grants, the descriptor doesn't advertise it).</summary>
    public RelayHub? Relay
    {
        get => _relay;
        set
        {
            _relay = value;
            if (value != null) value.DeadSeats = rep => ReportDeadSeats(rep, RelayClock());   // [2026-12-09 fast room fail]
        }
    }
    private RelayHub? _relay;

    /// <summary>The human seats of a room in room order; slot = index among the room's clients.</summary>
    public static List<RelayMember> RelayMembers(IReadOnlyList<RoomClient> clients)
    {
        var list = new List<RelayMember>();
        for (var i = 0; i < clients.Count && i < RelayWire.MaxSlots; i++)
        {
            var c = clients[i].Client;
            if (!Unit.IsHuman(c)) continue;
            var unreachable = RelayHub.IsUnreachable(c.GlobalIpaddress, c.GlobalPort);
            var hard = c.NatMappingType == NatMappingType.NmAddressAndPortDependent;
            list.Add(new RelayMember(i, c.NodeId, NetDiag.Norm(c.GlobalIpaddress), c.GlobalPort, NetDiag.Norm(c.LocalIpaddress), c.LocalPort, hard, unreachable));
        }
        return list;
    }

    /// <summary>Call under _gate (RememberRoom). Local rooms only; a cross-server room's session comes with the commit.</summary>
    private void RelayNoteRoom(Room room)
    {
        if (Relay is not { CanHost: true } hub || room.FedOffer != null) return;
        try
        {
            hub.EnsureHosted(room.RoomId, RelayMembers(room.Clients), room.At);
            hub.SetSideChannel(room.RoomId, RoomMayUseSideChannel(room));
        }
        catch (Exception) { }
    }

    /// <summary>sidekey= only when the operator turned it on, and, if hook keys are listed, every human seat reported one of them.</summary>
    private bool RoomMayUseSideChannel(Room room, IEnumerable<Unit>? units = null)
    {
        if (Relay is not { SideChannelKey: true } hub) return false;
        if (hub.SideChannelKeyHookKeys.Count == 0) return true;
        foreach (var rc in room.Clients)
        {
            if (!Unit.IsHuman(rc.Client)) continue;
            var key = HookKeyForSeat(room, rc.Client, units);
            if (key.Length == 0 || !hub.SideChannelKeyHookKeys.Contains(key)) return false;
        }
        return true;
    }

    private string HookKeyForSeat(Room room, Client client, IEnumerable<Unit>? units)
    {
        if (room.IsForeign(client))
        {
            var unit = units?.FirstOrDefault(u => u.Clients.Any(c => c.NodeId == client.NodeId))
                       ?? _byNode.Values.FirstOrDefault(u => u.Remote != null && u.Clients.Any(c => c.NodeId == client.NodeId));
            if (unit?.Remote?.HookKeys is not { } keys) return HookLock.Unknown;
            var ix = unit.Clients.FindIndex(c => c.NodeId == client.NodeId);
            return ix >= 0 && ix < keys.Length ? HookLock.Normalize(keys[ix]) : HookLock.Unknown;
        }
        uint am = 0;
        if (_rooms.TryGetValue(room.RoomId, out var tr)) tr.AmByNode.TryGetValue(client.NodeId, out am);
        if (am == 0 && _byNode.TryGetValue(client.NodeId, out var owner))
        {
            var ix = owner.Clients.FindIndex(c => c.NodeId == client.NodeId);
            if (ix >= 0 && ix < owner.Players.Count) am = owner.Players[ix].BanapassportAmId;
        }
        return am == 0 ? HookLock.Unknown : LookupLocal(am).Hook;
    }

    /// <summary>
    /// Host side of a cross-server room, just before the commit: the relay part for each home (server id -> JSON), or
    /// null when this room has no relay (relay off here, or a home that doesn't support it).
    /// </summary>
    public Dictionary<string, JsonObject>? RelayForCommit(CrossProposal pr, Func<string, bool> homeSupportsRelay, double now)
    {
        if (Relay is not { CanHost: true } hub || pr.Homes.Count == 0 || !pr.Homes.Keys.All(homeSupportsRelay)) return null;
        var homeOf = new Dictionary<uint, string>();
        foreach (var u in pr.Remote)
            if (u.Remote is { } r)
                foreach (var c in u.Clients) homeOf[c.NodeId] = r.Home;
        if (!hub.EnsureHosted(pr.RoomId, RelayMembers(pr.Clients), now)) return null;
        var foreign = pr.Remote.SelectMany(u => u.Clients).ToHashSet();
        hub.SetSideChannel(pr.RoomId, RoomMayUseSideChannel(new Room { RoomId = pr.RoomId, Clients = pr.Clients, Foreign = foreign }, pr.Remote));
        var parts = new Dictionary<string, JsonObject>();
        foreach (var home in pr.Homes.Keys)
            if (hub.ExportFor(pr.RoomId, node => homeOf.TryGetValue(node, out var h) && h == home) is { } x) parts[home] = x;
        return parts.Count == pr.Homes.Count ? parts : null;
    }

    /// <summary>Home side: the host's relay part for our seats of a cross-server room (ignored when relay is off here).</summary>
    public void RelayAdopt(uint roomId, JsonObject part, double now)
    {
        try { Relay?.Adopt(roomId, part, now); } catch (Exception) { }
    }

    /// <summary>GET /tag/relay/{pilotId}: the relay grant for this card's seat in its current room, or null.</summary>
    public RelayGrant? RelayGrantFor(uint pilotId, double now)
    {
        if (Relay is not { } hub || pilotId == 0) return null;
        uint roomId, node; string serial;
        lock (_gate)
        {
            if (!_curByAm.TryGetValue(pilotId, out roomId) || !_curRooms.TryGetValue(roomId, out var cr)) return null;
            var seat = cr.Seats.FirstOrDefault(s => s.AmId == pilotId && !s.Foreign && s.Human);
            if (seat is null) return null;
            node = seat.NodeId; serial = seat.Serial;
        }
        bool? cardIn = null;
        try { cardIn = CardIn?.Invoke(pilotId, now); } catch (Exception) { }
        if (cardIn == false) return null;
        return hub.GrantText(roomId, node, now) is { } g ? new RelayGrant(roomId, SeatSerialKey(roomId, serial), g) : null;
    }

    /// <summary>
    /// [relay indicator] The seat's slot in the room's relay session (the number the hook's relay state file counts from,
    /// plus one) and whether the seat is using the relay right now, as far as this server can tell. Slot null = no relay
    /// session here; Relayed false when unknown or direct. Never throws.
    /// </summary>
    public (int? Slot, bool Relayed) RelaySeatInfo(uint roomId, uint nodeId, double now)
    {
        try
        {
            if (Relay is not { } hub || roomId == 0) return (null, false);
            return (hub.SlotOf(roomId, nodeId), hub.SeatUsesRelay(roomId, nodeId, now) == true);
        }
        catch (Exception) { return (null, false); }
    }

    /// <summary>Is this seat on the relay according to the cabs' own reports (the seat is a reporting cab, or a peer one of them reaches
    /// through the relay)? Works for rooms whose relay another server hosts, which this server's hub can't see.</summary>
    private static bool RelayReported((HashSet<string> Sks, HashSet<int> Slots) reports, string? sk, int? slot) =>
        (sk is not null && reports.Sks.Contains(sk)) || (slot is int sl && reports.Slots.Contains(sl));

    /// <summary>Call under _gate: is this local card's seat in its current room using the relay right now?</summary>
    private bool UsesRelayNow(uint pilotId, double now)
    {
        if (pilotId == 0 || !_curByAm.TryGetValue(pilotId, out var roomId) || !_curRooms.TryGetValue(roomId, out var cr)) return false;
        var seat = cr.Seats.FirstOrDefault(s => s.AmId == pilotId && !s.Foreign && s.Human);
        if (seat is null) return false;
        var (slot, hub) = RelaySeatInfo(roomId, seat.NodeId, now);
        return hub || RelayReported(RelayReports(roomId, now), seat.Serial.Length > 0 ? SeatSerialKey(roomId, seat.Serial) : null, slot);
    }

    /// <summary>
    /// [bench hook] True when this cab's traffic in this room went through the relay: a short room then says nothing
    /// about the cab's own connection, so the repeat-failure bench doesn't count it.
    /// </summary>
    public Func<uint, uint, bool>? RelayedInRoom { get; set; }

    private bool BenchIgnoresRelayed(uint roomId, uint node)
    {
        try { return RelayedInRoom is { } f ? f(roomId, node) : Relay?.WasRelayed(roomId, node) == true; }
        catch (Exception) { return false; }
    }
}
