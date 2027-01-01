namespace ServerInfinite.Matchmaking;

public sealed partial class Matchmaker
{
    public bool MixCompletedMatchPriority { get; set; }
    private readonly Dictionary<string, (double Since, double Seen, double RoomAt)> _mixPriority = new();
    private const double MixPriorityMaxSeconds = 900;

    private void ApplyMixPriority(Unit u, double now)
    {
        if (!MixCompletedMatchPriority)
        {
            u.MixPrioritySince = null;
            u.MixWinnerRoom = 0;
            u.MixWinnerUntil = 0;
            return;
        }
        if (u.World != 23 || u.Pair || u.CustomRoomId > 0 || u.Remote != null) return;
        var key = RetryIdentity(u);
        if (!_mixPriority.TryGetValue(key, out var priority))
            priority = (u.Created, now, double.NegativeInfinity);
        _mixPriority[key] = (priority.Since, now, priority.RoomAt);
        u.MixPrioritySince = Math.Max(priority.Since, now - MixPriorityMaxSeconds);
        ApplyMixWinner(u, now);
        if (_mixPriority.Count > RetryStateMax)
            _mixPriority.Remove(_mixPriority.MinBy(x => x.Value.Seen).Key);
    }

    private void MixRoomCompleted(uint room, double now)
    {
        if (!MixCompletedMatchPriority || _roomOutcome.TryGetValue(room, out var old) && old.Reason == "played") return;
        var track = _rooms.GetValueOrDefault(room) ?? _retryEndedRooms.GetValueOrDefault(room);
        if (track?.Room.World != 23 || track.Room.Humans != 4 ||
            track.Room.Clients.Count != 4 || track.Room.Clients.Any(c => !Unit.IsHuman(c.Client))) return;
        foreach (var unit in track.Units.Where(u => u.Remote == null && u.CustomRoomId == 0))
        {
            var key = RetryIdentity(unit);
            if (_mixPriority.TryGetValue(key, out var previous) && previous.RoomAt >= track.Room.At) continue;
            _mixPriority[key] = (now, now, track.Room.At);
            foreach (var waiting in _queue.Where(u => u.Remote == null && RetryIdentity(u) == key))
                waiting.MixPrioritySince = now;
        }
    }

    private void PruneMixPriority(double now)
    {
        PruneMixWinners(now);
        foreach (var key in _mixPriority.Where(x => now - x.Value.Seen > 3600).Select(x => x.Key).ToArray())
            _mixPriority.Remove(key);
        foreach (var unit in _queue.Where(u => u.MixPrioritySince != null))
            ApplyMixPriority(unit, now);
    }
}
