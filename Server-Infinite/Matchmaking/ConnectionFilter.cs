namespace ServerInfinite.Matchmaking;

/// <summary>Link kind used for filtering. Ordered worst → best so a team's effective kind is its minimum.</summary>
public enum LinkKind { Wifi = 0, Unknown = 1, Wired = 2 }

/// <summary>A player's connection filter (who they agree to be matched with).</summary>
public enum ConnPref { Anyone = 0, WiredOrUnknown = 1, WiredOnly = 2 }

/// <summary>Server-side probe verdict for a session.</summary>
public enum ProbeVerdict { None = 0, Pending = 1, WiredLike = 2, WirelessLike = 3 }

/// <summary>The kind the matchmaker filters on (after probe verification) and the player's own filter.</summary>
public readonly record struct PlayerConn(LinkKind Kind, ConnPref Pref)
{
    public static readonly PlayerConn Default = new(LinkKind.Unknown, ConnPref.Anyone);

    /// <summary>[2026-11-20 quality] Connection bars from this server's probes: 1–5, 0 = not measured.</summary>
    public int Bars { get; init; }
    /// <summary>[2026-11-20 quality] The player's "minimum bars" filter: 0 = any, else 1–5 (the other side must have at least this).</summary>
    public int MinBars { get; init; }
    /// <summary>[2026-11-20 quality] Median RTT to this matchmaker (null = not measured).</summary>
    public double? RttMs { get; init; }
    /// <summary>[2026-11-20 quality] "Never widen my search": the player keeps their bars filter however
    /// long they search. [2026-11-22 batch] It no longer freezes the connection type: "Wired first" still opens up to
    /// Wi-Fi on the normal schedule; only <see cref="StrictWired"/> keeps wired-only for good.
    /// [2026-12-22] "Same region only" stays on by itself; it does not need this tick.</summary>
    public bool NoWiden { get; init; }
    /// <summary>[2026-11-22] "Wired only, no Wi-Fi ever": a Wired only filter that never widens (the bars filter
    /// still widens as usual unless <see cref="NoWiden"/>). "Same region only" stays on either way.</summary>
    public bool StrictWired { get; init; }
    /// <summary>[2026-11-20 player region] The region this side matches as (the player's own tag: Auto from the
    /// Client's public IP, a manual pick, or None); null = None / not set / a team of mixed regions, which counts
    /// as "any".</summary>
    public string? Region { get; init; }
    /// <summary>[2026-11-20 player region] "Same region only". [2026-12-22] Kept in every matching pass, including
    /// widening, the human-first relaxed pass, the quality fallback, and cross-server matching. Independent of
    /// <see cref="NoWiden"/>.</summary>
    public bool SameRegion { get; init; }
    /// <summary>[2026-11-22] The word players see when it differs from <see cref="Kind"/> (null = same as Kind). See
    /// <see cref="ConnectionFilter.Shown"/>.</summary>
    public LinkKind? ShownKind { get; init; }
    /// <summary>[2026-11-22] The word shown on the player list / room view (not what the filter matches on).</summary>
    public LinkKind Shown => ShownKind ?? Kind;
    /// <summary>[2026-12-18 max P2P ping] The player's "max P2P ping" in ms (80 / 120 / 160 / 200; 0 = Any, also for old
    /// Clients that never send it). Raw choice; the matchmaker widens it with the search's own wait.</summary>
    public int MaxP2pMs { get; init; }
    /// <summary>[2026-12-20 bars + P2P] The player's minimum bars exactly as chosen (0 = Any), even on a server whose bars filter is
    /// off (<see cref="MinBars"/> is then 0). The cab-to-cab ping limit follows this choice.</summary>
    public int ChosenMinBars { get; init; }
    /// <summary>[2026-12-19 lag separation] The player's "Avoid laggy players" choice: 0 = off (old Clients), 1 = on (kept apart from a
    /// player they lagged with for the hold, then allowed if that is the only room), 2 = always (kept apart for the whole search).</summary>
    public int AvoidLag { get; init; }
    /// <summary>[2026-12-20 VPN tag] This side's game traffic goes through a VPN, as its Client said. A team counts as a VPN when any
    /// member is on one.</summary>
    public bool Vpn { get; init; }
    /// <summary>[2026-12-20 VPN filter] "Exclude VPN users": never matched with a side on a VPN. Strict, like <see cref="StrictWired"/>:
    /// widening, the relaxed pass and the wait fallback never loosen it. A team excludes VPNs when any member does.</summary>
    public bool ExcludeVpn { get; init; }
}

