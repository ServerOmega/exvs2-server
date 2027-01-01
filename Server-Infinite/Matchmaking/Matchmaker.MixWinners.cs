namespace ServerInfinite.Matchmaking;

public sealed partial class Matchmaker
{
    private sealed record MixWin(uint Room, string[] Players, double At, double Until)
    {
        public bool Consumed { get; set; }
    }

    private readonly Dictionary<uint, MixWin> _mixWins = new();
    private readonly Dictionary<string, MixWin> _mixWinByIdentity = new();
    private readonly Dictionary<string, double> _mixLastAdmission = new();

    private void ObserveMixWinner(uint room, double now)
    {
        if (!MixCompletedMatchPriority || !_shared.TryGetValue(room, out var shared)) return;
        var view = _curRooms.GetValueOrDefault(room) ?? _retryEndedViews.GetValueOrDefault(room);
        var track = _rooms.GetValueOrDefault(room) ?? _retryEndedRooms.GetValueOrDefault(room);
        if (view?.World != 23 || view.Seats.Count != 4 || view.Seats.Any(s => !s.Human) ||
            track == null || _mixWins.TryGetValue(room, out var previous) && previous.Consumed) return;
        var reports = view.Seats.Where(s => s.PilotKey != null && shared.Reports.ContainsKey(s.PilotKey))
            .Select(s => (Seat: s, Win: Bo(shared.Reports[s.PilotKey!]["win"]))).Where(r => r.Win != null).ToArray();
        var positive = reports.Where(r => r.Win == true).Select(r => r.Seat.Group).Distinct().ToArray();
        if (view.EndReason == "drop" || view.Seats.Any(s => s.Dropped) || positive.Length > 1 ||
            positive.Length == 1 && reports.Any(r => r.Seat.Group == positive[0] && r.Win == false))
        {
            _mixWins[room] = new(room, Array.Empty<string>(), now, now + 90) { Consumed = true };
            InvalidateMixWinner(room);
            PruneMixWinners(now);
            return;
        }
        if (positive.Length != 1) return; // A losing report alone is not a confirmed winner or draw.
        var players = view.Seats.Where(s => s.Group == positive[0]).Select(s => s.PilotKey).OfType<string>().ToArray();
        if (players.Length != 2 || players.Distinct().Count() != 2) return;
        if (!_mixWins.TryGetValue(room, out var winner))
            _mixWins[room] = winner = new(room, players, now, now + 90);
        foreach (var unit in track.Units.Where(u => u.Remote == null && u.AmIds.Any(am => players.Contains(SeatPilotKey(room, am)))))
        {
            var identity = RetryIdentity(unit);
            if (_mixLastAdmission.GetValueOrDefault(identity, double.NegativeInfinity) > track.Room.At) continue;
            _mixWinByIdentity[identity] = winner;
        }
        if (_mixWins.Count > RoomTrackMax)
            _mixWins.Remove(_mixWins.MinBy(x => x.Value.At).Key);
        foreach (var key in _mixWinByIdentity.OrderBy(x => x.Value.At).Take(Math.Max(0, _mixWinByIdentity.Count - RetryStateMax)).Select(x => x.Key).ToArray())
            _mixWinByIdentity.Remove(key);
        foreach (var unit in _queue.Where(u => u.Remote == null)) ApplyMixWinner(unit, now);
    }

    private void ApplyMixWinner(Unit unit, double now)
    {
        unit.MixWinnerRoom = 0;
        unit.MixWinnerUntil = 0;
        if (!MixCompletedMatchPriority || !_mixWinByIdentity.TryGetValue(RetryIdentity(unit), out var winner) ||
            winner.Consumed || winner.Until <= now) return;
        unit.MixWinnerRoom = winner.Room;
        unit.MixWinnerUntil = winner.Until;
    }

    private bool MixWinnerPending(double now)
    {
        if (!MixCompletedMatchPriority) return false;
        var available = _queue.Concat(_remote.Values).Where(u => u.World == 23 && u.Room == null &&
            (u.Remote == null || u.Remote.ExpiresAt > now)).ToArray();
        return available.Sum(u => u.Humans.Count()) >= 4 && _mixWins.Values.Any(w => !w.Consumed && now - w.At < 60 &&
            available.Where(u => u.MixWinnerRoom == w.Room && u.MixWinnerUntil > now).Sum(u => u.Humans.Count()) == 1);
    }

    private uint MixWinningRoom(IEnumerable<Unit> units, double now)
    {
        if (!MixCompletedMatchPriority) return 0;
        var all = units.Where(u => u.World == 23 && u.CustomRoomId == 0 && u.Room == null && u.Reserved == null &&
            (u.Remote == null || u.Remote.ExpiresAt > now)).Distinct().ToArray();
        if (all.Sum(u => u.Humans.Count()) <= 4) return 0;
        return all.Where(u => u.MixWinnerRoom != 0 && u.MixWinnerUntil > now)
            .GroupBy(u => u.MixWinnerRoom).Where(g => g.Sum(u => u.Humans.Count()) == 2)
            .OrderBy(g => g.Min(u => u.MixWinnerUntil)).Select(g => g.Key).FirstOrDefault();
    }

    private void ConsumeMixWinner(Unit unit, Room room)
    {
        if (!MixCompletedMatchPriority || unit.Remote != null || room.World != 23 || room.Humans != 4 ||
            unit.CustomRoomId > 0) return;
        var identity = RetryIdentity(unit);
        _mixLastAdmission[identity] = room.At;
        if (_mixWinByIdentity.Remove(identity, out var winner) && winner.Room != room.RoomId)
            winner.Consumed = true;
        unit.MixWinnerRoom = 0;
        unit.MixWinnerUntil = 0;
        if (_mixLastAdmission.Count > RetryStateMax)
            _mixLastAdmission.Remove(_mixLastAdmission.MinBy(x => x.Value).Key);
    }

    private void PruneMixWinners(double now)
    {
        foreach (var room in _mixWins.Where(x => x.Value.Until <= now).Select(x => x.Key).ToArray())
            _mixWins.Remove(room);
        foreach (var key in _mixWinByIdentity.Where(x => x.Value.Until <= now || x.Value.Consumed).Select(x => x.Key).ToArray())
            _mixWinByIdentity.Remove(key);
        foreach (var room in _mixWins.OrderBy(x => x.Value.At).Take(Math.Max(0, _mixWins.Count - RoomTrackMax)).Select(x => x.Key).ToArray())
            _mixWins.Remove(room);
    }

    private void InvalidateMixWinner(uint room)
    {
        if (_mixWins.TryGetValue(room, out var winner)) winner.Consumed = true;
        foreach (var key in _mixWinByIdentity.Where(x => x.Value.Room == room).Select(x => x.Key).ToArray())
            _mixWinByIdentity.Remove(key);
        foreach (var unit in _queue.Where(u => u.MixWinnerRoom == room))
        { unit.MixWinnerRoom = 0; unit.MixWinnerUntil = 0; }
    }
}
