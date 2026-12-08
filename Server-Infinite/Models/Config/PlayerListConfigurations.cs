namespace ServerInfinite.Models.Config;

/// <summary>
/// [exvs2-lobbies 2026-11-18] Public read-only player list (GET /players) for launchers and the web UI server browser.
/// The reply never includes card ids, access codes, chip ids, pilot ids, serials, node ids, IPs, ports, loc_id,
/// prefecture, NAT, adapter names, SSIDs, MACs or exact RTT. With Security.AccessMode = PublicMatchmaker the
/// internet may reach exactly <c>/players</c> (not sub-paths) when <see cref="PublicPlayerList"/> is on.
/// </summary>
public class PlayerListConfigurations
{
    /// <summary>Serve GET /players. false = 404 (and the path stays LAN-only like the WebUI).</summary>
    public bool PublicPlayerList { get; set; } = true;

    /// <summary>The list is built at most once per this many seconds; repeated requests get the cached reply.</summary>
    public int CacheSeconds { get; set; } = 5;

    /// <summary>Per source IP token bucket for /players (0 = off).</summary>
    public int RequestsPerMinute { get; set; } = 60;
    public int Burst { get; set; } = 20;

    /// <summary>A card-server presence report is dropped if it is older than this (seconds).</summary>
    public double PresenceTtlSeconds { get; set; } = 90;

    /// <summary>How often the card server re-sends presence for cards still thought to be in.</summary>
    public double HeartbeatSeconds { get; set; } = 30;

    /// <summary>Stop heartbeating a card this many seconds after its last LoadCard / game request.</summary>
    public double IdleAfterSeconds { get; set; } = 600;

    /// <summary>[2026-12-08 presence] A cab waiting for a match in practice is not in the queue between two searches. GET /players
    /// keeps it listed as searching for this many seconds after its last search (0 = off). Display only: matching and /status
    /// counts don't change.</summary>
    public double SearchHoldSeconds { get; set; } = 120;

    /// <summary>[2026-12-08 presence] List today's public custom rooms in GET /players (no codes) so Clients can show and join them.</summary>
    public bool ListPublicRooms { get; set; } = true;

    /// <summary>Hard cap on rows in GET /players (searching, then in a match, then idle).</summary>
    public int MaxPlayers { get; set; } = 200;

    /// <summary>Version text in the reply. Empty = the built-in matchmaker version.</summary>
    public string Version { get; set; } = "";

    /// <summary>[2026-11-19] Game version this card server reports with presence. Empty = "IB-1.13-b106547" (IB 1.13
    /// build 106547 from the test menu; the game's own m_GameVersion from replay/result data isn't read yet).</summary>
    public string GameVersion { get; set; } = "";

    /// <summary>Optional JSON file written by the local relay (connection + quality only). Empty = not used.</summary>
    public string RelayStatusFile { get; set; } = "";

    /// <summary>Card-server file of per-card "hide me from the player list" choices.</summary>
    public string HiddenFile { get; set; } = "playerlist_hidden.json";

    /// <summary>
    /// [2026-11-21] Path to the Auto-region lookup file (start-end,CC or cidr,CC / region). Empty means
    /// Data/geoip-regions.txt next to the server binary, produced by tools/update-dbip-geoip.py from DB-IP
    /// Country Lite (not committed; see NOTICE and docs/REGIONS.md). If the file is missing, Auto cannot be
    /// detected (no chip, not the server's region). Addresses are never written out.
    /// </summary>
    public string GeoIpFile { get; set; } = "";
}