/// <summary>
/// [exvs2-lobbies 2026-11-20] Connection filter rules (ONLINE_MATCHMAKING.md "Connection filter").
/// Symmetric: a pair may meet only if each side's filter allows the other side's effective kind.
/// A team (or any multi-cabinet unit) counts as its worst member and its strictest member's filter.
/// </summary>
public static class ConnectionFilter
{
    public static LinkKind ParseKind(string? s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "wired" => LinkKind.Wired,
        "wifi" => LinkKind.Wifi,
        _ => LinkKind.Unknown,
    };

    public static ConnPref ParsePref(string? s) => (s ?? "").Trim().ToLowerInvariant().Replace("_", "-").Replace(" ", "-") switch
    {
        "wired-or-unknown" or "wiredorunknown" or "no-wifi" => ConnPref.WiredOrUnknown,
        "wired-only" or "wiredonly" or "wired" => ConnPref.WiredOnly,
        _ => ConnPref.Anyone,
    };

    public static string Name(LinkKind k) => k switch { LinkKind.Wired => "wired", LinkKind.Wifi => "wifi", _ => "unknown" };

    public static string Name(ConnPref p) => p switch
    {
        ConnPref.WiredOrUnknown => "wired-or-unknown",
        ConnPref.WiredOnly => "wired-only",
        _ => "anyone",
    };

    public static string Name(ProbeVerdict v) => v switch
    {
        ProbeVerdict.Pending => "checking",
        ProbeVerdict.WiredLike => "stable",
        ProbeVerdict.WirelessLike => "wireless-like",
        _ => "none",
    };

    public static bool Allows(ConnPref pref, LinkKind other) => pref switch
    {
        ConnPref.WiredOrUnknown => other != LinkKind.Wifi,
        ConnPref.WiredOnly => other == LinkKind.Wired,
        _ => true,
    };

    public static bool PairAllowed(PlayerConn a, PlayerConn b) => Allows(a.Pref, b.Kind) && Allows(b.Pref, a.Kind) && VpnAllowed(a, b);

    /// <summary>[2026-12-20 VPN filter] Neither side excludes VPN users while the other side is on a VPN.</summary>
    public static bool VpnAllowed(PlayerConn a, PlayerConn b) => !(a.ExcludeVpn && b.Vpn) && !(b.ExcludeVpn && a.Vpn);

    /// <summary>
    /// What the matchmaker filters on. Only "wired" can be changed by the probes (a client can claim to be wired; it
    /// can't make a Wi-Fi link look stable). Wi-Fi and unknown are taken as reported (claiming worse only hurts the claimer).
    /// </summary>
    public static LinkKind Effective(LinkKind reported, ProbeVerdict verdict, bool requireVerified)
    {
        if (reported != LinkKind.Wired) return reported;
        return verdict switch
        {
            ProbeVerdict.WirelessLike => LinkKind.Unknown,
            ProbeVerdict.WiredLike => LinkKind.Wired,
            _ => requireVerified ? LinkKind.Unknown : LinkKind.Wired,
        };
    }

    /// <summary>
    /// [2026-11-22] The word shown to players. The badge says what the player's Client detected from the adapter its
    /// game traffic goes out of; this server's probes can only take "wired" down to unknown when they measure a
    /// wireless-like link. While the probes have no verdict yet (none / still checking) a reported "wired" is shown
    /// as wired: the filter still waits for the verdict when RequireVerifiedWired is on (see <see cref="Effective"/>),
    /// but the list no longer shows a real wired player as Unknown for the first 10+ s or while probes can't run.
    /// </summary>
    public static LinkKind Shown(LinkKind reported, ProbeVerdict verdict) =>
        reported == LinkKind.Wired && verdict == ProbeVerdict.WirelessLike ? LinkKind.Unknown : reported;

