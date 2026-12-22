namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-15 player list filter note] Which listed players a viewer can't be matched with because of THEIR connection filters
/// (connection type, minimum bars, same region only). Answered per viewer on <c>POST /tag/players/filtered</c> (X-Tag-Secret), never on the
/// public GET /players, so other players' filters are not readable by anyone who can read the list. The reply names players the way the
/// public list already does (name, profileKey) and nothing else: no filter values, no ids, no addresses.
/// Same rules as the pair check (<see cref="ConnectionFilter"/>), looking only at the other player's side, with their search widening
/// applied (a search that has widened no longer blocks on connection type or bars). "Same region only" still blocks after widening.
/// </summary>
public static class PlayerFilterNote
{
    public sealed record Entry(string? Name, string? ProfileKey);

    /// <summary>
    /// The listed players the viewer is kept apart from by their filters. Null = no answer: the connection filter is off here, or the
    /// viewer has no fresh presence. The viewer's own filter is not looked at.
    /// </summary>
    /// <param name="search">A player's search state (seconds waited, widening level, steps) while they search, else null.</param>
    public static IReadOnlyList<Entry>? Blocked(uint viewer, IReadOnlyList<PlayerListRow> rows, ConnectionFilterService conn,
        Func<uint, double, (double Waited, int Level, int Steps)?> search, double now)
    {
        if (viewer == 0 || !conn.Options.Enabled) return null;
        if (conn.Presence.PrefsOf(viewer, now, conn.PresenceTtl) is null) return null;
        var v = conn.Lookup(viewer, now);
        var vs = conn.Status(viewer, now);
        // a wired claim the server hasn't checked yet is not "unknown" yet: no verdict, so no claim
        var wiredPending = vs.Reported == "wired" && vs.Effective == "unknown" && vs.Probe is "none" or "checking";
        var result = new List<Entry>();
        foreach (var r in rows)
        {
            if (r.PilotId == 0 || r.PilotId == viewer) continue;
            var other = conn.Lookup(r.PilotId, now);
            if (search(r.PilotId, now) is { } s) other = ConnectionFilter.Combine(new[] { other }, s.Level, s.Steps);
            if (Blocks(v, other, wiredPending)) result.Add(new Entry(r.Name, r.ProfileKey));
        }
        return result;
    }

    /// <summary>True when <paramref name="other"/>'s filters (as they are now) turn the viewer away. Anything not measured yet never counts.</summary>
    public static bool Blocks(PlayerConn viewer, PlayerConn other, bool viewerWiredPending = false)
    {
        if (!viewerWiredPending && !ConnectionFilter.Allows(other.Pref, viewer.Kind)) return true;
        if (other.MinBars > 0 && viewer.Bars > 0 && viewer.Bars < other.MinBars) return true;
        if (other.SameRegion && viewer.Region is not null && other.Region is not null && viewer.Region != other.Region) return true;
        if (other.ExcludeVpn && viewer.Vpn) return true;   // [2026-12-20 VPN filter] they exclude VPN users and the viewer is on a VPN
        return false;
    }
}
