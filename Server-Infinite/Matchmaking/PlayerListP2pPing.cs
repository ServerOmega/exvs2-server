namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-20 players list P2P ping] The cab-to-cab ping between the viewer and each listed player, answered per viewer on
/// <c>POST /tag/players/filtered</c> (X-Tag-Secret) next to the filter note, never on the public GET /players (which is shared and
/// cached for everyone). A row carries the fresh measured sample on file for the pair when there is one; otherwise an estimate
/// (the viewer's ping to this server + the listed player's ping to it, the same sum matchmaking uses for two players on one
/// server) when both pings to this server are known. Players are named the way the public list already names them
/// (name, profileKey): no ids, no addresses.
/// </summary>
public static class PlayerListP2pPing
{
    public sealed record Entry(string? Name, string? ProfileKey, int Ms, bool Measured, int? AgeSeconds);

    public const int MaxEntries = 200;

    /// <summary>The viewer's ping to this server, as GET /players shows it for them (null = not measured).</summary>
    public static int? ServerRttOf(uint pilot, ConnectionFilterService? conn, double now)
    {
        if (conn?.Presence.MeasuredLink is null || pilot == 0) return null;
        try
        {
            var m = conn.Presence.MeasuredLink(pilot, now);
            return m is { Bars: > 0, RttMs: double r } && r is >= 0 and <= 5000 ? (int)Math.Round(r) : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>One entry per listed player with a known P2P ping to the viewer. Empty when nothing is known.</summary>
    /// <param name="measured">Fresh measured sample between two pilots: (rtt ms, age seconds), or null.</param>
    /// <param name="viewerServerRtt">The viewer's ping to this server in ms, or null.</param>
    public static IReadOnlyList<Entry> Build(uint viewer, IReadOnlyList<PlayerListRow> rows,
        Func<uint, uint, (double RttMs, double AgeSeconds)?> measured, int? viewerServerRtt)
    {
        var result = new List<Entry>();
        if (viewer == 0) return result;
        // the viewer's own row shows the same ping to this server; use it when the probe lookup had none
        viewerServerRtt ??= rows.FirstOrDefault(r => r.PilotId == viewer)?.RttMs;
        foreach (var r in rows)
        {
            if (result.Count >= MaxEntries) break;
            if (r.PilotId == 0 || r.PilotId == viewer) continue;
            if (r.Name is null && r.ProfileKey is null) continue;
            if (measured(viewer, r.PilotId) is { } m)
            {
                result.Add(new Entry(r.Name, r.ProfileKey, Clamp(m.RttMs), true, (int)Math.Round(Math.Max(0, m.AgeSeconds))));
                continue;
            }
            if (viewerServerRtt is int v && r.RttMs is int o)
                result.Add(new Entry(r.Name, r.ProfileKey, Clamp(v + o), false, null));
        }
        return result;
    }

    private static int Clamp(double ms) => (int)Math.Clamp(Math.Round(ms), 0, 5000);
}