    /// <summary>
    /// A unit (team) as one side: its worst human's kind, bars and RTT and its strictest human's filters. Each member's
    /// filter is first loosened by <paramref name="widenLevel"/>, so a team widens together. [2026-11-22 batch] "Never
    /// widen" keeps a member's bars filter; the connection type widens for everyone except a member with
    /// "Wired only, no Wi-Fi ever" (StrictWired). [2026-12-22] "Same region only" stays on at every widening level.
    /// An unmeasured member makes the team's bars 0 and RTT unknown.
    /// </summary>
    public static PlayerConn Combine(IEnumerable<PlayerConn> members, int widenLevel = 0, int steps = 0)
    {
        var any = false;
        var kind = LinkKind.Wired;
        var pref = ConnPref.Anyone;
        int bars = 5, minBars = 0;
        double? rtt = 0;
        string? region = null;
        bool mixed = false, same = false, vpn = false, excludeVpn = false;
        foreach (var m in members)
        {
            // [2026-11-20 player region] a team has a region only when every member has the same one; "same region
            // only" holds if any member asked for it, at every widening level and in every relaxed pass.
            if (!any) region = m.Region; else if (region != m.Region) mixed = true;
            if (m.SameRegion) same = true;
            if (m.Vpn) vpn = true;
            if (m.ExcludeVpn) excludeVpn = true;
            any = true;
            if (m.Kind < kind) kind = m.Kind;
            var p = WidenPref(m.Pref, widenLevel, steps);                                      // [2026-11-22 batch] type: always on schedule
            var mb = Widen(ConnPref.Anyone, m.MinBars, m.NoWiden ? 0 : widenLevel, steps).MinBars;   // bars: frozen by never widen
            if (m.StrictWired && m.Pref == ConnPref.WiredOnly) p = ConnPref.WiredOnly;   // [2026-11-22] never widens
            if (p > pref) pref = p;
            if (mb > minBars) minBars = mb;
            if (m.Bars < bars) bars = m.Bars;
            rtt = rtt is null || m.RttMs is null ? null : Math.Max(rtt.Value, m.RttMs.Value);
        }
        return any ? new PlayerConn(kind, pref) { Bars = bars, MinBars = minBars, RttMs = rtt, Region = mixed ? null : region, SameRegion = same, Vpn = vpn, ExcludeVpn = excludeVpn } : PlayerConn.Default;
    }

    /// <summary>[2026-11-20 quality] The filter after <paramref name="level"/> widening steps out of <paramref name="steps"/>:
    /// one level looser per step, dropped entirely at the last step.</summary>
    public static (ConnPref Pref, int MinBars) Widen(ConnPref pref, int minBars, int level, int steps)
    {
        if (level <= 0) return (pref, minBars);
        if (steps > 0 && level >= steps) return (ConnPref.Anyone, 0);
        var p = (ConnPref)Math.Max(0, (int)pref - level);
        var b = minBars <= 0 ? 0 : Math.Max(1, minBars - level);
        return (p, b == 1 ? 0 : b);
    }

    /// <summary>[2026-11-22 batch] The connection-type filter after <paramref name="level"/> steps (ignores never widen).</summary>
    public static ConnPref WidenPref(ConnPref pref, int level, int steps) => Widen(pref, 0, level, steps).Pref;

    /// <summary>Widening steps passed after <paramref name="waited"/> seconds of searching.</summary>
    public static int WidenLevel(double waited, IReadOnlyList<double>? steps)
    {
        if (steps is null) return 0;
        var n = 0;
        foreach (var s in steps) if (s > 0 && waited >= s) n++;
        return n;
    }

    /// <summary>[2026-11-20 quality] Both sides' minimum bars must be met by the other side's bars (0 = unknown fails any minimum).</summary>
    public static bool BarsAllowed(PlayerConn a, PlayerConn b) =>
        (a.MinBars <= 0 || b.Bars >= a.MinBars) && (b.MinBars <= 0 || a.Bars >= b.MinBars);

    /// <summary>[2026-11-20 player region] A side that wants "same region only" meets only the same region; a side
    /// without a region (None, not set, mixed team) is "unknown" and counts as any, both ways. [2026-12-22] This
    /// check is not loosened by widening, never-widen, or a relaxed pass.</summary>
    public static bool RegionAllowed(PlayerConn a, PlayerConn b) =>
        !(a.SameRegion || b.SameRegion) || a.Region is null || b.Region is null || a.Region == b.Region;

