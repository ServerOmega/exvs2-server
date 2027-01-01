using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Federation;

/// <summary>
/// [2026-11-23 room federation] Custom Match rooms across federated servers (docs/ROOM-FEDERATION.md).
///
/// Every room has one home: the server that made it. Its id carries the home's wire block
/// (<see cref="CustomRoomStore.BlockOfRoom"/>), so a cabinet's search (MMS attr2 = room id) on any peer is sent to the
/// home and matched there with the normal cross-server offer / commit (Matchmaker.Federation). This class is the room
/// API side: a card server may talk to any peer's /tag/rooms; a code or id that belongs to another server is forwarded
/// to its home over the existing signed peer channel (POST /fed/v1/rooms). The home stays the only authority for its
/// rooms (members, limit, owner, hours); this registry keeps a copy of its own pilots' memberships so their room list and
/// LM pick work. Federation off (or SharedRooms off): exactly the single-server store.
/// </summary>
public sealed class FedRooms : ICustomRoomClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly CustomRoomStore _store;
    private readonly FederationNode? _node;
    private readonly bool _on;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<(uint Pilot, uint Room), (DateTime At, CustomRoom? Room)> _selCache = new();
    /// <summary>How long a remote pick's room is reused before asking its home again (PreLoadCard runs every credit).</summary>
    public TimeSpan SelectedCacheFor { get; set; } = TimeSpan.FromSeconds(20);

    private void PruneSelCache()
    {
        var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(10);
        foreach (var kv in _selCache)
            if (kv.Value.At < cutoff) _selCache.TryRemove(kv.Key, out _);
        if (_selCache.Count > 4096)
            foreach (var k in _selCache.OrderBy(kv => kv.Value.At).Take(_selCache.Count - 2048).Select(kv => kv.Key).ToList())
                _selCache.TryRemove(k, out _);
    }

    public FedRooms(CustomRoomStore store, FederationNode? node, bool enabled, Action<string>? log = null)
    {
        _store = store;
        _node = node;
        _on = enabled && node != null;
        _log = log;
        if (_on)
        {
            node!.RoomsHandler = OnPeer;
            _store.HomeInfo = () => (node.SelfId, node.SelfName);
        }
    }

    public bool Federated => _on;

    // ===================== card-server side (ICustomRoomClient) =====================

    public Task<CustomRoomResult> CreateAsync(uint ownerPilotId, string ownerName, CustomRoomOptions options, CancellationToken ct = default) =>
        Task.FromResult(_store.Create(ownerPilotId, ownerName, options));   // a room's home is the server it is made on

    public async Task<CustomRoomResult> JoinAsync(string code, uint pilotId, string? name = null, CancellationToken ct = default)
    {
        if (!_on || pilotId == 0 || _store.Get(code) != null) return _store.Join(code, pilotId, name);
        if (_store.RemoteByCode(pilotId, code) is { } had)
        {
            // already a member through us: refresh from the home (also updates the name there)
            var r0 = await CallResult(had.Home, new JsonObject { ["op"] = "join", ["code"] = had.Code, ["pilot"] = pilotId, ["name"] = name ?? "" }, ct);
            if (r0.Ok && r0.Room != null) _store.AddRemote(pilotId, had.Home, r0.Room);
            return r0;
        }
        var (home, _, why) = await FindAsync(code, ct);
        if (home == null) return why != null ? Unreachable(why) : _store.Join(code, pilotId, name);
        var r = await CallResult(home, new JsonObject { ["op"] = "join", ["code"] = CustomRoomStore.Normalize(code), ["pilot"] = pilotId, ["name"] = name ?? "" }, ct);
        if (r.Ok && r.Room != null)
        {
            _store.AddRemote(pilotId, home, r.Room);
            _log?.Invoke($"ROOM-FED join id={r.Room.RoomId} code={CustomRoomStore.MaskCode(code)} pilot={pilotId} home={_node!.NameOf(home)}");
        }
        return r;
    }

    /// <summary>[2026-12-08 presence] Join a PUBLIC room by id (a player list's join link): here when it is ours, else on its home
    /// (by the id's block) over the signed peer channel. A private room, or a home that isn't one of our peers, answers NotFound.</summary>
    public async Task<CustomRoomResult> JoinPublicAsync(long roomId, uint pilotId, string? name = null, CancellationToken ct = default)
    {
        if (pilotId == 0 || roomId <= 0 || roomId > int.MaxValue) return new(CustomRoomStatus.Invalid, null, "Room and pilot are required.");
        var block = CustomRoomStore.BlockOfRoom(roomId);
        if (!_on || block == 0 || block == OwnBlock) return _store.JoinPublic(roomId, pilotId, name);
        var peer = _node!.PeerByBlock(block);
        if (peer is null) return new(CustomRoomStatus.NotFound, null, "That room is on a server this one isn't linked with.");
        var r = await CallResult(peer.ServerId, new JsonObject { ["op"] = "join-public", ["room"] = roomId, ["pilot"] = pilotId, ["name"] = name ?? "" }, ct);
        if (r.Ok && r.Room != null)
        {
            _store.AddRemote(pilotId, peer.ServerId, r.Room);
            _log?.Invoke($"ROOM-FED join-public id={r.Room.RoomId} pilot={pilotId} home={_node.NameOf(peer.ServerId)}");
        }
        return r;
    }

    public async Task<CustomRoomResult> LeaveAsync(string code, uint pilotId, CancellationToken ct = default)
    {
        if (!_on || _store.Get(code) != null) return _store.Leave(code, pilotId);
        if (_store.RemoteByCode(pilotId, code) is not { } x) return _store.Leave(code, pilotId);
        var r = await CallResult(x.Home, new JsonObject { ["op"] = "leave", ["code"] = x.Code, ["pilot"] = pilotId }, ct);
        if (r.Status is CustomRoomStatus.Ok or CustomRoomStatus.NotFound or CustomRoomStatus.NotMember)
        {
            _store.RemoveRemote(pilotId, x.RoomId);
            _selCache.TryRemove((pilotId, x.RoomId), out _);
            if (r.Status != CustomRoomStatus.Ok) return new(CustomRoomStatus.Ok, x.Copy);   // gone there already: done here too
        }
        return r;
    }

    public async Task<CustomRoomResult> CloseAsync(string code, uint ownerPilotId, CancellationToken ct = default)
    {
        if (!_on || _store.Get(code) != null) return _store.Close(code, ownerPilotId);
        if (_store.RemoteByCode(ownerPilotId, code) is not { } x) return _store.Close(code, ownerPilotId);
        var r = await CallResult(x.Home, new JsonObject { ["op"] = "close", ["code"] = x.Code, ["pilot"] = ownerPilotId }, ct);
        if (r.Status is CustomRoomStatus.Ok or CustomRoomStatus.NotFound) { _store.RemoveRemote(ownerPilotId, x.RoomId); _selCache.TryRemove((ownerPilotId, x.RoomId), out _); }
        return r;
    }

    public async Task<CustomRoom?> GetAsync(string code, CancellationToken ct = default) => (await LookupAsync(code, ct)).Room;

    /// <summary>Room summary by code; when it isn't found and a peer that may hold it did not answer, says so.</summary>
    public async Task<(CustomRoom? Room, string? Unreachable)> LookupAsync(string code, CancellationToken ct = default)
    {
        var local = CustomRoomStore.Summary(_store.Get(code));
        if (local != null || !_on) return (local, null);
        var (_, room, down) = await FindAsync(code, ct);
        return (room, room == null ? down : null);
    }

    public async Task<IReadOnlyList<CustomRoom>> RoomsForAsync(uint pilotId, CancellationToken ct = default)
    {
        var list = _store.RoomsFor(pilotId).ToList();
        if (!_on) return list;
        var remote = _store.RemoteFor(pilotId);
        foreach (var g in remote.GroupBy(x => x.Home))
        {
            var (ok, body, _) = await Call(g.Key, new JsonObject { ["op"] = "pilot", ["pilot"] = pilotId }, ct);
            if (ok && body?["rooms"] is JsonArray arr)
            {
                var fresh = arr.Select(n => Parse<CustomRoom>(n)).Where(r => r != null).Select(r => r!).ToList();
                _store.ReplaceRemote(pilotId, g.Key, fresh);
                list.AddRange(fresh.Where(r => g.Any(x => x.RoomId == r.RoomId)).Select(r => Stamp(r, g.Key)));
            }
            else
            {
                // home down: show the last copy (still before its closing time), marked with its home
                list.AddRange(g.Where(x => x.Copy != null).Select(x => Stamp(x.Copy!, g.Key)));
            }
        }
        return list.OrderBy(r => r.CreatedUtc).ToList();
    }

    public async Task<CustomRoomResult> RegisterAsync(uint pilotId, uint roomId, CancellationToken ct = default)
    {
        var block = CustomRoomStore.BlockOfRoom(roomId);
        if (!_on || block == 0 || block == OwnBlock) return _store.Register(pilotId, roomId);
        var peer = _node!.PeerByBlock(block);
        if (peer is null) return _store.Register(pilotId, roomId);   // not a peer's room: NotFound here, as before
        var r = await CallResult(peer.ServerId, new JsonObject { ["op"] = "register", ["pilot"] = pilotId, ["room"] = roomId }, ct);
        if (r.Ok && r.Room != null)
        {
            _store.AddRemote(pilotId, peer.ServerId, r.Room);
            _store.SelectRemote(pilotId, roomId);
            _selCache[(pilotId, roomId)] = (DateTime.UtcNow, Stamp(r.Room, peer.ServerId));
            PruneSelCache();
        }
        else if (r.Status is CustomRoomStatus.NotFound or CustomRoomStatus.NotMember) _store.RemoveRemote(pilotId, roomId);
        return r;
    }

    public async Task<CustomRoom?> SelectedForAsync(uint pilotId, CancellationToken ct = default)
    {
        var local = _store.SelectedFor(pilotId);
        if (local != null || !_on) return local;
        if (_store.SelectedId(pilotId) is not uint id) return null;
        var block = CustomRoomStore.BlockOfRoom(id);
        if (block == 0 || block == OwnBlock) return null;
        var x = _store.RemoteById(pilotId, id);
        var home = x?.Home ?? _node!.PeerByBlock(block)?.ServerId;
        if (home == null) return null;
        var now = _store.UtcNow();
        if (_selCache.TryGetValue((pilotId, id), out var c) && DateTime.UtcNow - c.At < SelectedCacheFor)
            return c.Room != null && c.Room.IsOpenAt(now) ? CustomRoomStore.Copy(c.Room) : null;
        var (ok, body, _) = await Call(home, new JsonObject { ["op"] = "get", ["pilot"] = pilotId, ["room"] = id }, ct);
        if (ok)
        {
            var room = Parse<CustomRoom>(body?["room"]);
            if (room == null && (int?)body?["status"] is int st && (CustomRoomStatus)st is CustomRoomStatus.NotFound or CustomRoomStatus.NotMember)
            {
                _store.RemoveRemote(pilotId, id);   // closed, expired or left: no pick any more
                _selCache.TryRemove((pilotId, id), out _);
                return null;
            }
            var stamped = room == null ? null : Stamp(room, home);
            _selCache[(pilotId, id)] = (DateTime.UtcNow, stamped);
            PruneSelCache();
            return stamped != null && stamped.IsOpenAt(now) ? CustomRoomStore.Copy(stamped) : null;
        }
        // home unreachable: keep the pick (the cabinet's search then stays on its own server until the home is back)
        return x?.Copy is { } copy && copy.IsOpenAt(now) ? Stamp(copy, home) : null;
    }

    // ===================== peer side: POST /fed/v1/rooms (signed; configured peers only) =====================

    private uint OwnBlock => (uint)Math.Max(0, _node?.WireBlock ?? 0) & 0xFFFu;

    /// <summary>A peer acts for one of ITS card servers' pilots in one of OUR rooms. Like search tickets, a peer may not
    /// speak for this server's own cards or another peer's (impersonation).</summary>
    private string? PilotRefused(FedPeer p, uint pilot)
    {
        if (pilot == 0) return "pilot required";
        var block = pilot / (uint)PilotId.Block;
        if (block == 0) return null;
        var peerBlock = (uint)Math.Max(0, p.Descriptor?.WireBlock ?? 0);
        if (block == peerBlock) return null;
        if (block == (uint)Math.Max(0, _node!.WireBlock)) return "pilot of this server";
        if (_node.Peers.Any(o => o.ServerId != p.ServerId && o.Descriptor is { WireBlock: > 0 } d && (uint)d.WireBlock == block)) return "pilot of another peer";
        return null;
    }

    private JsonObject OnPeer(FedPeer p, JsonObject o)
    {
        var op = (string?)o["op"] ?? "";
        uint U(string k) { try { return (uint?)o[k] ?? 0; } catch (Exception) { return 0; } }
        var pilot = U("pilot");
        var code = CustomRoomStore.Normalize((string?)o["code"]);
        if (op != "find" && PilotRefused(p, pilot) is { } why)
        {
            _log?.Invoke($"ROOM-FED {op} from {p.Name} refused: {why}");
            return new JsonObject { ["error"] = "pilot refused: " + why };
        }
        CustomRoom? Ours(CustomRoom? r) => r != null && CustomRoomStore.BlockOfRoom(r.RoomId) == OwnBlock && OwnBlock != 0 ? r : null;
        switch (op)
        {
            case "find":
                return Ours(_store.Get(code)) is { } f ? new JsonObject { ["room"] = ToNode(CustomRoomStore.Summary(f)) } : new JsonObject { ["status"] = (int)CustomRoomStatus.NotFound };
            case "join":
                if (Ours(_store.Get(code)) == null) return Result(new(CustomRoomStatus.NotFound));
                {
                    var r = _store.Join(code, pilot, (string?)o["name"]);
                    if (r.Ok) _log?.Invoke($"ROOM-FED {p.Name} pilot={pilot} joined id={r.Room!.RoomId} (members={r.Room.Members.Count}/{r.Room.MemberLimit})");
                    return Result(r);
                }
            case "join-public":
            {
                var id = U("room");
                if (Ours(_store.GetById(id)) is not { TagType: 4 }) return Result(new(CustomRoomStatus.NotFound));
                var r = _store.JoinPublic(id, pilot, (string?)o["name"]);
                if (r.Ok) _log?.Invoke($"ROOM-FED {p.Name} pilot={pilot} joined public id={id} (members={r.Room!.Members.Count}/{r.Room.MemberLimit})");
                return Result(r);
            }
            case "leave":
                return Ours(_store.Get(code)) == null ? Result(new(CustomRoomStatus.NotFound)) : Result(_store.Leave(code, pilot));
            case "close":
                return Ours(_store.Get(code)) == null ? Result(new(CustomRoomStatus.NotFound)) : Result(_store.Close(code, pilot));
            case "register":
            {
                var id = U("room");
                if (Ours(_store.GetById(id)) is not { } room) return Result(new(CustomRoomStatus.NotFound));
                return room.Members.Contains(pilot) ? Result(new(CustomRoomStatus.Ok, room)) : Result(new(CustomRoomStatus.NotMember));
            }
            case "get":
            {
                var id = U("room");
                if (Ours(_store.GetById(id)) is not { } room) return new JsonObject { ["status"] = (int)CustomRoomStatus.NotFound };
                return room.Members.Contains(pilot) ? new JsonObject { ["room"] = ToNode(room) } : new JsonObject { ["status"] = (int)CustomRoomStatus.NotMember };
            }
            case "pilot":
                return new JsonObject { ["rooms"] = new JsonArray(_store.RoomsFor(pilot).Where(r => Ours(r) != null).Select(r => ToNode(r)).ToArray()) };
            default:
                return new JsonObject { ["error"] = "unknown op" };
        }
    }

    // ===================== helpers =====================

    /// <summary>Ask every reachable peer whether this code is one of its rooms. (home, summary, null) when found;
    /// (null, null, reason) when not found but some peer did not answer, so the caller can say so instead of NotFound.</summary>
    private async Task<(string? Home, CustomRoom? Room, string? Unreachable)> FindAsync(string code, CancellationToken ct)
    {
        var norm = CustomRoomStore.Normalize(code);
        if (norm.Length == 0) return (null, null, null);
        var peers = _node!.Peers.Where(p => p.Enabled && p.Compatible && p.Descriptor != null).ToList();
        var answers = await Task.WhenAll(peers.Select(async p =>
        {
            var (ok, body, err) = await _node.CallPeerAsync(p.ServerId, "/rooms", new JsonObject { ["op"] = "find", ["code"] = norm }, ct);
            var room = ok ? Parse<CustomRoom>(body?["room"]) : null;
            // an older peer answers "not found" for the whole path, a peer with rooms off "rooms off": both = not there
            var down = !ok && body?["error"] is null;
            return (p, room, down, err);
        }));
        var hit = answers.FirstOrDefault(a => a.room != null);
        if (hit.room != null) return (hit.p.ServerId, Stamp(hit.room, hit.p.ServerId), null);
        var downs = answers.Where(a => a.down).Select(a => _node.NameOf(a.p.ServerId)).ToList();
        return (null, null, downs.Count == 0 ? null : $"No open room with that code here, and {string.Join(", ", downs)} did not answer (the room may be there). Try again in a minute.");
    }

    private async Task<(bool Ok, JsonNode? Body, string? Error)> Call(string peer, JsonObject body, CancellationToken ct)
    {
        try { return await _node!.CallPeerAsync(peer, "/rooms", body, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (false, null, "timeout"); }
    }

    private async Task<CustomRoomResult> CallResult(string peer, JsonObject body, CancellationToken ct)
    {
        var (ok, node, err) = await Call(peer, body, ct);
        if (!ok)
        {
            var e = (string?)node?["error"];
            if (e != null && e.StartsWith("pilot refused", StringComparison.Ordinal)) return new(CustomRoomStatus.NotAllowed, null, "That room's server refused this card.");
            return Unreachable($"The room's home server ({_node!.NameOf(peer)}) did not answer. Try again in a minute.");
        }
        var r = Parse<CustomRoomResult>(node);
        if (r == null) return Unreachable($"The room's home server ({_node!.NameOf(peer)}) sent an answer this server can't read.");
        return r.Room == null ? r : r with { Room = Stamp(r.Room, peer) };
    }

    private static CustomRoomResult Unreachable(string why) => new(CustomRoomStatus.HomeUnreachable, null, why);

    private CustomRoom Stamp(CustomRoom r, string home)
    {
        var c = CustomRoomStore.Copy(r);
        c.HomeServerId = home;
        c.HomeServer = _node!.NameOf(home);
        return c;
    }

    private static JsonObject Result(CustomRoomResult r)
    {
        var o = new JsonObject { ["status"] = (int)r.Status };
        if (r.Room != null) o["room"] = ToNode(r.Room);
        if (r.Error != null) o["message"] = r.Error;
        return o;
    }

    private static JsonNode? ToNode(CustomRoom? r) => r == null ? null : JsonSerializer.SerializeToNode(r, Json);

    private static T? Parse<T>(JsonNode? n) where T : class
    {
        if (n is not JsonObject) return null;
        try
        {
            if (typeof(T) == typeof(CustomRoomResult))
            {
                var st = (int?)n["status"] ?? (int)CustomRoomStatus.Invalid;
                var room = n["room"] is JsonObject ro ? ro.Deserialize<CustomRoom>(Json) : null;
                return new CustomRoomResult(Enum.IsDefined(typeof(CustomRoomStatus), st) ? (CustomRoomStatus)st : CustomRoomStatus.Invalid, room, (string?)n["message"]) as T;
            }
            return n.Deserialize<T>(Json);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { return null; }
    }
}
