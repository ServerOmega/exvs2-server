namespace ServerInfinite.Matchmaking;

public sealed partial class Matchmaker
{
    /// <summary>Try every currently available full-human room before soft waits or any CPU fill.
    /// Off for an unconfigured engine; OnlineMatching enables this policy by default.</summary>
    public bool MinimizeHumanWait { get; set; }

    private bool _humanFirstPass;
    private bool _humanFirstRelax;
    private bool _humanFirstFailedPairs;

    private bool HumanFirstEligible(Unit u, double now)
    {
        if (!RetryAdmissionReady(u, now)) return false;
        if (MinimizeHumanWait && now - u.Created > u.Timeout && !InPracticeBattle(u)) return false;
        if (!_humanFirstPass) return true;
        if (!u.Clients.All(Unit.IsHuman) || u.Room != null || u.Reserved != null ||
            NetcodeGateOf(u) != NetcodeRefusal.None) return false;
        if (u.Remote != null) return u.Remote.ExpiresAt > now;
        if (now - u.LastSeen > StaleAfter || u.SeenByNode.Values.Any(seen => now - seen > StaleAfter)) return false;
        if (CardIn == null) return true;
        try { return u.AmIds.All(am => PartnerEvidence(u, am) != null || CardIn(am, now) != false); }
        catch (Exception ex)
        {
            Warn?.Invoke($"human-first: card presence lookup failed: {ex.GetType().Name}");
            return false;
        }
    }

    private void RunHumanFirst(double now)
    {
        if (!MinimizeHumanWait || _humanFirstPass || _qualityFallbackPass || _failedPairFallbackPass) return;
        // Reuse the same local/federated matcher. No speculative rooms, ghost tickets or weakened hard checks.
        _humanFirstPass = true;
        try
        {
            TryMatch(now); // Prefer rooms already satisfying normal quality/class/relationship policy.
            _humanFirstRelax = true;
            TryMatch(now); // Do not wait for hypothetical better humans when a full room exists now.
            if (FailedPairsPending())
            {
                _humanFirstFailedPairs = true;
                TryMatch(now); // Relationship avoidance is soft, but alternatives were searched first.
            }
        }
        finally
        {
            _humanFirstPass = false;
            _humanFirstRelax = false;
            _humanFirstFailedPairs = false;
        }
    }

    private void NoteHumanFirst(IReadOnlyList<Unit> units)
    {
        if (!_humanFirstRelax) return;
        Log?.Invoke($"human-first: full human room ready; bypassed soft waits (units={units.Count}, humans={units.Sum(u => u.Humans.Count())})");
    }

    private bool HumanRoomPendingElsewhere(Unit anchor, double now)
    {
        if (!MinimizeHumanWait || !FedEnabled || _humanFirstPass || !anchor.Clients.All(Unit.IsHuman)) return false;
        var oldPass = _humanFirstPass; var oldRelax = _humanFirstRelax; var oldPairs = _humanFirstFailedPairs;
        _humanFirstPass = _humanFirstRelax = _humanFirstFailedPairs = true;
        try
        {
            // A live full-human room may be waiting for its elected host's reserve request.
            // Do not steal its local humans for CPU fill while that host's actual tickets remain joinable.
            var candidates = _queue.Concat(_remote.Values).Where(u => !ReferenceEquals(u, anchor) &&
                HumanFirstEligible(u, now) && !PastFailureHeld(u, now) && !Lagging(u, now) &&
                (u.Remote == null ? !(u.CustomRoomId > 0 && IsForwarded(u, now)) :
                    !IsRemoteBenched(u, now) && !InOfferBackoff(u, now) && (FedReach?.Invoke(u.Remote.Home) ?? true)) &&
                Compatible(anchor, u, now, ignoreSoft: true)).Take(PoolMax).ToList();
            var needed = anchor.OneOnOne || anchor.Pair ? 2 : 4;
            foreach (var count in Enumerable.Range(1, Math.Min(needed - 1, candidates.Count)))
                foreach (var rest in Combinations(candidates, count))
                {
                    var all = new List<Unit> { anchor }; all.AddRange(rest);
                    if (all.Sum(u => u.Slots) != needed || !all.Any(u => u.Remote != null)) continue;
                    if (!RoomLinksAllowed(all, now)) continue;
                    var compatible = true;
                    for (var i = 0; i < all.Count && compatible; i++)
                        for (var j = i + 1; j < all.Count && compatible; j++)
                            compatible = Compatible(all[i], all[j], now, ignoreSoft: true);
                    if (compatible && (needed == 2 || SideSplits(all).Any())) return true;
                }
            return false;
        }
        finally { _humanFirstPass = oldPass; _humanFirstRelax = oldRelax; _humanFirstFailedPairs = oldPairs; }
    }
}
