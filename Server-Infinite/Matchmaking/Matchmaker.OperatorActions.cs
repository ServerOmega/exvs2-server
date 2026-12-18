namespace ServerInfinite.Matchmaking;

public sealed partial class Matchmaker
{
    /// <summary>
    /// [2026-12-17 operator player list] An operator stops a player's matchmaking search. Only a search that hasn't
    /// formed a room is touched (a room or a battle in progress is never broken). The cab's next poll gets
    /// MatchCanceled, the same answer as a search timeout, so the game handles it normally. A team search ends for the
    /// whole team. One pass over the queue under the existing lock; only runs when an operator clicks the button.
    /// </summary>
    public bool OperatorCancelSearch(uint amId, double now)
    {
        if (amId == 0) return false;
        lock (_gate)
        {
            var t = _queue.FirstOrDefault(u => u.Room == null && u.Humans.Any(c => AmOf(u, c) == amId));
            if (t is null) return false;
            Drop(t, now, reason: "operator cancel");
            return true;
        }
    }
}
