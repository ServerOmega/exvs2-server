namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-10 team hold] A paired team (two cabs searching together) whose room did not start (its seat never showed up, or the room
/// failed: re-entries within <see cref="RoomFailSeconds"/>) is not sent to other servers for <see cref="TeamCrossHoldSeconds"/>: it is not
/// exported as a ticket, not put into a cross-server offer from here and a peer's reserve for it is refused. It still matches on its own
/// server at once and keeps searching (no CPU fill, no 1v1 merging, waiting practice as before), so nobody waits for the hold. The memory
/// is per cab (serial + public address, like the bench), so it follows the team when a new credit gives its cabs new node ids.
/// Before: one team whose partner never showed up was dropped on one server and then offered to other servers again and again, each
/// time into a room that did not start (Dec 10).
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>Seconds a paired team is kept off other servers after a room that did not start (0 = off). Off here (tests); config default 30.</summary>
    public double TeamCrossHoldSeconds { get; set; }

    /// <summary>Cab key (<see cref="StatusKey"/>) -> until when its team is not sent to other servers.</summary>
    private readonly Dictionary<string, double> _teamCrossHold = new();

    /// <summary>Teams held so far (diagnostics / tests).</summary>
    public int TeamCrossHoldCount { get; private set; }

    /// <summary>Under _gate: this local team's room did not start.</summary>
    private void NoteTeamFail(Unit u, double now, string why)
    {
        if (TeamCrossHoldSeconds <= 0 || u.Remote != null || u.Slots < 2) return;
        var humans = u.Humans.ToList();
        if (humans.Count < 2) return;
        if (_teamCrossHold.Count > 256)
            foreach (var k in _teamCrossHold.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) _teamCrossHold.Remove(k);
        var fresh = !humans.Any(c => _teamCrossHold.TryGetValue(StatusKey(c), out var until) && until > now);
        foreach (var c in humans) _teamCrossHold[StatusKey(c)] = now + TeamCrossHoldSeconds;
        if (!fresh) return;
        TeamCrossHoldCount++;
        Log?.Invoke($"TEAM-HOLD nodes=[{string.Join(",", u.NodeIds)}] apply={u.ApplyId}: {why}; not sent to other servers for " +
                    $"{TeamCrossHoldSeconds:0}s (it still matches here)");
    }

    /// <summary>Under _gate: a local team that is kept off other servers right now.</summary>
    private bool TeamCrossHeld(Unit u, double now)
    {
        if (_teamCrossHold.Count == 0 || u.Slots < 2 || u.Remote != null) return false;
        return u.Humans.Any(c => _teamCrossHold.TryGetValue(StatusKey(c), out var until) && until > now);
    }
}
