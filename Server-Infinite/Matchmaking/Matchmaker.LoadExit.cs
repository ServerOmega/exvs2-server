using System.Globalization;
using System.Text.Json.Nodes;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-16 load exit] A Client saw its own game leave while the match was loading (the versus screen, after matching
/// and before the battle) and tells its matchmaker:
/// <code>
/// POST /tag/room/load-exit   (X-Tag-Secret)
///   { "roomId": 123, "pk": "16 hex", "kind": "quit" | "killed" | "closed" }
/// </code>
/// <c>pk</c> is the reporting player's own per-room pilot key, so a report is only about that player's own seat.
/// The room view (GET /tag/room/{pilotId}) then carries on that seat:
/// <list type="bullet">
/// <item><c>loadExit</c>: the kind the Client posted, unchanged. Never inferred from a lost connection.</item>
/// <item><c>loadExitCount</c>: how many <c>quit</c> and <c>killed</c> reports were accepted for that player in the last
/// 6 hours, one per room. <c>closed</c> is not counted. Left out below 2.</item>
/// </list>
/// The other servers of the room get it through the existing room-data channel as a live entry
/// <c>{ "sk": pk, "kind": "loadexit", "pk": pk, "exit": kind, "n": count }</c>. A server that doesn't know that kind reads
/// it as an empty live entry and drops it. Older Clients ignore the two new seat fields.
/// </summary>
public sealed partial class Matchmaker
{
    public const string LoadExitQuit = "quit", LoadExitKilled = "killed", LoadExitClosed = "closed";
    /// <summary>How long accepted quit / process-end reports count toward <c>loadExitCount</c> (s).</summary>
    public double LoadExitRepeatWindow { get; set; } = 6 * 3600;
    /// <summary>How long a room's load-exit labels are kept (s). They also go when the room's shared record expires.</summary>
    public double LoadExitRoomTtl { get; set; } = 1800;
    public const int LoadExitPlayersMax = 8192;

    private sealed class LoadExitRoom
    {
        public double At;
        public readonly Dictionary<string, string> Kinds = new(StringComparer.Ordinal);
    }

    private readonly record struct LoadExitHit(uint RoomId, string Kind, double At);

    /// <summary>A player's accepted reports lately: by local pilot id, or by profile key for a player from another server.</summary>
    private sealed class LoadExitPlayer
    {
        public double At;
        public readonly List<LoadExitHit> Hits = new();
    }

    private readonly Dictionary<uint, LoadExitRoom> _loadExitRooms = new();
    private readonly Dictionary<uint, LoadExitPlayer> _loadExitByPilot = new();
    private readonly Dictionary<string, LoadExitPlayer> _loadExitByProfile = new(StringComparer.Ordinal);

    public static string? CleanLoadExitKind(string? kind)
    {
        var k = (kind ?? "").Trim().ToLowerInvariant();
        return k is LoadExitQuit or LoadExitKilled or LoadExitClosed ? k : null;
    }

    private static bool LoadExitCounts(string kind) => kind is LoadExitQuit or LoadExitKilled;

    /// <summary>
    /// A Client reports that its own player's game left during loading. Accepted only when <c>pk</c> is a seat of a room
    /// this server knows and that seat belongs to one of this server's own cards. One report per seat and room: a repeat
    /// changes nothing. Returns false for an unknown room, a seat that isn't this server's, or an unknown kind.
    /// </summary>
    public bool NoteRoomLoadExit(uint roomId, string? pk, string? kind, double now)
    {
        if (roomId == 0 || !Hex16(pk) || CleanLoadExitKind(kind) is not { } k) return false;
        lock (_gate)
        {
            LoadExitSweep(now);
            uint pilot = 0; string? profile = null; string? sk = null;
            if (_curRooms.TryGetValue(roomId, out var cr))
            {
                var seat = cr.Seats.FirstOrDefault(s => s.Human && s.PilotKey == pk);
                if (seat is null || seat.Foreign || seat.AmId == 0) return false;
                pilot = seat.AmId;
                profile = PlayerProfileStore.CleanKey(LocalProfile(pilot, now)?.ProfileKey);
                if (seat.Serial.Length > 0) sk = SeatSerialKey(roomId, seat.Serial);
            }
            else
            {
                // a team another server holds: the card's own key in that room
                var pr = _partnerRooms.FirstOrDefault(kv => kv.Value.Room.RoomId == roomId && SeatPilotKey(roomId, kv.Key) == pk);
                if (pr.Value.Room is null) return false;
                pilot = pr.Key;
                var mine = pr.Value.Room.Seats.FirstOrDefault(s => s.PilotKey == pk);
                profile = PlayerProfileStore.CleanKey(LocalProfile(pilot, now)?.ProfileKey ?? mine?.Pub?.ProfileKey);
                sk = mine?.SerialKey;
            }

            var lr = LoadExitRoomFor(roomId, now);
            if (lr.Kinds.ContainsKey(pk!)) return true;   // already reported for this seat in this room
            lr.Kinds[pk!] = k;
            lr.At = now;
            int count = 0;
            if (LoadExitCounts(k))
            {
                var p = LoadExitPlayerFor(_loadExitByPilot, pilot, now);
                p.Hits.RemoveAll(h => h.RoomId == roomId);
                p.Hits.Add(new LoadExitHit(roomId, k, now));
                p.At = now;
                count = LoadExitTally(p, now);
                if (profile is not null)
                {
                    var q = LoadExitPlayerFor(_loadExitByProfile, profile, now);
                    q.Hits.RemoveAll(h => h.RoomId == roomId);
                    q.Hits.Add(new LoadExitHit(roomId, k, now));
                    q.At = now;
                }
            }
            Log?.Invoke($"ROOM-LOAD-EXIT room={roomId} kind={k}");
            var sr = SharedFor(roomId, now);
            QueueRoomData(roomId, sr, Array.Empty<JsonObject>(), new[] { LoadExitEntry(pk!, sk, k, count) }, null);
            return true;
        }
    }

    private static JsonObject LoadExitEntry(string pk, string? sk, string kind, int count)
    {
        var o = new JsonObject { ["sk"] = sk ?? pk, ["kind"] = "loadexit", ["pk"] = pk, ["exit"] = kind };
        if (count > 0) o["n"] = count;
        return o;
    }

    /// <summary>Call under _gate, from <see cref="ApplyPeerRoomData"/>: a peer passed on load-exit reports of its room.</summary>
    private void ApplyPeerLoadExits(string from, uint roomId, IReadOnlyList<JsonObject> entries, double now, bool forwarded)
    {
        var sr = SharedFor(roomId, now);
        var passed = new List<JsonObject>();
        foreach (var raw in entries.Take(8))
        {
            var pk = S(raw["pk"]);
            if (!Hex16(pk) || CleanLoadExitKind(S(raw["exit"])) is not { } k) continue;
            if (sr.Pks.Count > 0 && !sr.Pks.Contains(pk!)) continue;
            // only the seat's own home, or the room's host passing it on
            if (_curRooms.TryGetValue(roomId, out var cr))
            {
                var seat = cr.Seats.FirstOrDefault(s => s.PilotKey == pk);
                if (seat is null) continue;
                if (cr.Host != from && seat.Home is { } home && home != from && home != "self") continue;
                if (cr.Host != from && !seat.Foreign) continue;   // our own seat: only our own Client reports it
            }
            var lr = LoadExitRoomFor(roomId, now);
            var isNew = !lr.Kinds.ContainsKey(pk!);
            if (isNew) { lr.Kinds[pk!] = k; lr.At = now; }
            var n = I(raw["n"], 0, 99) ?? 0;
            if (LoadExitCounts(k) && n > 0 && PeerLoadExitProfile(roomId, pk!, now) is { } profile)
            {
                var q = LoadExitPlayerFor(_loadExitByProfile, profile, now);
                q.Hits.RemoveAll(h => h.RoomId == roomId);
                for (var i = 0; i < Math.Min(n, 99); i++) q.Hits.Add(new LoadExitHit(roomId, k, now));
                q.At = now;
            }
            if (isNew) passed.Add((JsonObject)raw.DeepClone());
        }
        if (passed.Count > 0 && !forwarded && HostsRoom(roomId))
            QueueRoomData(roomId, sr, Array.Empty<JsonObject>(), passed, from, forwarded: true);
    }

    /// <summary>Call under _gate: the profile key of a seat that isn't one of this server's own cards (null = unknown).</summary>
    private string? PeerLoadExitProfile(uint roomId, string pk, double now)
    {
        if (_curRooms.TryGetValue(roomId, out var cr))
        {
            var seat = cr.Seats.FirstOrDefault(s => s.PilotKey == pk);
            if (seat is null || (!seat.Foreign && seat.AmId != 0)) return null;
            return PlayerProfileStore.CleanKey(seat.Pub?.ProfileKey);
        }
        foreach (var p in _partnerRooms.Values.Where(p => p.Room.RoomId == roomId))
        {
            var seat = p.Room.Seats.FirstOrDefault(s => s.PilotKey == pk);
            if (seat is not null) return PlayerProfileStore.CleanKey(seat.Pub?.ProfileKey);
        }
        return null;
    }

    /// <summary>Call under _gate: the kind reported for this seat in this room (null = none).</summary>
    private string? LoadExitOf(uint roomId, string? pk, double now) =>
        pk is not null && _loadExitRooms.TryGetValue(roomId, out var lr) && now - lr.At <= LoadExitRoomTtl && lr.Kinds.TryGetValue(pk, out var k) ? k : null;

    /// <summary>Call under _gate: the repeat count shown for this seat, 2-99, or null.</summary>
    private int? LoadExitCountOf(uint roomId, string? pk, uint localPilot, string? profileKey, double now)
    {
        if (pk is null) return null;
        LoadExitPlayer? p = null;
        if (localPilot != 0) _loadExitByPilot.TryGetValue(localPilot, out p);
        else if (profileKey is not null) _loadExitByProfile.TryGetValue(profileKey, out p);
        if (p is null) return null;
        var n = LoadExitTally(p, now);
        return n is >= 2 and <= 99 ? n : n > 99 ? 99 : null;
    }

    private int LoadExitTally(LoadExitPlayer p, double now)
    {
        p.Hits.RemoveAll(h => now - h.At > LoadExitRepeatWindow);
        return p.Hits.Count;
    }

    private LoadExitRoom LoadExitRoomFor(uint roomId, double now)
    {
        if (!_loadExitRooms.TryGetValue(roomId, out var lr))
        {
            lr = new LoadExitRoom { At = now };
            _loadExitRooms[roomId] = lr;
            if (_loadExitRooms.Count > SharedRoomsMax)
                foreach (var k in _loadExitRooms.OrderBy(kv => kv.Value.At).Take(_loadExitRooms.Count - SharedRoomsMax).Select(kv => kv.Key).ToList())
                    _loadExitRooms.Remove(k);
        }
        return lr;
    }

    private static LoadExitPlayer LoadExitPlayerFor<TKey>(Dictionary<TKey, LoadExitPlayer> map, TKey key, double now) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var p))
        {
            p = new LoadExitPlayer { At = now };
            map[key] = p;
            if (map.Count > LoadExitPlayersMax)
                foreach (var k in map.OrderBy(kv => kv.Value.At).Take(map.Count - LoadExitPlayersMax / 2).Select(kv => kv.Key).ToList())
                    map.Remove(k);
        }
        return p;
    }

    private void LoadExitSweep(double now)
    {
        foreach (var k in _loadExitRooms.Where(kv => now - kv.Value.At > LoadExitRoomTtl).Select(kv => kv.Key).ToList()) _loadExitRooms.Remove(k);
        foreach (var map in new IEnumerable<LoadExitPlayer>[] { _loadExitByPilot.Values, _loadExitByProfile.Values })
            foreach (var p in map) p.Hits.RemoveAll(h => now - h.At > LoadExitRepeatWindow);
        foreach (var k in _loadExitByPilot.Where(kv => kv.Value.Hits.Count == 0).Select(kv => kv.Key).ToList()) _loadExitByPilot.Remove(k);
        foreach (var k in _loadExitByProfile.Where(kv => kv.Value.Hits.Count == 0).Select(kv => kv.Key).ToList()) _loadExitByProfile.Remove(k);
    }
}