    /// <summary>
    /// [2026-11-20 quality] Connection bars (1–5) from this server's own probe numbers; 0 when there is no verdict yet.
    /// Start from the median RTT to the matchmaker, take off bars for jitter and loss, cap wireless-like links (and links
    /// the Client reports as Wi-Fi). A Client can only make its numbers worse, never better.
    /// </summary>
    public static int Bars(LinkStats st, LinkKind reported, ServerInfinite.Models.Config.ConnectionBarsConfigurations o)
    {
        if (st.Verdict is ProbeVerdict.None or ProbeVerdict.Pending || st.Answered == 0) return 0;
        var r = st.RttMs;
        var bars = r <= o.Rtt5Ms ? 5 : r <= o.Rtt4Ms ? 4 : r <= o.Rtt3Ms ? 3 : r <= o.Rtt2Ms ? 2 : 1;
        if (st.JitterMs > o.JitterMinus2Ms) bars -= 2; else if (st.JitterMs > o.JitterMinus1Ms) bars -= 1;
        if (st.LossPercent > o.LossMinus2Percent) bars -= 2; else if (st.LossPercent > o.LossMinus1Percent) bars -= 1;
        if (st.Verdict == ProbeVerdict.WirelessLike) bars = Math.Min(bars, Math.Clamp(o.WirelessLikeCap, 1, 5));
        if (reported == LinkKind.Wifi) bars = Math.Min(bars, Math.Clamp(o.WifiCap, 1, 5));
        return Math.Clamp(bars, 1, 5);
    }

    public static int CleanMinBars(int? v) => v is >= 2 and <= 5 ? v.Value : 0;

    /// <summary>[2026-12-18 max P2P ping] The choices a player may pick, strictest first (0 = Any).</summary>
    public static readonly int[] MaxP2pChoices = { 80, 120, 160, 200 };

    /// <summary>[2026-12-18 max P2P ping] One of <see cref="MaxP2pChoices"/>; anything else (omitted, 0, odd values) = 0 (Any).</summary>
    /// <summary>[2026-12-20 bars + P2P] Cab-to-cab ping limit (ms) for a minimum-bars choice, from the pair-bar thresholds
    /// (<see cref="Matchmaker.PairBarsRttMs"/>: 5 bars 80, 4 bars 160, 3 bars 260, 2 bars 400 ms by default). 0 / Any = no limit.</summary>
    public static int BarsP2pLimitMs(int minBars, IReadOnlyList<double>? pairBarsRttMs)
    {
        if (minBars is < 2 or > 5 || pairBarsRttMs is null || pairBarsRttMs.Count < 4) return 0;
        var ms = pairBarsRttMs[5 - minBars];
        return ms > 0 && double.IsFinite(ms) ? (int)Math.Round(ms) : 0;
    }

    public static int CleanMaxP2pMs(int? v) => v is int x && Array.IndexOf(MaxP2pChoices, x) >= 0 ? x : 0;

    /// <summary>[2026-12-18 max P2P ping] The limit after <paramref name="level"/> widening steps out of <paramref name="steps"/>:
    /// one choice looser per step (80 → 120 → 160 → 200 → Any), dropped entirely at the last step.</summary>
    public static int WidenMaxP2p(int ms, int level, int steps)
    {
        ms = CleanMaxP2pMs(ms);
        if (ms <= 0 || level <= 0) return ms;
        if (steps > 0 && level >= steps) return 0;
        var i = Array.IndexOf(MaxP2pChoices, ms) + level;
        return i < MaxP2pChoices.Length ? MaxP2pChoices[i] : 0;
    }

    /// <summary>[2026-12-19 lag separation] "on" = 1, "always" = 2; omitted / "off" / anything else = 0.</summary>
    public static int ParseAvoidLag(string? s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "on" => 1,
        "always" => 2,
        _ => 0,
    };

    public static string AvoidLagName(int v) => v switch { 1 => "on", 2 => "always", _ => "off" };
}
