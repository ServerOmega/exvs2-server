using System.Security.Cryptography;
using System.Text.Json.Serialization;
using nue.protocol.mms;
using ServerInfinite.RelayFallback;

namespace ServerInfinite.Matchmaking;

public sealed record PairTransportView(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("leaseId")] string LeaseId,
    [property: JsonPropertyName("roomId")] uint RoomId,
    [property: JsonPropertyName("selfSk")] string SelfSk,
    [property: JsonPropertyName("selfPk")] string SelfPk,
    [property: JsonPropertyName("partnerPk")] string PartnerPk,
    [property: JsonPropertyName("expiresAtUnixMs")] long ExpiresAtUnixMs,
    [property: JsonPropertyName("relay")] PairTransportRelayView Relay);

public sealed record PairTransportRelayView(
    [property: JsonPropertyName("roomId")] uint RoomId,
    [property: JsonPropertyName("sk")] string Sk,
    [property: JsonPropertyName("grant")] string Grant);

public sealed partial class Matchmaker
{
    /// <summary>Opt-in only after deploying the Client lease consumer and hook send/receive expiry enforcement.</summary>
    public bool PairTransportEnabled { get; set; }
    internal Func<long> PairTransportUnixNow { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private sealed record PairTransportSeat(uint Pilot, uint Node, string Serial, string Source, string Sk, string Pk, string Grant);
    private sealed record PairTransportLease(string Id, uint Room, RelayHub Hub, double Until, long UntilUnix,
        PairTransportSeat[] Seats);

    private const int PairTransportMax = 2048;
    private readonly Dictionary<Unit, PairTransportLease> _pairTransports = new();
    private readonly HashSet<uint> _pairTransportInvalidRooms = new();

    private bool PairTransportAvailable => PairTransportEnabled && Relay is { } hub && (hub.PunchEnabled || hub.Ipv6Signal);

    private static bool PairTransportSameSeat(Unit unit, PairTransportSeat seat) =>
        unit.Clients.Select((c, i) => (Client: c, Pilot: unit.Players[i].BanapassportAmId)).Any(x =>
            Unit.IsHuman(x.Client) && x.Pilot == seat.Pilot && x.Client.NodeId == seat.Node &&
            x.Client.PcbSerial == seat.Serial && NetDiag.Norm(x.Client.GlobalIpaddress) == seat.Source);

    private bool PairTransportCardsIn(IEnumerable<uint> pilots, double now)
    {
        if (CardIn is null) return false;
        try { return pilots.All(p => CardIn(p, now) == true); }
        catch (Exception ex)
        {
            Warn?.Invoke($"PAIR-TRANSPORT card presence lookup failed: {ex.GetType().Name}");
            return false;
        }
    }

    // Capture before CurEndForSearch removes the room view; retain only after the accepted entry is queued.
    private PairTransportLease? PairTransportCapture(Unit unit, double now)
    {
        if (!PairTransportAvailable || !IsLoneDuo(unit) || _pairTransports.Count >= PairTransportMax) return null;
        var pilots = unit.Players.Select(p => p.BanapassportAmId).ToArray();
        if (pilots.Length != 2 || pilots.Any(p => p == 0) || pilots.Distinct().Count() != 2 ||
            !_curByAm.TryGetValue(pilots[0], out var room) || !_curByAm.TryGetValue(pilots[1], out var other) ||
            room != other || !_curRooms.TryGetValue(room, out var current) || current.Cross ||
            current.EndReason != null || _pairTransportInvalidRooms.Contains(room) ||
            !Worlds.TryGetValue(current.World, out var world) || world.Policy != Policy.Pair ||
            current.Seats.Count != 2 ||
            current.Seats.Any(s => !s.Human || s.Foreign || s.Dropped) ||
            current.Seats.Select(s => s.Group).Distinct().Count() != 1 ||
            !_rooms.TryGetValue(room, out var track) || track.Released || track.DeadNoted || track.Ended.Count != 0 ||
            _endedRooms.Contains(room) || !current.Seats.All(s => track.Fetched.ContainsKey(s.NodeId)) ||
            !PairTransportCardsIn(pilots, now)) return null;

        var hub = Relay!;
        var seats = new List<PairTransportSeat>();
        foreach (var s in current.Seats)
        {
            if (s.AmId == 0 || s.NodeId == 0 || string.IsNullOrEmpty(s.Serial) ||
                hub.GrantText(room, s.NodeId, now) is not { } grant) return null;
            var client = unit.Clients.FirstOrDefault(c => c.NodeId == s.NodeId);
            if (client == null || !System.Net.IPAddress.TryParse(NetDiag.Norm(client.GlobalIpaddress), out var address) ||
                System.Net.IPAddress.IsLoopback(address)) return null;
            // Room clients are the original cabinet snapshot; never authorize a new source/serial on the old key.
            if (!track.Humans.Any(c => c.NodeId == s.NodeId && NetDiag.SameCabinet(c, client))) return null;
            var seat = new PairTransportSeat(s.AmId, s.NodeId, s.Serial, NetDiag.Norm(client.GlobalIpaddress),
                SeatSerialKey(room, s.Serial), SeatPilotKey(room, s.AmId), grant);
            if (!PairTransportSameSeat(unit, seat)) return null;
            seats.Add(seat);
        }
        return new PairTransportLease(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
            room, hub, now + 120, PairTransportUnixNow() + 120, seats.ToArray());
    }

    private void PairTransportValidateEntry(Unit incoming)
    {
        foreach (var (unit, lease) in _pairTransports.ToArray())
            if (lease.Seats.Any(s => incoming.NodeIds.Contains(s.Node) ||
                    incoming.Players.Any(p => p.BanapassportAmId == s.Pilot)) &&
                (!IsLoneDuo(incoming) || !lease.Seats.All(s => PairTransportSameSeat(incoming, s))))
                _pairTransports.Remove(unit);
    }

    private void PairTransportRegistration(IReadOnlyList<uint> ids, string? sourceIp)
    {
        var source = NetDiag.Norm(sourceIp);
        foreach (var room in _curRooms.Values)
            if (room.Seats.Any(s => ids.Contains(s.NodeId)) ||
                !string.IsNullOrEmpty(source) && _rooms.TryGetValue(room.RoomId, out var track) &&
                track.Humans.Any(c => NetDiag.Norm(c.GlobalIpaddress) == source))
                _pairTransportInvalidRooms.Add(room.RoomId);
        foreach (var (unit, lease) in _pairTransports.ToArray())
            // IssueNodeId has no cabinet serial: fail closed for leases sharing its source, never infer a new epoch.
            if (lease.Seats.Any(s => ids.Contains(s.Node) || (!string.IsNullOrEmpty(source) && s.Source == source)))
                _pairTransports.Remove(unit);
    }

    private void PairTransportRevokeRoom(uint room)
    {
        foreach (var (unit, lease) in _pairTransports.ToArray())
            if (lease.Room == room) _pairTransports.Remove(unit);
    }

    private void PairTransportPrune(double now)
    {
        _pairTransportInvalidRooms.RemoveWhere(room => !_curRooms.ContainsKey(room));
        foreach (var unit in _pairTransports.Keys.ToArray())
            if (!PairTransportAvailable || unit.Room != null || !_queue.Contains(unit) ||
                now >= _pairTransports[unit].Until || now - unit.Created >= unit.Timeout ||
                now - unit.LastSeen > StaleAfter ||
                unit.SeenByNode.Values.Any(seen => now - seen > StaleAfter))
                _pairTransports.Remove(unit);
    }

    /// <summary>Fresh authorization for the original pair transport, not a live room or a new relay session.</summary>
    public PairTransportView? PairTransportFor(uint pilotId, double now)
    {
        lock (_gate)
        {
            PairTransportPrune(now);
            var matches = _pairTransports.Where(kv => kv.Value.Seats.Any(s => s.Pilot == pilotId)).ToArray();
            if (matches.Length != 1) return null;
            var (unit, lease) = matches[0];
            if (_curByAm.ContainsKey(pilotId) || !ReferenceEquals(Relay, lease.Hub) || !IsLoneDuo(unit) ||
                !lease.Seats.All(s => PairTransportSameSeat(unit, s) &&
                    _byNode.TryGetValue(s.Node, out var active) && ReferenceEquals(active, unit)) ||
                NetcodeGateOf(unit) != NetcodeRefusal.None ||
                !PairTransportCardsIn(lease.Seats.Select(s => s.Pilot), now))
            {
                _pairTransports.Remove(unit);
                return null;
            }
            var unix = PairTransportUnixNow();
            var expires = Math.Min(unix + 10, Math.Min(lease.UntilUnix, unix + (long)Math.Floor(lease.Until - now)));
            var self = lease.Seats.Single(s => s.Pilot == pilotId);
            var partner = lease.Seats.Single(s => s.Pilot != pilotId);
            var grant = lease.Hub.GrantText(lease.Room, self.Node, now, expires);
            if (grant == null || TransportIdentity(grant) != TransportIdentity(self.Grant))
            {
                _pairTransports.Remove(unit);
                return null;
            }
            // The hub may narrow further to its original authorization's hard expiry.
            var expiryLine = grant.Split('\n').Single(l => l.StartsWith("expires=", StringComparison.Ordinal));
            expires = long.Parse(expiryLine.AsSpan(8), System.Globalization.CultureInfo.InvariantCulture);
            return new PairTransportView(1, "queued", lease.Id, lease.Room, self.Sk, self.Pk, partner.Pk,
                expires * 1000, new PairTransportRelayView(lease.Room, self.Sk, grant));
        }
    }

    private static string TransportIdentity(string grant) =>
        string.Join('\n', grant.Split('\n').Where(l => !l.StartsWith("expires=", StringComparison.Ordinal)));
}
