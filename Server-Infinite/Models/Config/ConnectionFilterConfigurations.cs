namespace ServerInfinite.Models.Config;

/// <summary>
/// [exvs2-lobbies 2026-11-20] Optional connection filter (ONLINE_MATCHMAKING.md "Connection filter"). Players pick
/// Anyone / Wired or unknown / Wired only on their Client; the matchmaker honors it both ways. Off by default.
/// </summary>
public class ConnectionFilterConfigurations
{
    /// <summary>Honor players' connection filters when forming rooms. false = everyone may meet (filters are ignored).</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>After a search has waited this many seconds, the filter is dropped for it (0 = never widen).</summary>
    public double WidenAfterSeconds { get; set; } = 0;

    /// <summary>A Client-reported "wired" counts as wired for filtering only once this server's own probes agree
    /// (otherwise it counts as unknown until enough samples). false = trust "wired" until the probes say wireless-like.</summary>
    public bool RequireVerifiedWired { get; set; } = true;

    public LinkProbeConfigurations Probe { get; set; } = new();
}

/// <summary>Server-side link probes (UDP). Thresholds decide when a reported "wired" link looks wireless.</summary>
public class LinkProbeConfigurations
{
    /// <summary>Run the UDP probe service (needs <see cref="Port"/> open for UDP in the firewall).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>UDP port of the probe service on this matchmaker.</summary>
    public int Port { get; set; } = 28091;

    /// <summary>One probe every this many ms per session (5 per second by default).</summary>
    public int IntervalMs { get; set; } = 200;

    /// <summary>Rolling window the verdict is computed over.</summary>
    public double WindowSeconds { get; set; } = 30;

    /// <summary>Answered + lost probes needed in the window before there is any verdict.</summary>
    public int MinSamples { get; set; } = 50;

    /// <summary>A probe not answered within this many ms counts as lost.</summary>
    public int LostAfterMs { get; set; } = 1500;

    /// <summary>Mean absolute difference between consecutive RTTs (RFC 3550 style) above this = wireless-like.</summary>
    public double MaxJitterMs { get; set; } = 5;

    /// <summary>95th percentile RTT minus median RTT above this = wireless-like (Wi-Fi retry / scan spikes).</summary>
    public double MaxSpikeMs { get; set; } = 30;

    /// <summary>Lost probes above this percent = wireless-like.</summary>
    public double MaxLossPercent { get; set; } = 2;

    /// <summary>[2026-11-20] Lost probes count toward the loss limit only once at least this many are lost in the window,
    /// so one or two drops early in a window don't flip a wired link to wireless-like.</summary>
    public int MinLostForVerdict { get; set; } = 3;

    /// <summary>[2026-11-20] HELLO must come from the IP address that reported the presence (the Client itself), so a
    /// helper machine on another network can't answer the probes for a Wi-Fi player. false (default) = any source with the
    /// token. Off by default: networks with several egress IPs (cloud NAT pools, some CGNAT / multi-WAN) send TCP and UDP
    /// from different addresses, and then a real wired player could never verify (seen from the test box on LA).</summary>
    public bool RequireSameIp { get; set; } = false;

    /// <summary>A session with no hello for this long stops being probed and is forgotten.</summary>
    public double SessionIdleSeconds { get; set; } = 60;

    /// <summary>Upper bound on live probe sessions.</summary>
    public int MaxSessions { get; set; } = 2000;
}
