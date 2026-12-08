using nue.protocol.mms;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-08 presence] What the public player list shows between two searches.
///
/// A cab that waits for a match in practice is not in the queue the whole time: the game cancels its search when a practice
/// round ends and starts the next one a little later. GET /players used to call that cab "idle" for the gap, so viewers
/// couldn't tell a player still waiting for Mix Match from one back at the main menu. The matchmaker sees every search, so it
/// keeps such a cab listed as searching (same mode, same room) for <see cref="SearchHoldSeconds"/> after its last search,
/// until it gets a match, its card is out, or its Client says it is back at the main menu (a new credit).
///
/// Display only: nothing here changes matching, the queue, or the /status counts.
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>Seconds a cab stays "searching" on the player list after its last search (0 = off).</summary>
    public double SearchHoldSeconds { get; set; }

    private const int SearchHoldMax = 4096;
    private readonly Dictionary<string, (double At, uint AmId, string World, uint ClassId, long RoomTag)> _lastSearch = new();
    private readonly Dictionary<string, long> _inMatchRoomTag = new();

    /// <summary>The Custom Match room id of a unit (0 = not a custom room).</summary>
    private static long RoomTagOf(Unit u) => IsCustomRoomWorld(u.World) && u.CustomRoomId > 0 ? u.CustomRoomId : 0;

    /// <summary>Call under _gate. This cab is searching now.</summary>
    private void NoteSearchSeen(Client c, double now, uint amId, string world, uint classId, long roomTag)
    {
        if (SearchHoldSeconds <= 0 || !Unit.IsHuman(c)) return;
        var key = StatusKey(c);
        _lastSearch.TryGetValue(key, out var was);
        _lastSearch[key] = (now, amId != 0 ? amId : was.AmId, string.IsNullOrEmpty(world) ? was.World ?? "" : world,
            classId != 0 ? classId : was.ClassId, roomTag);
        _inMatchRoomTag.Remove(key);
        if (_lastSearch.Count > SearchHoldMax)
            foreach (var k in _lastSearch.OrderBy(kv => kv.Value.At).Take(_lastSearch.Count - SearchHoldMax / 2).Select(kv => kv.Key).ToList())
                _lastSearch.Remove(k);
    }

    /// <summary>Call under _gate. This cab got a match: the hold ends; remember the room tag for its in-match row.</summary>
    private void NoteSearchMatched(string key, long roomTag)
    {
        _lastSearch.Remove(key);
        if (roomTag > 0) _inMatchRoomTag[key] = roomTag; else _inMatchRoomTag.Remove(key);
        if (_inMatchRoomTag.Count > SearchHoldMax)
            foreach (var k in _inMatchRoomTag.Keys.Where(k => !_statusInMatch.ContainsKey(k)).ToList()) _inMatchRoomTag.Remove(k);
    }

    private long InMatchRoomTag(string key) => _inMatchRoomTag.TryGetValue(key, out var t) ? t : 0;

    /// <summary>Call under _gate. Adds the held cabs (searched within the hold, not queued or in a match now, card still in).</summary>
    private void AddHeldSearches(List<LiveCabinet> list, Dictionary<string, LiveCabinet> searching, double now)
    {
        if (SearchHoldSeconds <= 0 || _lastSearch.Count == 0) return;
        foreach (var k in _lastSearch.Where(kv => now - kv.Value.At > SearchHoldSeconds).Select(kv => kv.Key).ToList())
            _lastSearch.Remove(k);
        var listed = new HashSet<uint>(list.Where(x => x.AmId != 0).Select(x => x.AmId));
        foreach (var (key, s) in _lastSearch)
        {
            if (searching.ContainsKey(key) || _statusInMatch.ContainsKey(key) || s.AmId == 0 || listed.Contains(s.AmId)) continue;
            bool? cardIn;
            try { cardIn = CardIn?.Invoke(s.AmId, now); } catch (Exception) { cardIn = null; }
            if (cardIn == false) continue;
            list.Add(new LiveCabinet(s.AmId, "searching", s.World, s.ClassId, s.RoomTag, HeldSince: s.At));
            listed.Add(s.AmId);
        }
    }
}
