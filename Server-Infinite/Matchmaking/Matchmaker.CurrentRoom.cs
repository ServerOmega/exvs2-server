using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using nue.protocol.mms;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-11-20 current room] A player's public profile for the room view (GET /tag/room/{pilotId}): name (null when the
/// player hides from the player list), flair numbers and the relay quality word. Never ids, serials or addresses.
/// </summary>
public sealed record SeatProfile(string? Name, bool Hidden, uint FavMsId, uint ClassId, uint Grade, string Quality)
{
    /// <summary>[2026-11-22 profiles] Opaque profile key when the player shares a profile (null = not sharing / hidden).</summary>
    public string? ProfileKey { get; init; }
    /// <summary>[2026-12-17 friend id] The seat's wire pilot id (its Friend ID); 0 = not known.</summary>
    public uint PilotId { get; init; }
}

/// <summary>[2026-11-20 current room] One seat as a host tells the other homes of a cross-server room (federation commit).</summary>
public sealed record SeatExport(uint NodeId, string Home, string? PilotKey, SeatProfile? Pub, PlayerConn Conn);

/// <summary>[2026-11-20 current room] One seat of <see cref="CurrentRoomView"/>. <c>PilotKey</c> / <c>SerialKey</c> are
/// per-room hashes the asking Client uses to put the game's own post-match numbers (suits by pilot, network report by
/// pcb serial) on the right seat; they are not shown to anyone.</summary>
public sealed record CurrentSeatView(
    [property: JsonPropertyName("side")] uint Side,
    [property: JsonPropertyName("you")] bool You,
    [property: JsonPropertyName("cpu")] bool Cpu,
    [property: JsonPropertyName("home")] string Home,
    [property: JsonPropertyName("server"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Server,
    [property: JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name,
    [property: JsonPropertyName("hidden")] bool Hidden,
    [property: JsonPropertyName("region"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Region,
    [property: JsonPropertyName("bars")] int Bars,
    [property: JsonPropertyName("connection")] string Connection,
    [property: JsonPropertyName("quality")] string Quality,
    [property: JsonPropertyName("favMsId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] uint FavMsId,
    [property: JsonPropertyName("classId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] uint ClassId,
    [property: JsonPropertyName("grade"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] uint Grade,
    [property: JsonPropertyName("pk"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PilotKey,
    [property: JsonPropertyName("sk"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SerialKey,
    [property: JsonPropertyName("pingMs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PingMs = null,
    [property: JsonPropertyName("pingMaxMs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PingMaxMs = null,
    [property: JsonPropertyName("pingSource"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PingSource = null,
    [property: JsonPropertyName("serverRttMs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ServerRttMs = null,
    // [2026-11-22 batch] this seat dropped out of the match (left out when not; older Clients ignore it)
    [property: JsonPropertyName("dropped"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Dropped = false)
{
    /// <summary>[2026-11-22 profiles] Opaque profile key when this player shares a profile (GET /tag/profile/{key}).</summary>
    [JsonPropertyName("profileKey"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileKey { get; init; }

    /// <summary>[2026-11-24 first drop] This seat was the first one named in the earliest drop report the matchmaker
    /// received. Left out when not, so older Clients ignore it.</summary>
    [JsonPropertyName("firstDrop"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FirstDrop { get; init; }

    /// <summary>[relay indicator] This seat's game data goes through the server relay right now (only sent when true, and
    /// only by the server that carries the room's relay; absent = direct or unknown). Older Clients ignore it.</summary>
    [JsonPropertyName("relayed"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Relayed { get; init; }

    /// <summary>[2026-12-17 friend id] The seat's Friend ID (wire pilot id), so the Client's profile viewer can show it and
    /// offer Add friend. Left out when not known, for CPU seats and for hidden players. Older Clients ignore it.</summary>
    [JsonPropertyName("pilotId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public uint PilotId { get; init; }

    /// <summary>[relay indicator] The seat's slot in the room's relay session, 0-based (the hook's relay state names seats
    /// as slot + 1). Lets a Client match its own cab's relay state to seats. Absent when the room has no relay here.</summary>
    [JsonPropertyName("relaySlot"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RelaySlot { get; init; }

    /// <summary>[2026-12-06 room data] The post-match report this player's own Client shared (whitelisted; left out when
    /// none). Lets every other Client of the room show the player's full battle and network numbers.</summary>
    [JsonPropertyName("shared"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.Nodes.JsonObject? Shared { get; init; }

    /// <summary>[2026-12-06 room data] This cab's own live input delay and stalls, from its Client (left out when none).</summary>
    [JsonPropertyName("live"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.Nodes.JsonObject? Live { get; init; }

    /// <summary>[2026-12-11 room issues] Why this seat had trouble: noshow_fetch | noshow_relay | no_relay_support | dead | pair, and,
    /// [2026-12-13] on the asking player's own seat only and only when others could not reach it, port_closed | port_remapped. Left out when none; older Clients ignore it.</summary>
    [JsonPropertyName("issues"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Issues { get; init; }

    /// <summary>[2026-12-11 room issues] With "dead": "silent" (heard, then lost), "unreachable" (nothing came through) or
    /// [2026-12-13] "left" (its hook left the relay).</summary>
    [JsonPropertyName("deadKind"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeadKind { get; init; }

    /// <summary>[2026-12-13 room disconnect v2] With "pair": the per-room key of the other seat this one could not connect with
    /// (neither is blamed). Older Clients ignore it.</summary>
    [JsonPropertyName("pairWith"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PairWith { get; init; }

    /// <summary>[2026-12-13 room ipv6 tag] Whether this player's PC has usable IPv6, as its own Client said (a yes / no flag, never an
    /// address). Left out when not reported, so older Clients ignore it and a seat nobody reported for shows nothing.</summary>
    [JsonPropertyName("ipv6"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Ipv6 { get; init; }

    /// <summary>[2026-12-16 load exit] "quit", "killed" or "closed": this seat's own Client saw its game leave while the match
    /// was loading (POST /tag/room/load-exit). Left out when nobody reported it; never inferred from a lost connection.</summary>
    [JsonPropertyName("loadExit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LoadExit { get; init; }

    /// <summary>[2026-12-20 VPN tag] This player's Client said their game traffic goes through a VPN. Left out when not.</summary>
    [JsonPropertyName("vpn"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Vpn { get; init; }

    /// <summary>[2026-12-16 load exit] How many "quit" and "killed" reports were accepted for this player in the last 6 hours
    /// (one per room), 2-99. Left out below 2. "closed" is not counted.</summary>
    [JsonPropertyName("loadExitCount"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LoadExitCount { get; init; }
}

/// <summary>[2026-11-20 current room] The room a pilot is in right now (from the room being formed until the cab searches
/// again, the room is cancelled before anyone fetched it, the card goes out, or <see cref="Matchmaker.CurrentRoomMaxAge"/>).</summary>
public sealed record CurrentRoomView(
    [property: JsonPropertyName("roomId")] uint RoomId,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("world")] uint World,
    [property: JsonPropertyName("ageSeconds")] double AgeSeconds,
    [property: JsonPropertyName("crossServer")] bool CrossServer,
    [property: JsonPropertyName("hostServer"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HostServer,
    [property: JsonPropertyName("seats")] IReadOnlyList<CurrentSeatView> Seats,
    // [2026-11-22 batch] "drop" once someone dropped out (the match is over for everyone), and how long ago (s)
    [property: JsonPropertyName("ended"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Ended = null,
    [property: JsonPropertyName("endedAgoSeconds"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? EndedAgoSeconds = null,
    // [2026-12-10 room outcome] why the room ended: "played" | "failed" | "noshow" | "drop" (absent = not known / still on). "ended" stays as before.
    [property: JsonPropertyName("endReason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EndReason = null);

public sealed partial class Matchmaker
{
    /// <summary>[current room] The public profile of a local pilot (presence), null = unknown. Set by Program.</summary>
    public Func<uint, double, SeatProfile?>? ProfileOf { get; set; }
    /// <summary>[current room] Display name of a server id (this one or a peer); null = unknown. Set by FederationNode.</summary>
    public Func<string, string?>? ServerName { get; set; }
    /// <summary>[current room] A room is forgotten this long after it formed even if nobody searched again (s).</summary>
    public double CurrentRoomMaxAge { get; set; } = 1200;
    public const int CurrentRoomMax = 2048;
    /// <summary>[2026-11-21 live ping] A reported P2P ping is dropped this long after the last POST /tag/room/ping (s).</summary>
    public double LivePingTtl { get; set; } = 5;

    private sealed class CurSeat
    {
        public uint NodeId, Group, AmId;
        public string Serial = "";
        public bool Human, Foreign;
        /// <summary>Server id of the seat's home; null = unknown (an old host didn't say).</summary>
        public string? Home;
        public string? PilotKey;
        /// <summary>Profile / connection as another server reported them (remote seats only; local seats are read live).</summary>
        public SeatProfile? Pub;
        public PlayerConn? Conn;
        /// <summary>[2026-11-21 live ping] P2P RTT a Client reported (by serial key), and when (Stopwatch seconds).</summary>
        public int? GamePingMs, GamePingMaxMs;
        public double GamePingAt;
        /// <summary>[2026-11-22 batch] Dropped out of the match (cancel after the match, or a Client's failed-battle report).</summary>
        public bool Dropped;
    }

    private sealed class CurRoom
    {
        public uint RoomId, World;
        public string WorldName = "";
        public double At;
        public bool Cross;
        public string? Host;
        public List<CurSeat> Seats = new();
        /// <summary>[2026-11-22 batch] "drop" when someone dropped out; when (Stopwatch seconds).</summary>
        public string? EndReason;
        public double EndedAt;
        /// <summary>[2026-11-24 first drop] Per-room pilot key of the first seat named in the earliest drop report
        /// this matchmaker received (or a peer's firstPk). Null when the first report named more than one seat or none.</summary>
        public string? FirstDropPk;
    }

    private readonly Dictionary<uint, CurRoom> _curRooms = new();
    private readonly Dictionary<uint, uint> _curByAm = new();

    /// <summary>Per-room key of a pilot: the asking Client matches the game's partner / foe pilot ids to seats with it.</summary>
    public static string SeatPilotKey(uint roomId, uint amId) => Hash($"exvs2-seat-v1|p|{roomId}|{amId}");
    /// <summary>Per-room key of a pcb serial: the asking Client matches the game's network report rows to seats with it.</summary>
    public static string SeatSerialKey(uint roomId, string serial) => Hash($"exvs2-seat-v1|s|{roomId}|{serial}");
    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16].ToLowerInvariant();

    private string SelfHome => string.IsNullOrEmpty(FedSelfId) ? "self" : FedSelfId;

    /// <summary>Call under _gate. Creates the room's record (full roster) on first sight.</summary>
    private CurRoom CurRoomFor(Room room, string worldName)
    {
        if (_curRooms.TryGetValue(room.RoomId, out var cr)) return cr;
        cr = new CurRoom
        {
            RoomId = room.RoomId, World = room.World, WorldName = worldName, At = room.At, Cross = room.FedOffer != null,
        };
        foreach (var rc in room.Clients)
            cr.Seats.Add(new CurSeat
            {
                NodeId = rc.Client.NodeId, Group = rc.GroupId, Serial = rc.Client.PcbSerial ?? "", Human = Unit.IsHuman(rc.Client),
                Foreign = room.IsForeign(rc.Client), Home = room.IsForeign(rc.Client) ? null : SelfHome,
            });
        _curRooms[room.RoomId] = cr;
        if (_curRooms.Count > CurrentRoomMax)
            foreach (var k in _curRooms.OrderBy(kv => kv.Value.At).Take(_curRooms.Count - CurrentRoomMax).Select(kv => kv.Key).ToList())
                CurForget(k);
        return cr;
    }

    /// <summary>Call under _gate (from RememberRoom): this server's unit is in the room.</summary>
    private void CurNoteLocal(Unit u, Room room)
    {
        var cr = CurRoomFor(room, u.WorldName);
        for (var i = 0; i < u.Clients.Count && i < u.Players.Count; i++)
        {
            var c = u.Clients[i];
            if (!Unit.IsHuman(c)) continue;
            var seat = cr.Seats.FirstOrDefault(s => s.NodeId == c.NodeId && s.Serial == (c.PcbSerial ?? ""));
            var am = u.Players[i].BanapassportAmId;
            if (seat is null || am == 0) continue;
            seat.AmId = am; seat.Home = SelfHome; seat.Foreign = false;
            seat.PilotKey = SeatPilotKey(room.RoomId, am);
            _curByAm[am] = room.RoomId;
        }
        RememberPartnerHomes(cr);
    }

    /// <summary>Call under _gate (host side): a peer's unit is in the room we host.</summary>
    private void CurNoteRemote(Unit u, Room room, string worldName)
    {
        if (u.Remote is null) return;
        var cr = CurRoomFor(room, worldName);
        cr.Host = SelfHome;
        for (var i = 0; i < u.Clients.Count && i < u.Players.Count; i++)
        {
            var c = u.Clients[i];
            var seat = cr.Seats.FirstOrDefault(s => s.NodeId == c.NodeId && s.Serial == (c.PcbSerial ?? ""));
            if (seat is null) continue;
            seat.Home = u.Remote.Home; seat.Foreign = true;
            var am = u.Players[i].BanapassportAmId;
            if (am != 0) { seat.AmId = am; seat.PilotKey = SeatPilotKey(room.RoomId, am); }
            seat.Pub = i < u.Remote.Pubs.Length ? u.Remote.Pubs[i] : null;
            seat.Conn = i < u.Remote.Conns.Length ? u.Remote.Conns[i] : PlayerConn.Default;
        }
        RememberPartnerHomes(cr);
    }

    /// <summary>Home side: what the host said about every seat of a cross-server room (old hosts send nothing).</summary>
    public void CurSetSeats(uint roomId, string hostId, IReadOnlyList<SeatExport>? seats)
    {
        lock (_gate)
        {
            if (!_curRooms.TryGetValue(roomId, out var cr)) return;
            // a room's host never changes: a peer can't take over a room we (or another peer) host by naming itself
            if (cr.Host is { } known && known != hostId) return;
            cr.Host = hostId;
            foreach (var s in cr.Seats.Where(s => s.Foreign)) s.Home ??= hostId;   // no seat list: at least the host is known
            if (seats is null) return;
            foreach (var x in seats)
            {
                var seat = cr.Seats.FirstOrDefault(s => s.NodeId == x.NodeId);
                if (seat is null || !seat.Foreign) continue;   // our own seats are read live, never overwritten by a peer
                seat.Home = string.IsNullOrEmpty(x.Home) ? hostId : x.Home;
                seat.PilotKey = x.PilotKey is { Length: 16 } pk && pk.All(Uri.IsHexDigit) ? pk : null;
                seat.Pub = x.Pub; seat.Conn = x.Conn;
            }
            RememberPartnerHomes(cr);
        }
    }

    /// <summary>Host side: every seat of a proposal, for the commit sent to the other homes (and the status answer).</summary>
    public List<SeatExport> ProposalSeats(string offerId, double now)
    {
        lock (_gate)
        {
            var list = new List<SeatExport>();
            if (!_proposals.TryGetValue(offerId, out var p)) return list;
            foreach (var u in p.Local.Concat(p.Remote))
                for (var i = 0; i < u.Clients.Count && i < u.Players.Count; i++)
                {
                    var c = u.Clients[i];
                    if (!Unit.IsHuman(c)) continue;
                    var am = u.Players[i].BanapassportAmId;
                    var key = am == 0 ? null : SeatPilotKey(p.RoomId, am);
                    if (u.Remote is { } r)
                        list.Add(new SeatExport(c.NodeId, r.Home, key, i < r.Pubs.Length ? r.Pubs[i] : null, i < r.Conns.Length ? r.Conns[i] : PlayerConn.Default));
                    else
                        list.Add(new SeatExport(c.NodeId, SelfHome, key, LocalProfile(am, now), LocalConn(am, now)));
                }
            return list;
        }
    }

    /// <summary>The public profile of each client of a local unit (ticket export), aligned with its clients.</summary>
    private SeatProfile?[] UnitProfiles(Unit u, double now) =>
        u.Clients.Zip(u.Players).Select(x => Unit.IsHuman(x.First) ? LocalProfile(x.Second.BanapassportAmId, now) : null).ToArray();

    private SeatProfile? LocalProfile(uint am, double now)
    {
        if (am == 0) return null;
        SeatProfile? pub = null;
        if (ProfileOf is not null) try { pub = ProfileOf(am, now); } catch (Exception) { }
        // [2026-11-22 batch] another server's card in a team here: what its own server said (display only)
        return pub ?? PartnerProfile(am, now)?.Pub;
    }

    private PlayerConn LocalConn(uint am, double now)
    {
        if (am == 0) return PlayerConn.Default;
        if (IsPeerCard(am) && !HasLocalProfile(am, now) && PartnerProfile(am, now) is { } pp) return pp.Conn;
        if (ConnectionOf is null) return PlayerConn.Default;
        try { return ConnectionOf(am); } catch (Exception) { return PlayerConn.Default; }
    }

    /// <summary>Call under _gate: the pilots of this unit are searching again, so their last room is over.</summary>
    private void CurEndForSearch(Unit t)
    {
        if (_lastRoomByAm.Count > 8192) _lastRoomByAm.Clear();   // [2026-12-10 room outcome] bounded memory
        foreach (var am in t.AmIds)
            if (_curByAm.TryGetValue(am, out var was)) _lastRoomByAm[am] = was;   // [2026-12-10 room outcome] its reason may come later
        foreach (var am in t.AmIds)
            if (_curByAm.Remove(am, out var room) && _curRooms.TryGetValue(room, out var cr) &&
                !_curByAm.Values.Contains(room))
            {
                if (_retrySnapshots.ContainsKey(room)) _retryEndedViews[room] = cr;
                _curRooms.Remove(cr.RoomId);
            }
    }

    /// <summary>Call under _gate.</summary>
    private void CurForget(uint roomId)
    {
        _curRooms.Remove(roomId);
        foreach (var k in _curByAm.Where(kv => kv.Value == roomId).Select(kv => kv.Key).ToList()) { _lastRoomByAm[k] = roomId; _curByAm.Remove(k); }
    }

    /// <summary>Call under _gate (Sweep).</summary>
    private void CurSweep(double now)
    {
        if (_curRooms.Count == 0) return;
        foreach (var k in _curRooms.Where(kv => now - kv.Value.At > CurrentRoomMaxAge).Select(kv => kv.Key).ToList()) CurForget(k);
    }

    /// <summary>
    /// [2026-11-20 current room] The room this pilot (one of this server's cards) is in right now, or null. Local seats
    /// are read live (presence + probes), remote seats are what their home said when the room formed. Hidden players get
    /// no name, region or flair. A card whose presence lapsed (card out) is not in a room any more.
    /// </summary>
    public CurrentRoomView? CurrentRoomOf(uint pilotId, double now)
    {
        if (pilotId == 0) return null;
        lock (_gate)
        {
            CurSweep(now);
            _curByAm.TryGetValue(pilotId, out var roomId);
            _curRooms.TryGetValue(roomId, out var cr);
            bool? cardIn = null;
            try { cardIn = CardIn?.Invoke(pilotId, now); } catch (Exception) { }
            if (cardIn == false) { _curByAm.Remove(pilotId); _partnerRooms.Remove(pilotId); return null; }
            // [2026-11-22 batch] in a team another server holds: that server's view, if newer than ours
            if (PartnerRoomView(pilotId, cr?.At, now) is { } pv) return pv;
            if (cr is null) return null;
            var seats = new List<CurrentSeatView>();
            var relayReports = RelayReports(cr.RoomId, now);   // [2026-12-09 relay indicator]
            foreach (var s in cr.Seats.OrderBy(s => s.Group).ThenBy(s => cr.Seats.IndexOf(s)))
            {
                if (!s.Human) { seats.Add(new CurrentSeatView(s.Group, false, true, "cpu", null, null, false, null, 0, "unknown", "unknown", 0, 0, 0, null, null)); continue; }
                SeatProfile? pub; PlayerConn conn;
                if (!s.Foreign && s.AmId != 0) { pub = LocalProfile(s.AmId, now); conn = LocalConn(s.AmId, now); }
                else { pub = s.Pub; conn = s.Conn ?? PlayerConn.Default; }
                var hidden = pub?.Hidden == true;
                var home = s.Home == SelfHome ? "self" : s.Home is null ? "unknown" : "peer";
                string? server = null;
                if (s.Home is { } h) try { server = ServerName?.Invoke(h == "self" ? FedSelfId : h); } catch (Exception) { }
                var sk = s.Serial.Length > 0 ? SeatSerialKey(cr.RoomId, s.Serial) : null;
                int? gamePing = s.GamePingMs is int gp && now - s.GamePingAt <= LivePingTtl ? gp : null;
                int? gameMax = gamePing is null ? null : s.GamePingMaxMs;
                // [2026-12-06 room data] a cab-to-cab ping another server's Client measured towards this seat (the worse one wins)
                if (SharedLiveOf(cr.RoomId, sk, now, ping: true) is { } rp && I(rp["rttMs"], 0, 5000) is int rms && (gamePing is null || rms > gamePing))
                { gamePing = rms; gameMax = I(rp["maxRttMs"], 0, 5000); }
                int? serverRtt = hidden ? null : (conn.RttMs is double rr && rr is >= 0 and <= 5000 ? (int)Math.Round(rr) : null);
                var (relaySlot, relayed) = RelaySeatInfo(cr.RoomId, s.NodeId, now);
                relayed |= RelayReported(relayReports, sk, relaySlot);
                var (issues, deadKind, pairWith) = IssueWordsForSeat(cr, s, s.AmId == pilotId && !s.Foreign);   // [2026-12-11 room issues]
                seats.Add(new CurrentSeatView(s.Group, s.AmId == pilotId && !s.Foreign, false, home, server,
                    hidden ? null : TagInviteStore.CleanName(pub?.Name) is { Length: > 0 } n ? n : null, hidden,
                    hidden ? null : conn.Region, Math.Clamp(conn.Bars, 0, 5), ConnectionFilter.Name(conn.Shown),
                    PlayerPresenceStore.NormBadge(pub?.Quality, "stable", "unstable", "unknown"),
                    hidden ? 0 : PresenceFlair.MsId(pub?.FavMsId ?? 0), hidden ? 0 : PresenceFlair.ClassId(pub?.ClassId ?? 0),
                    hidden || PresenceFlair.ClassId(pub?.ClassId ?? 0) == 0 ? 0 : PresenceFlair.Grade(pub?.Grade ?? 0),
                    s.PilotKey, sk, gamePing, gameMax, gamePing is null ? null : "game", serverRtt, s.Dropped)
                {
                    Relayed = relayed, RelaySlot = relaySlot,
                    ProfileKey = hidden ? null : PlayerProfileStore.CleanKey(pub?.ProfileKey), FirstDrop = s.Dropped && s.PilotKey is not null && s.PilotKey == cr.FirstDropPk,
                    Shared = SharedReportOf(cr.RoomId, s.PilotKey), Live = SharedLiveOf(cr.RoomId, sk, now),
                    Issues = issues, DeadKind = deadKind, PairWith = pairWith,
                    Ipv6 = Ipv6Of(cr.RoomId, sk, now),
                    Vpn = !hidden && conn.Vpn,
                    LoadExit = LoadExitOf(cr.RoomId, s.PilotKey, now),
                    LoadExitCount = LoadExitCountOf(cr.RoomId, s.PilotKey, !s.Foreign && s.AmId != 0 ? s.AmId : 0,
                        hidden ? null : PlayerProfileStore.CleanKey(pub?.ProfileKey), now),
                    // [2026-12-17 friend id] this server knows the pilot of its own seats and of peer seats it hosts; a peer seat seen from home carries it in its profile
                    PilotId = hidden ? 0 : s.AmId != 0 ? s.AmId : pub?.PilotId ?? 0,
                });
            }
            string? hostName = null;
            if (cr.Host is { } host) try { hostName = ServerName?.Invoke(host == "self" ? FedSelfId : host); } catch (Exception) { }
            return new CurrentRoomView(cr.RoomId, cr.WorldName, cr.World, Math.Round(Math.Max(0, now - cr.At), 1), cr.Cross, hostName, seats,
                cr.EndReason, cr.EndReason is null ? null : Math.Round(Math.Max(0, now - cr.EndedAt), 1), EndReasonOf(cr.RoomId, cr.EndReason));
        }
    }

    /// <summary>
    /// [2026-11-21 live ping] A Client is reporting P2P RTTs for seats in this room, keyed by the per-room serial
    /// hash (never the raw serial). Unknown keys are ignored. Values last <see cref="LivePingTtl"/> seconds.
    /// </summary>
    public void NoteRoomPings(uint roomId, IReadOnlyList<(string Sk, int RttMs, int? MaxMs)> seats, double now, string? reporterPk = null)
    {
        if (roomId == 0 || seats.Count == 0) return;
        lock (_gate)
        {
            if (!_curRooms.TryGetValue(roomId, out var cr)) return;
            var reported = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (sk, rtt, max) in seats)
            {
                if (sk is not { Length: 16 } || !sk.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) continue;
                var ms = Math.Clamp(rtt, 0, 5000);
                var mx = max is int m ? Math.Clamp(m, 0, 5000) : (int?)null;
                reported.Add(sk);
                foreach (var s in cr.Seats)
                {
                    if (s.Serial.Length == 0 || SeatSerialKey(cr.RoomId, s.Serial) != sk) continue;
                    s.GamePingMs = ms; s.GamePingMaxMs = mx; s.GamePingAt = now;
                }
                // [2026-12-06 room data] the other servers of the room get it too (once a second, with the live numbers)
                if (FedEnabled && cr.Cross)
                {
                    var sr = SharedFor(roomId, now);
                    var e = new System.Text.Json.Nodes.JsonObject { ["sk"] = sk, ["kind"] = "ping", ["rttMs"] = ms };
                    if (mx is int m2) e["maxRttMs"] = m2;
                    sr.Live[sk + "|p"] = (e, now, true); NoteSeen(sr, sk + "|p", e, now); sr.LiveDirty = true; sr.At = now;
                }
            }
            // Remember measured P2P samples for later ping-aware pairing (hashed keys, never raw ids).
            CurSeat? reporter = null;
            if (reporterPk is { Length: 16 })
                reporter = cr.Seats.FirstOrDefault(s => s.PilotKey == reporterPk);
            if (reporter is null)
            {
                var missing = cr.Seats.Where(s => s.Human && s.Serial.Length > 0 &&
                    !reported.Contains(SeatSerialKey(cr.RoomId, s.Serial))).ToList();
                if (missing.Count == 1) reporter = missing[0];
            }
            if (reporter is { AmId: not 0 })
            {
                var ra = PeerRttKey(reporter.AmId);
                foreach (var (sk, rtt, _) in seats)
                {
                    if (sk is not { Length: 16 }) continue;
                    var target = cr.Seats.FirstOrDefault(s => s.Serial.Length > 0 && SeatSerialKey(cr.RoomId, s.Serial) == sk);
                    // [2026-12-21 ping filters] a peer's seat: the pilot id from its home's profile
                    var am = target is null ? 0 : target.AmId != 0 ? target.AmId : target.Pub?.PilotId ?? 0;
                    if (am != 0 && am != reporter.AmId)
                        RememberPeerRtt(ra, PeerRttKey(am), rtt, now);
                }
            }
        }
    }

    /// <summary>
    /// [2026-12-13 ping limit] A Client reports the game's own pre-battle ping (CheckCommunication) from one of its cabs (<paramref name="reporterPk"/>,
    /// a seat of the room) to other seats (per-room serial keys). Remembered as measured samples for pairing (<see cref="PingHardCapMs"/> and
    /// ping-aware pairing); not shown as a live ping. Unknown rooms, reporters or keys are ignored. Returns how many samples were kept.
    /// </summary>
    public int NoteRoomPreBattle(uint roomId, string? reporterPk, IReadOnlyList<(string Sk, int RttMs)> seats, double now)
    {
        if (roomId == 0 || reporterPk is not { Length: 16 } || seats.Count == 0) return 0;
        lock (_gate)
        {
            if (!_curRooms.TryGetValue(roomId, out var cr)) return 0;
            var reporter = cr.Seats.FirstOrDefault(s => s.PilotKey == reporterPk);
            if (reporter is not { AmId: not 0 }) return 0;
            var ra = PeerRttKey(reporter.AmId);
            var kept = 0; var worst = 0; var refused = 0;
            foreach (var (sk, rtt) in seats.Take(8))
            {
                if (sk is not { Length: 16 } || rtt is <= 0 or >= 5000) continue;
                var target = cr.Seats.FirstOrDefault(s => s.Human && s.Serial.Length > 0 && SeatSerialKey(cr.RoomId, s.Serial) == sk);
                // [2026-12-21 ping filters] a peer's seat seen from here has no card id of its own; its home's profile carries the pilot id
                var am = target is null ? 0 : target.AmId != 0 ? target.AmId : target.Pub?.PilotId ?? 0;
                if (am == 0 || am == reporter.AmId) continue;
                var rb = PeerRttKey(am);
                RememberPeerRtt(ra, rb, rtt, now, PreBattleWorstWindowSeconds);
                kept++; worst = Math.Max(worst, rtt);
                // [2026-12-21 ping filters] the game refuses this start: the pair stays apart in every pass for the hold
                if (rtt > PreBattleRefusalMs && PreBattleRefusalHoldSeconds > 0)
                {
                    NoteRefusal(ra, rb, rtt, roomId, now + PreBattleRefusalHoldSeconds);
                    refused++;
                }
            }
            if (kept > 0)
                Log?.Invoke($"ROOM-PREPING room={roomId} samples={kept} worst={worst} ms" + (PingHardCapMs > 0 && worst > PingHardCapMs ? $" (over the {PingHardCapMs:0} ms cap)" : "") +
                            (refused > 0 ? $" refused-pairs={refused}" : ""));
            if (refused > 0) ReleaseRefusedRoom(roomId, now);
            return kept;
        }
    }

    /// <summary>Tests / diagnostics: rooms being tracked for the room view.</summary>
    public int CurrentRoomCount { get { lock (_gate) return _curRooms.Count; } }
}
