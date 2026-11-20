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

    public static bool PairAllowed(PlayerConn a, PlayerConn b) => Allows(a.Pref, b.Kind) && Allows(b.Pref, a.Kind);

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

    public static PlayerConn Combine(IEnumerable<PlayerConn> members)
    {
        var any = false;
        var kind = LinkKind.Wired;
        var pref = ConnPref.Anyone;
        foreach (var m in members)
        {
            any = true;
            if (m.Kind < kind) kind = m.Kind;
            if (m.Pref > pref) pref = m.Pref;
        }
        return any ? new PlayerConn(kind, pref) : PlayerConn.Default;
    }
}
