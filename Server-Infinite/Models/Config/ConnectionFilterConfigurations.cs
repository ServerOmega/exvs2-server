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

    /// <summary>[2026-11-20 quality] Widening steps (seconds of a unit's own search). At each step a player's filter loosens
    /// by one level (Wired only → Wired or unknown → Anyone; minimum bars − 1); at the last step it is dropped. Empty =
    /// never widen. A team widens together (its search started together). Default 60 s / 120 s.
    /// Null (omitted) = the default; [0] = never widen. (Null default because the config binder appends array items to a
    /// non-empty default, which would turn [45, 90] into [60, 120, 45, 90].)</summary>
    public double[]? WidenSteps { get; set; }

    public static readonly double[] DefaultWidenSteps = { 60, 120 };

    /// <summary>The steps in use: positive values, ascending; the default when <see cref="WidenSteps"/> is omitted.</summary>
    public double[] Steps() => (WidenSteps ?? DefaultWidenSteps).Where(x => x > 0).OrderBy(x => x).ToArray();

    /// <summary>[2026-11-20 quality] Players may tick "never widen" (keep their filter however long they wait).</summary>
    public bool AllowNeverWiden { get; set; } = true;

    /// <summary>[2026-11-20 player region] Players may pick "same region only" (their own region tag; players with no
    /// region count as any). [2026-12-22] Kept in every matching pass; it does not widen and does not need never-widen.</summary>
    public bool RegionFilter { get; set; } = true;

    /// <summary>[2026-11-20 quality] Connection bars (1–5, like fighting-game signal bars) and the players' "minimum bars"
    /// filter. Bars are computed from this server's own probes, never from what a Client reports.</summary>
    public ConnectionBarsConfigurations Bars { get; set; } = new();

    /// <summary>[2026-11-20 quality] Advanced, server-side: never pair two units whose estimated pair RTT (sum of both
    /// players' measured RTT to this matchmaker) is above this. 0 = off.</summary>
    public double MaxPairRttMs { get; set; } = 0;

    /// <summary>[2026-11-23 ping tiebreak] Among rooms that pass every filter, prefer the lower estimated worst pair ping
    /// (both players' RTT to their matchmaker + the server hop), after all-human / same-flag (ranked: level fairness) and
    /// before queue order. Works whether or not <see cref="Enabled"/> is on, but local RTTs are only measured while the
    /// probes run (Enabled + Probe.Enabled); unknown RTT is neutral.</summary>
    public bool PingTiebreak { get; set; } = true;

    /// <summary>[2026-11-23 ping tiebreak] Bucket width (ms) of the worst pair estimate: rooms in the same bucket keep queue
    /// order, so a few ms never override fairness.</summary>
    public double PingTiebreakBucketMs { get; set; } = 20;

    /// <summary>[2026-11-23 ping tiebreak] A search that has waited this long goes back to plain FIFO (nobody starves for a
    /// better ping). 0 = no cap.</summary>
    public double PingTiebreakMaxWaitSeconds { get; set; } = 30;

    /// <summary>[2026-11-29 ping-aware pairing] Hold back a room whose estimated worst-pair latency is above any member's cap. Each search's cap rises with
    /// its own wait (a long wait cannot pull a fresh player in). Off by default (queue behaviour unchanged). Independent of
    /// <see cref="Enabled"/> and of <see cref="PingTiebreak"/>.</summary>
    public bool PingAwarePairing { get; set; } = false;

    /// <summary>[2026-11-29 ping-aware pairing] Starting cap floor (ms) when a search has just joined. The actual floor is the greater of this and twice the search's own server RTT.</summary>
    public double PingAwareStartMs { get; set; } = 80;

    /// <summary>[2026-11-29 ping-aware pairing] How many ms the cap rises per second of this search's own wait.</summary>
    public double PingAwareRelaxMsPerSecond { get; set; } = 4;

    /// <summary>[2026-11-29 ping-aware pairing] Optional ceiling on the rising cap (ms). 0 = no extra ceiling (the cap
    /// keeps rising until <see cref="PingAwareMaxWaitSeconds"/>).</summary>
    public double PingAwareMaxMs { get; set; } = 0;

    /// <summary>[2026-11-29 ping-aware pairing] Once a search has waited this many seconds, it no longer constrains the room. 0 = never drop.</summary>
    public double PingAwareMaxWaitSeconds { get; set; } = 45;

    /// <summary>[2026-11-29 ping-aware pairing] How long a measured P2P sample from a previous match is reused (seconds).
    /// 0 = do not reuse. Not shown on the operator panel.</summary>
    public double PingAwarePeerTtlSeconds { get; set; } = 1800;

    /// <summary>
    /// [2026-12-13 ping limit] Never put two players in the same room when their MEASURED cab-to-cab ping (the game's own pre-battle check
    /// or a live sample a Client reported, kept for PingAwarePeerTtlSeconds) is over this many ms. The game refuses to start a match when
    /// its pre-battle ping check is over its limit (300 ms unless gameData.blacklistThresholdRtt says otherwise), so such a room can never
    /// start. A margin under that limit. Does not relax with wait; pairs with no measured sample still match. 0 = off. Works with or
    /// without PingAwarePairing.
    /// </summary>
    public double PingHardCapMs { get; set; } = 260;

    /// <summary>
    /// [2026-12-18 max P2P ping] Honor each player's "max P2P ping" choice (Any / 80 / 120 / 160 / 200 ms, sent with presence as
    /// maxP2pPingMs). A room forms only when every human pair's cab-to-cab ping is at or under the stricter of the two players' current
    /// limits. The pair ping is a fresh measured sample (POST /tag/room/peer-rtt, live / pre-battle pings) when one is on file, else the
    /// server estimate (A's RTT + B's RTT + server hop). Unknown pings hold a limited room only for
    /// <see cref="UnknownPingWaitSeconds"/>; after that a hop estimate or the normal matching rules decide. Independent of
    /// <see cref="Enabled"/>. Old Clients never send it (= Any), so turning this on changes nothing for them.
    /// </summary>
    public bool MaxP2pPing { get; set; } = true;

    /// <summary>[2026-12-18 max P2P ping] Seconds of a search's own wait at which its limit loosens one choice (80 → 120 → 160 → 200),
    /// dropped entirely at the last step. Null (omitted) = the default 30 / 45 / 60; [0] = never widen (not recommended: waits are then unbounded).</summary>
    public double[]? MaxP2pPingWidenSteps { get; set; }

    public static readonly double[] DefaultMaxP2pPingWidenSteps = { 30, 45, 60 };

    /// <summary>The max P2P ping steps in use: positive values, ascending; the default when omitted.</summary>
    public double[] MaxP2pSteps() => (MaxP2pPingWidenSteps ?? DefaultMaxP2pPingWidenSteps).Where(x => x > 0).OrderBy(x => x).ToArray();

    /// <summary>[2026-12-18 max P2P ping] POLICY (ServerOmega to decide): true = the 30 s <see cref="QualityFallback"/> does NOT drop
    /// the max P2P ping choice; it is honored until the player's own <see cref="MaxP2pPingWidenSteps"/> drop it (default 60 s).
    /// false = the quality fallback drops it like every other quality limit. Custom / private / friend rooms ignore it either way.</summary>
    public bool MaxP2pPingPastQualityFallback { get; set; } = true;

    /// <summary>[2026-12-21 ping filters] "Never widen my search" with no bars / max P2P ping chosen still keeps every player-to-player
    /// link of the room at or under this (ms; 0 = off).</summary>
    public double NoWidenP2pCeilingMs { get; set; } = 275;

    /// <summary>[2026-12-21 ping filters] A pair whose pre-battle ping was over the refusal threshold (PingHardCapMs, else 300 ms) is kept
    /// apart in every matching pass for this long, and the refused room is released at once (s; 0 = off). Default 60 so players get
    /// back into matching quickly.</summary>
    public double PreBattleRefusalHoldSeconds { get; set; } = 60;

    /// <summary>[2026-12-21 ping filters] While a ping limit is in force, an unknown cab-to-cab ping (no measured sample and no hop
    /// estimate) holds the room only until a searcher has waited this many seconds. After that the hop estimate is used when one
    /// exists, otherwise normal matching rules decide. Default 10. 0 = unknown never blocks.</summary>
    public double UnknownPingWaitSeconds { get; set; } = 10;

    /// <summary>[2026-12-18 max P2P ping] A post-battle peer report (POST /tag/room/peer-rtt) needs at least this many RTT samples behind its p50.</summary>
    public int PeerRttMinSamples { get; set; } = 10;

    /// <summary>[2026-12-18 max P2P ping] A post-battle peer report older than this (its ageSeconds) is dropped.</summary>
    public double PeerRttMaxAgeSeconds { get; set; } = 600;

    /// <summary>[2026-12-19 pair separation] Server-wide, independent of players' choices: when a post-battle report says two players'
    /// cab-to-cab ping was over this many ms, keep them out of the same room for <see cref="PairSeparateCooldownSeconds"/>. Default 290
    /// (a margin under the game's own 300 ms pre-battle limit). 0 = off.</summary>
    public double PairSeparateRttMs { get; set; } = 290;

    /// <summary>[2026-12-19 pair separation] "p50" (default: the battle median, a sustained lag) or "p95" (spikes; falls back to p50 when
    /// the Client sends no p95).</summary>
    public string PairSeparateMetric { get; set; } = "p50";

    /// <summary>[2026-12-19 pair separation] How long a separation lasts, seconds. Default 3600. 0 = off.</summary>
    public double PairSeparateCooldownSeconds { get; set; } = 3600;

    /// <summary>[2026-12-19 lag separation] "Avoid laggy players: on": seconds either side must have searched before a remembered laggy pair
    /// may meet as the only full room (applied in the final quality-fallback pass, so never earlier than QualityFallbackSeconds). Default 30.</summary>
    public double PairSeparateHoldSeconds { get; set; } = 30;

    /// <summary>[2026-12-19 lag separation] POLICY (ServerOmega to decide): players may pick "always" (never in the same room during the
    /// cooldown; the search may time out). false = "always" acts as "on".</summary>
    public bool PairSeparateAllowAlways { get; set; } = true;

    /// <summary>
    /// Once a player has been searching longer than <see cref="QualityFallbackSeconds"/>, and enough hard-compatible
    /// players are searching to fill a room, ignore connection-quality limits for that player: link type (Anyone,
    /// Wired first, Wired only with no Wi-Fi ever, never-widen), minimum bars, a team's weakest link and strictest
    /// filter, region, estimated and measured ping, network realm, and cross-server quality gates. The first pass
    /// still takes a legal better room, so a good connection is not held back. On by default. Well under the 150 s
    /// match timeout. Player-created rooms ignore these limits immediately, with no wait.
    /// </summary>
    public bool QualityFallback { get; set; } = true;

    /// <summary>Seconds. The fallback applies only after a player has been searching longer than this. Default 30. 0 = the next poll after entry.</summary>
    public double QualityFallbackSeconds { get; set; } = 30;

    public LinkProbeConfigurations Probe { get; set; } = new();
}

