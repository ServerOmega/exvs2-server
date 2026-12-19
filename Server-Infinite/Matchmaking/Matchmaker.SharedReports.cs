using System.Globalization;
using System.Text.Json.Nodes;

namespace ServerInfinite.Matchmaking;

/// <summary>[2026-12-06 room data] Room data to send to another server of a room (taken once by the federation loop).</summary>
/// <para>[2026-12-13 room data flood] <paramref name="Forwarded"/>: the host passing on what another server sent (the
/// receiver never passes it on again).</para>
public sealed record RoomDataNotice(string To, uint RoomId, IReadOnlyList<string> RoomPks, IReadOnlyList<JsonObject> Reports, IReadOnlyList<JsonObject> Live, bool Forwarded = false);

/// <summary>
/// [2026-12-06 room data] Post-match and live numbers that one Client shares about its own players, so the other players'
/// Clients (on this server or on another server of the room) can fill their Current room and Match history.
/// <para>Post-match ("report", POST /tag/room/report): what the game saved for that player (suit, score, rank, downs,
/// damage, best combo, overheats, input / start delay, stalls) and that player's cab-to-cab links (per-room serial keys,
/// never serials). Live ("self" in POST /tag/room/ping): the cab's own input delay and stall totals during the battle.
/// Both are whitelisted field by field; ids, serials, addresses and free text other than a short suit name are dropped.</para>
/// <para>Reports outlive the room (the room ends as soon as the cabs search again, usually before the other Client has
/// looked): GET /tag/room/reports/{roomId}?pk= answers for <see cref="SharedReportTtl"/> to any seat of that room.</para>
/// <para>Federation: everything goes to the other servers of the room (the homes of its seats and its host), the host
/// passes it on to the other homes. Older peers answer "not found" and are skipped for a while.</para>
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>A shared post-match report is kept this long (s).</summary>
    public double SharedReportTtl { get; set; } = 1800;
    /// <summary>Live numbers ("self") are shown this long after the last update (s).</summary>
    public double SharedLiveTtl { get; set; } = 6;
    public const int SharedRoomsMax = 2048;

    private sealed class SharedRoom
    {
        public double At;
        public readonly HashSet<string> Pks = new(StringComparer.Ordinal);
        public readonly HashSet<string> Peers = new(StringComparer.Ordinal);
        public readonly Dictionary<string, JsonObject> Reports = new(StringComparer.Ordinal);
        /// <summary>Live numbers per serial key, and when (Stopwatch seconds).</summary>
        public readonly Dictionary<string, (JsonObject Live, double At, bool Local)> Live = new(StringComparer.Ordinal);
        /// <summary>[2026-12-13 room data flood] Values (entry key + JSON) seen lately, and when: an old value coming back
        /// from another server is an echo, not news, and is neither stored nor passed on again.</summary>
        public readonly Dictionary<string, double> Seen = new(StringComparer.Ordinal);
        public bool LiveDirty;
        public double LiveSentAt;
    }

    private readonly Dictionary<uint, SharedRoom> _shared = new();
    private readonly List<RoomDataNotice> _roomDataOut = new();

    // ---------------------------------------------------------------- whitelist

    // numbers are read from their JSON text, so parsed and in-memory nodes behave the same
    private static long? L(JsonNode? n) =>
        n is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number && long.TryParse(v.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : null;
    private static uint? U(JsonNode? n, uint max) => L(n) is long l && l >= 0 && l <= max ? (uint)l : null;
    private static int? I(JsonNode? n, int min, int max) => L(n) is long l && l >= min && l <= max ? (int)l : null;
    private static double? D(JsonNode? n, double min, double max) =>
        n is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
        && double.IsFinite(d) && d >= min && d <= max ? Math.Round(d, 2) : null;
    private static bool? Bo(JsonNode? n)
    {
        try { return n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null; }
        catch (Exception) { return null; }
    }
    private static string? S(JsonNode? n)
    {
        try { return n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null; }
        catch (Exception) { return null; }
    }
    /// <summary>Live entries are kept per seat and kind (a cab's own numbers, the ping others measured towards it, and the
    /// peers a cab reaches through the relay).</summary>
    private static string LiveKey(JsonObject c) => S(c["sk"]) + (S(c["kind"]) switch { "ping" => "|p", "relay" => "|r", "v6" => "|6", _ => "|s" });
    private static bool IsRelayEntry(JsonObject c) => S(c["kind"]) == "relay";
    /// <summary>[2026-12-13 room ipv6 tag] A cab's "this PC has / has no usable IPv6" flag (kind "v6", ipv6 true or false).</summary>
    private static bool IsV6Entry(JsonObject c) => S(c["kind"]) == "v6";
    /// <summary>Entries only the seat's own home may report (a Client for the cabs it owns; a peer server for its own seats).</summary>
    private static bool IsOwnedEntry(JsonObject c) => IsRelayEntry(c) || IsV6Entry(c);
    /// <summary>[2026-12-13 room ipv6 tag] A cab's IPv6 flag is kept this long after its last report (s); it is a fact about the PC,
    /// not a live number, so it must outlive the room's trouble (a failed room is looked at for a while afterwards).</summary>
    public double Ipv6ReportTtl { get; set; } = 1800;
    /// <summary>[2026-12-09 relay indicator] A cab's relay report counts this long after its last update (s).</summary>
    public double RelayReportTtl { get; set; } = 10;
    private bool LiveFresh(JsonObject live, double at, double now) => now - at <= (IsRelayEntry(live) ? RelayReportTtl : IsV6Entry(live) ? Ipv6ReportTtl : SharedLiveTtl);
    private static string? Word(JsonNode? n, params string[] ok) => S(n) is { } s && ok.Contains(s, StringComparer.Ordinal) ? s : null;
    private static string? ShortText(JsonNode? n, int max)
    {
        var s = S(n);
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = new string(s.Where(c => !char.IsControl(c) && c != '<' && c != '>').ToArray()).Trim();
        return t.Length == 0 ? null : t.Length > max ? t[..max] : t;
    }

    private static readonly string[] FeatWords = { "Perfect win", "Great win", "No damage taken", "Complete down", "Complete defeat" };

    /// <summary>The whitelisted copy of one shared post-match report, or null when it has no valid player key.</summary>
    public static JsonObject? CleanSharedReport(JsonObject? o)
    {
        if (o is null || !Hex16(S(o["pk"]))) return null;
        var r = new JsonObject { ["pk"] = S(o["pk"]) };
        void Put(string k, JsonNode? v) { if (v is not null) r[k] = v; }
        Put("sk", Hex16(S(o["sk"])) ? JsonValue.Create(S(o["sk"])) : null);
        Put("revenge", U(o["revenge"], 1000) is uint rv ? JsonValue.Create(rv) : null);
        Put("playedAt", L(o["playedAt"]) is long pa && pa > 0 && pa < 4_102_444_800 ? JsonValue.Create(pa) : null);
        Put("suitId", U(o["suitId"], 99_999) is uint su && su > 0 ? JsonValue.Create(su) : null);
        Put("suitName", ShortText(o["suitName"], 40) is { } sn ? JsonValue.Create(sn) : null);
        Put("win", Bo(o["win"]) is bool w ? JsonValue.Create(w) : null);
        Put("partnerPk", Hex16(S(o["partnerPk"])) ? JsonValue.Create(S(o["partnerPk"])) : null);
        Put("partnerCpu", Bo(o["partnerCpu"]) is true ? JsonValue.Create(true) : null);
        if (o["foePks"] is JsonArray fa)
        {
            var foes = new JsonArray();
            foreach (var f in fa.Take(3)) if (Hex16(S(f))) foes.Add(S(f));
            if (foes.Count > 0) r["foePks"] = foes;
        }
        if (o["battle"] is JsonObject b)
        {
            var c = new JsonObject();
            foreach (var k in new[] { "score", "rank", "downed", "kills", "givenDamage", "takenDamage", "bestCombo", "overheats", "burstUses", "burstType", "winStreak", "elapsedSeconds" })
                if (U(b[k], 10_000_000) is uint v) c[k] = v;
            foreach (var k in new[] { "overlimit", "oneOnOne" })
                if (Bo(b[k]) is bool v) c[k] = v;
            if (I(b["badgePoints"], -1_000_000, 1_000_000) is int bp) c["badgePoints"] = bp;
            foreach (var k in new[] { "rateBefore", "rateAfter", "rateChange" })
                if (D(b[k], -100_000, 100_000) is double v) c[k] = v;
            if (b["feats"] is JsonArray fe)
            {
                var feats = new JsonArray();
                foreach (var f in fe.Take(5)) if (Word(f, FeatWords) is { } fw) feats.Add(fw);
                if (feats.Count > 0) c["feats"] = feats;
            }
            if (c.Count > 0) r["battle"] = c;
        }
        if (o["net"] is JsonObject n)
        {
            var c = new JsonObject();
            foreach (var k in new[] { "inputDelay", "startDelay", "stalls", "stallFrames" })
                if (U(n[k], 1_000_000) is uint v) c[k] = v;
            foreach (var k in new[] { "delayMin", "delayMax" })
                if (I(n[k], 0, 60) is int v) c[k] = v;
            if (D(n["delayAvg"], 0, 60) is double da) c["delayAvg"] = da;
            if (Word(n["delaySource"], "fixed", "dynamic", "hook", "keyDelay", "adaptive") is { } ds) c["delaySource"] = ds;
            if (ShortText(n["delayLabel"], 40) is { } dl) c["delayLabel"] = dl;
            if (c.Count > 0) r["net"] = c;
        }
        if (o["links"] is JsonArray la)
        {
            var links = new JsonArray();
            foreach (var x in la.OfType<JsonObject>().Take(7))
            {
                if (!Hex16(S(x["toSk"])) || U(x["rtt"], 5000) is not uint rtt) continue;
                var l = new JsonObject { ["toSk"] = S(x["toSk"]), ["rtt"] = rtt };
                if (U(x["maxRtt"], 5000) is uint mx) l["maxRtt"] = mx;
                if (D(x["lossPercent"], 0, 100) is double lp) l["lossPercent"] = lp;
                links.Add(l);
            }
            if (links.Count > 0) r["links"] = links;
        }
        return r;
    }

    /// <summary>The whitelisted copy of one cab's live numbers ("self" of POST /tag/room/ping), or null.</summary>
    public static JsonObject? CleanSharedLive(JsonObject? o)
    {
        if (o is null || !Hex16(S(o["sk"]))) return null;
        var r = new JsonObject { ["sk"] = S(o["sk"]) };
        if (Word(o["kind"], "relay") is { } rk)
        {
            // [2026-12-09 relay indicator] the peers this cab reaches through the relay: their slots (0-7) in the room's relay
            // session, nothing else (an empty list = none, which clears an earlier report at once)
            r["kind"] = rk;
            var slots = new JsonArray();
            if (o["slots"] is JsonArray arr)
                foreach (var x in arr.Take(16).Select(n => I(n, 0, 7)).Where(v => v is not null).Select(v => v!.Value).Distinct().OrderBy(v => v).Take(8))
                    slots.Add(x);
            r["slots"] = slots;
            return r;
        }
        if (Word(o["kind"], "v6") is { } vk)
        {
            // [2026-12-13 room ipv6 tag] true / false only; anything else (unknown, text, numbers) is dropped, never an address
            if (Bo(o["ipv6"]) is not bool has) return null;
            r["kind"] = vk;
            r["ipv6"] = has;
            return r;
        }
        if (Word(o["kind"], "ping") is { } kind)
        {
            // another cab's live cab-to-cab ping towards this seat
            r["kind"] = kind;
            if (I(o["rttMs"], 0, 5000) is not int rtt) return null;
            r["rttMs"] = rtt;
            if (I(o["maxRttMs"], 0, 5000) is int mx) r["maxRttMs"] = mx;
            return r;
        }
        if (I(o["delay"], 0, 60) is int d) r["delay"] = d;
        if (I(o["startDelay"], 0, 60) is int sd) r["startDelay"] = sd;
        if (U(o["stallEvents"], 1_000_000) is uint se) r["stallEvents"] = se;
        if (U(o["stallFrames"], 10_000_000) is uint sf) r["stallFrames"] = sf;
        if (D(o["lossPercent"], 0, 100) is double lp) r["lossPercent"] = lp;
        return r.Count > 1 ? r : null;
    }

    // ---------------------------------------------------------------- local Clients

    /// <summary>Call under _gate: this room's shared record (created on first use), with its seat keys and other servers.</summary>
    private SharedRoom SharedFor(uint roomId, double now)
    {
        if (!_shared.TryGetValue(roomId, out var sr))
        {
            sr = new SharedRoom { At = now };
            _shared[roomId] = sr;
            if (_shared.Count > SharedRoomsMax)
                foreach (var k in _shared.OrderBy(kv => kv.Value.At).Take(_shared.Count - SharedRoomsMax).Select(kv => kv.Key).ToList())
                    _shared.Remove(k);
        }
        if (RetryRoomView(roomId, now) is { } cr)
        {
            foreach (var s in cr.Seats) if (s.PilotKey is not null) sr.Pks.Add(s.PilotKey);
            foreach (var h in cr.Seats.Select(s => s.Home).Append(cr.Host))
                if (h is { Length: > 0 } && h != "self" && h != FedSelfId) sr.Peers.Add(h);
        }
        foreach (var kv in _partnerRooms.Where(kv => kv.Value.Room.RoomId == roomId))
        {
            foreach (var s in kv.Value.Room.Seats) if (s.PilotKey is not null) sr.Pks.Add(s.PilotKey);
            sr.Peers.Add(kv.Value.From);
        }
        return sr;
    }

    /// <summary>Call under _gate: is this per-room pilot key a seat of a room known here (live, partner, or remembered)?</summary>
    private bool IsRoomSeat(uint roomId, string pk, double now) =>
        (RetryRoomView(roomId, now) is { } cr && cr.Seats.Any(s => s.PilotKey == pk))
        || _partnerRooms.Values.Any(p => p.Room.RoomId == roomId && p.Room.Seats.Any(s => s.PilotKey == pk))
        || (_shared.TryGetValue(roomId, out var sr) && sr.Pks.Contains(pk));

    /// <summary>
    /// A Client shares the post-match report of one of its players. The reporter key must be a seat of the room and the
    /// report must be about that same seat. Returns false for an unknown room or seat.
    /// </summary>
    public bool NoteRoomReport(uint roomId, string reporterPk, JsonObject? report, double now)
    {
        if (roomId == 0 || !Hex16(reporterPk)) return false;
        var clean = CleanSharedReport(report);
        if (clean is null || S(clean["pk"]) != reporterPk) return false;
        lock (_gate)
        {
            if (!IsRoomSeat(roomId, reporterPk, now)) return false;
            var sr = SharedFor(roomId, now);
            if (sr.Reports.TryGetValue(reporterPk, out var had) && JsonNode.DeepEquals(had, clean)) return true;
            sr.Reports[reporterPk] = clean;
            NoteSeen(sr, "R|" + reporterPk, clean, now);
            sr.At = now;
            NoteRoomOutcome(roomId, "played", now);   // [2026-12-10 room outcome] a post-match report: a battle was played
            Log?.Invoke($"ROOM-REPORT room={roomId} reports={sr.Reports.Count}/{Math.Max(sr.Pks.Count, 1)}");
            QueueRoomData(roomId, sr, new[] { clean }, Array.Empty<JsonObject>(), null);
            return true;
        }
    }

    /// <summary>Live numbers a Client sent for its own cabs (by per-room serial key; unknown keys are kept only for seats).</summary>
    public void NoteRoomLive(uint roomId, IReadOnlyList<JsonObject> live, double now)
    {
        if (roomId == 0 || live.Count == 0) return;
        lock (_gate)
        {
            if (!_curRooms.ContainsKey(roomId) && !_partnerRooms.Values.Any(p => p.Room.RoomId == roomId)) return;
            var sr = SharedFor(roomId, now);
            var sks = RoomSerialKeys(roomId);
            var own = LocalSerialKeys(roomId);
            var changed = new List<JsonObject>();
            foreach (var raw in live.Take(16))
            {
                var c = CleanSharedLive(raw);
                if (c is null) continue;
                var sk = S(c["sk"])!;
                if (!sks.Contains(sk)) continue;
                // [2026-12-09 relay indicator] a Client reports relay use only for the cabs it owns: seats homed on this server.
                // A claim about another server's seat (that server's own Clients report it) or about no seat is ignored.
                if (IsOwnedEntry(c) && !own.Contains(sk)) continue;
                sr.Live[LiveKey(c)] = (c, now, true);
                NoteSeen(sr, LiveKey(c), c, now);
                changed.Add(c);
            }
            if (changed.Count == 0) return;
            sr.At = now;
            sr.LiveDirty = true;
        }
    }

    /// <summary>Call under _gate: the per-room serial keys of the human seats homed on this server (the ones this server's own
    /// Clients may report for).</summary>
    private HashSet<string> LocalSerialKeys(uint roomId)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (_curRooms.TryGetValue(roomId, out var cr))
            foreach (var s in cr.Seats) if (s.Human && !s.Foreign && s.AmId != 0 && s.Serial.Length > 0) set.Add(SeatSerialKey(roomId, s.Serial));
        return set;
    }

    /// <summary>Call under _gate: may this peer speak for this seat? Its own seats, or any seat when it is the room's host (it passes
    /// on what the other homes sent). A seat whose home isn't known yet is taken from the peer.</summary>
    private bool PeerMayReportSeat(uint roomId, string from, string sk)
    {
        if (!_curRooms.TryGetValue(roomId, out var cr)) return true;   // a partner room: the existing room-data checks apply
        if (cr.Host == from) return true;
        var seat = cr.Seats.FirstOrDefault(x => x.Serial.Length > 0 && SeatSerialKey(roomId, x.Serial) == sk);
        return seat is not null && (seat.Home is null || seat.Home == from);
    }

    /// <summary>
    /// [2026-12-09 relay indicator] Call under _gate: what the cabs' fresh relay reports say about a room: the reporting cabs'
    /// own seat keys (a cab with at least one relayed peer is itself on the relay) and the slots of the peers they reach
    /// through it. Reports come from this server's Clients and, for rooms with seats elsewhere, from the other servers.
    /// </summary>
    private (HashSet<string> Sks, HashSet<int> Slots) RelayReports(uint roomId, double now)
    {
        var sks = new HashSet<string>(StringComparer.Ordinal);
        var slots = new HashSet<int>();
        if (!_shared.TryGetValue(roomId, out var sr)) return (sks, slots);
        foreach (var kv in sr.Live)
        {
            if (!IsRelayEntry(kv.Value.Live) || !LiveFresh(kv.Value.Live, kv.Value.At, now)) continue;
            if (kv.Value.Live["slots"] is not JsonArray arr || arr.Count == 0) continue;
            if (S(kv.Value.Live["sk"]) is { } sk) sks.Add(sk);
            foreach (var n in arr) if (I(n, 0, 7) is int v) slots.Add(v);
        }
        return (sks, slots);
    }

    /// <summary>Call under _gate: every per-room serial key of a room known here.</summary>
    private HashSet<string> RoomSerialKeys(uint roomId)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (_curRooms.TryGetValue(roomId, out var cr))
            foreach (var s in cr.Seats) if (s.Serial.Length > 0) set.Add(SeatSerialKey(roomId, s.Serial));
        foreach (var p in _partnerRooms.Values.Where(p => p.Room.RoomId == roomId))
            foreach (var s in p.Room.Seats) if (s.SerialKey is not null) set.Add(s.SerialKey);
        return set;
    }

    /// <summary>The shared reports of a room for a Client whose card sat in it (null = unknown room or not a seat).</summary>
    public IReadOnlyList<JsonObject>? RoomReportsFor(uint roomId, string askerPk, double now)
    {
        if (roomId == 0 || !Hex16(askerPk)) return null;
        lock (_gate)
        {
            SharedSweep(now);
            if (!IsRoomSeat(roomId, askerPk, now)) return null;
            if (!_shared.TryGetValue(roomId, out var sr)) return Array.Empty<JsonObject>();
            return sr.Reports.Values.Select(r => (JsonObject)r.DeepClone()).ToList();
        }
    }

    /// <summary>Call under _gate: the shared report of a seat, for the room view (a copy).</summary>
    private JsonObject? SharedReportOf(uint roomId, string? pk) =>
        pk is not null && _shared.TryGetValue(roomId, out var sr) && sr.Reports.TryGetValue(pk, out var r) ? (JsonObject)r.DeepClone() : null;

    /// <summary>Call under _gate: fresh live numbers of a seat (by serial key), for the room view (a copy).</summary>
    private JsonObject? SharedLiveOf(uint roomId, string? sk, double now, bool ping = false) =>
        sk is not null && _shared.TryGetValue(roomId, out var sr) && sr.Live.TryGetValue(sk + (ping ? "|p" : "|s"), out var l) && now - l.At <= SharedLiveTtl ? (JsonObject)l.Live.DeepClone() : null;

    /// <summary>[2026-12-13 room ipv6 tag] Call under _gate: does the seat's PC have usable IPv6? True / false as its own Client said, null = not
    /// reported (an older Client or matchmaker, or no hook word and no adapter answer).</summary>
    private bool? Ipv6Of(uint roomId, string? sk, double now) =>
        sk is not null && _shared.TryGetValue(roomId, out var sr) && sr.Live.TryGetValue(sk + "|6", out var l) && now - l.At <= Ipv6ReportTtl ? Bo(l.Live["ipv6"]) : null;

    private void SharedSweep(double now)
    {
        foreach (var k in _shared.Where(kv => now - kv.Value.At > SharedReportTtl).Select(kv => kv.Key).ToList()) _shared.Remove(k);
    }

    // ---------------------------------------------------------------- federation

    /// <summary>[2026-12-13 room data flood] How long a seen value counts as an echo (s), and how many are kept per room.</summary>
    public double RoomDataSeenTtl { get; set; } = 15;
    public const int RoomDataSeenMax = 512;
    /// <summary>[2026-12-13 room data flood] Diagnostics: room data passed on as the host, and echoes of old values dropped.</summary>
    public long RoomDataForwarded, RoomDataEchoes;

    private static void NoteSeen(SharedRoom sr, string key, JsonObject value, double now)
    {
        sr.Seen[key + "#" + value.ToJsonString()] = now;
        if (sr.Seen.Count > RoomDataSeenMax)
            foreach (var k in sr.Seen.OrderBy(kv => kv.Value).Take(sr.Seen.Count - RoomDataSeenMax / 2).Select(kv => kv.Key).ToList()) sr.Seen.Remove(k);
    }

    private bool SeenLately(SharedRoom sr, string key, JsonObject value, double now) =>
        sr.Seen.TryGetValue(key + "#" + value.ToJsonString(), out var at) && now - at <= RoomDataSeenTtl;

    /// <summary>Call under _gate: does this server host the room (the one that passes data between the other servers)?</summary>
    private bool HostsRoom(uint roomId) =>
        _curRooms.TryGetValue(roomId, out var cr) && (string.IsNullOrEmpty(cr.Host) || cr.Host == "self" || cr.Host == FedSelfId);

    /// <summary>Call under _gate: send new reports / live numbers to every other server of the room (not back to <paramref name="except"/>).</summary>
    private void QueueRoomData(uint roomId, SharedRoom sr, IReadOnlyList<JsonObject> reports, IReadOnlyList<JsonObject> live, string? except, bool forwarded = false)
    {
        if (!FedEnabled || string.IsNullOrEmpty(FedSelfId)) return;
        foreach (var to in sr.Peers.Where(h => h != except && h != FedSelfId))
            _roomDataOut.Add(new RoomDataNotice(to, roomId, sr.Pks.ToList(), reports.Select(r => (JsonObject)r.DeepClone()).ToList(), live.Select(l => (JsonObject)l.DeepClone()).ToList(), forwarded));
        // a stuck peer loop can't grow the queue without bound: keep the newest
        if (_roomDataOut.Count > 4096) _roomDataOut.RemoveRange(0, _roomDataOut.Count - 4096);
    }

    /// <summary>Room data to send to other servers (taken once). Live numbers go at most once a second per room.</summary>
    public List<RoomDataNotice> TakeRoomData(double now)
    {
        lock (_gate)
        {
            foreach (var kv in _shared)
            {
                var sr = kv.Value;
                if (!sr.LiveDirty || now - sr.LiveSentAt < 1) continue;
                sr.LiveDirty = false; sr.LiveSentAt = now;
                // [2026-12-13 room data flood] only the numbers this server's own Clients reported: what came from another
                // server is that server's to send (sending it back every second kept the servers bouncing it)
                var fresh = sr.Live.Values.Where(l => l.Local && LiveFresh(l.Live, l.At, now)).Select(l => l.Live).ToList();
                if (fresh.Count > 0) QueueRoomData(kv.Key, sr, Array.Empty<JsonObject>(), fresh, null);
            }
            var list = _roomDataOut.ToList();
            _roomDataOut.Clear();
            return list;
        }
    }

    /// <summary>
    /// A peer of the room sent room data. Accepted from the room's host, a home with a seat in it, the holder of a
    /// partner room, or a server already known as one of the room's servers. The host passes it on to the other homes.
    /// </summary>
    /// <para>[2026-12-13 room data flood] Only the room's host passes data on, only data that wasn't already passed on
    /// (<paramref name="forwarded"/>), and never a value seen lately (an echo from a server that bounced it back).</para>
    public bool ApplyPeerRoomData(string from, int fromBlock, uint roomId, IReadOnlyList<string> roomPks, IReadOnlyList<JsonObject> reports, IReadOnlyList<JsonObject> live, double now, bool forwarded = false)
    {
        if (roomId == 0 || string.IsNullOrEmpty(from)) return false;
        lock (_gate)
        {
            var known = RetryRoomView(roomId, now) is { } cr && (cr.Host == from || cr.Seats.Any(s => s.Home == from)
                || fromBlock > 0 && cr.Seats.Any(s => !s.Foreign && s.AmId / (uint)PilotId.Block == (uint)fromBlock && IsPeerCard(s.AmId)));
            known |= _partnerRooms.Values.Any(p => p.From == from && p.Room.RoomId == roomId);
            known |= _shared.TryGetValue(roomId, out var had) && had.Peers.Contains(from);
            if (!known) return false;
            var sr = SharedFor(roomId, now);
            sr.Peers.Add(from);
            // a remembered room keeps the seat keys the peer listed only when we have none of our own
            if (sr.Pks.Count == 0) foreach (var pk in roomPks.Where(Hex16).Take(8)) sr.Pks.Add(pk);
            var newReports = new List<JsonObject>();
            foreach (var raw in reports.Take(8))
            {
                var c = CleanSharedReport(raw);
                if (c is null) continue;
                var pk = S(c["pk"])!;
                if (sr.Pks.Count > 0 && !sr.Pks.Contains(pk)) continue;
                if (sr.Reports.TryGetValue(pk, out var old) && JsonNode.DeepEquals(old, c)) continue;
                if (SeenLately(sr, "R|" + pk, c, now)) { RoomDataEchoes++; continue; }   // an older copy coming back
                sr.Reports[pk] = c;
                NoteSeen(sr, "R|" + pk, c, now);
                newReports.Add(c);
            }
            if (newReports.Count > 0) NoteRoomOutcome(roomId, "played", now);
            // [2026-12-16 load exit] load-exit reports travel as live entries of kind "loadexit"; kept apart from live numbers
            var loadExits = live.Where(l => S(l["kind"]) == "loadexit").ToList();
            if (loadExits.Count > 0) { ApplyPeerLoadExits(from, roomId, loadExits, now, forwarded); live = live.Where(l => S(l["kind"]) != "loadexit").ToList(); }
            var sks = RoomSerialKeys(roomId);
            var newLive = new List<JsonObject>();
            var own = LocalSerialKeys(roomId);
            foreach (var raw in live.Take(16))
            {
                var c = CleanSharedLive(raw);
                if (c is null) continue;
                var sk = S(c["sk"])!;
                if (sks.Count > 0 && !sks.Contains(sk)) continue;
                // [2026-12-09 relay indicator] a peer reports relay use for its own cabs only: never for a seat homed here
                // (this server's own Clients are the ones that know), and never for a seat the room doesn't have
                if (IsOwnedEntry(c) && (sks.Count == 0 || own.Contains(sk) || !PeerMayReportSeat(roomId, from, sk))) continue;
                var key = LiveKey(c);
                var same = sr.Live.TryGetValue(key, out var was) && JsonNode.DeepEquals(was.Live, c);
                if (same) { sr.Live[key] = (c, now, was.Local); continue; }   // unchanged: just fresher
                // [2026-12-13 room data flood] a value seen lately that differs from the current one is an older copy bounced
                // back by another server: keep the newer one and don't pass the old one on (that ping-pong froze a server)
                if (SeenLately(sr, key, c, now)) { RoomDataEchoes++; continue; }
                sr.Live[key] = (c, now, false);
                NoteSeen(sr, key, c, now);
                newLive.Add(c);
            }
            sr.At = now;
            if ((newReports.Count > 0 || newLive.Count > 0) && !forwarded && HostsRoom(roomId))
            {
                RoomDataForwarded++;
                QueueRoomData(roomId, sr, newReports, newLive, from, forwarded: true);
            }
            return true;
        }
    }

    /// <summary>Tests / diagnostics.</summary>
    public int SharedReportCount(uint roomId) { lock (_gate) return _shared.TryGetValue(roomId, out var sr) ? sr.Reports.Count : 0; }

    internal static string Inv(uint v) => v.ToString(CultureInfo.InvariantCulture);
}