/// <summary>[2026-11-20 quality] Bar thresholds (ONLINE_MATCHMAKING.md "Connection bars").</summary>
public class ConnectionBarsConfigurations
{
    /// <summary>Honor players' "minimum bars" filter (Any / 3+ / 4+ / 5 only). false = bars are only shown.</summary>
    public bool FilterEnabled { get; set; } = false;
    /// <summary>Show each player's bars (and the measured wired / wifi / unknown word) on GET /players.</summary>
    public bool ShowOnPlayerList { get; set; } = true;
    /// <summary>Median RTT to this matchmaker at or below which a link starts at 5 / 4 / 3 / 2 bars (else 1).</summary>
    public double Rtt5Ms { get; set; } = 40;
    public double Rtt4Ms { get; set; } = 80;
    public double Rtt3Ms { get; set; } = 130;
    public double Rtt2Ms { get; set; } = 200;
    /// <summary>Jitter above these takes off one / two bars.</summary>
    public double JitterMinus1Ms { get; set; } = 4;
    public double JitterMinus2Ms { get; set; } = 10;
    /// <summary>Loss above these takes off one / two bars.</summary>
    public double LossMinus1Percent { get; set; } = 1;
    public double LossMinus2Percent { get; set; } = 3;
    /// <summary>Most bars a link the probes call wireless-like can have.</summary>
    public int WirelessLikeCap { get; set; } = 3;
    /// <summary>Most bars a player whose Client reports Wi-Fi can have (even on a clean Wi-Fi link).</summary>
    public int WifiCap { get; set; } = 4;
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
