namespace ServerInfinite.Models.Config;

/// <summary>
/// [exvs2-lobbies 2026-11-19] Optional: publish this matchmaking server to an EXVS2 master server so it shows up in
/// every Client's server browser (docs/MASTER-SERVER.md). Off by default; nothing is sent while Enabled is false.
/// Only totals are sent (players online / searching / in match, public LMs), never cards, names, codes or secrets.
/// </summary>
public class MasterServerConfigurations
{
    public bool Enabled { get; set; }
    /// <summary>The master's base URL, e.g. "https://master.example.net".</summary>
    public string Url { get; set; } = "";
    /// <summary>Allow http:// master URLs. Off by default. Loopback http is always allowed for a local master.</summary>
    public bool AllowHttp { get; set; }
    /// <summary>[2026-11-20 F1] More masters to publish to (docs/FEDERATION.md F1). Heartbeats go to every master in
    /// parallel; each master issues its own key, read from the file at the same index in <see cref="KeyFiles"/>
    /// (default master_server.N.key). The old <see cref="Url"/> still works and comes first. Null/empty = Url only.</summary>
    public List<string>? Urls { get; set; }
    /// <summary>[2026-11-20 F1] Key file per entry of <see cref="Urls"/>.</summary>
    public List<string>? KeyFiles { get; set; }
    /// <summary>File holding this server's credential ("serverId:key", issued by the master operator). Relative paths
    /// are next to the program. Set from Settings (write-only) or by copying the file the master's "keys add --out" made.</summary>
    public string KeyFile { get; set; } = "master_server.key";
    /// <summary>Name in the server browser. Empty = ServerName.</summary>
    public string PublicName { get; set; } = "";
    public string Region { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>The public base URL players add, e.g. "http://mm.example.net:28080" (this server's matchmaker port).</summary>
    public string PublicEndpoint { get; set; } = "";
    /// <summary>False = keep the registration but stay off the public list.</summary>
    public bool Listed { get; set; } = true;
    /// <summary>Include the relay hub's public LMs (names and seat counts only).</summary>
    public bool ShareLms { get; set; } = true;
    /// <summary>[2026-11-20 card sign-in] Publish the relay hub's public address so players with only the master list can
    /// use it (off by default). Only host, port, the hub key fingerprint and "card sign-in on" are sent; never a token.</summary>
    public bool ShareHub { get; set; }
    /// <summary>The hub's public host name or IP (what players' Relay mode connects to).</summary>
    public string HubHost { get; set; } = "";
    public int HubPort { get; set; } = 48100;
    /// <summary>The hub's key fingerprint (43 chars, printed by the hub at start with --card-signin). Needed to list card sign-in.</summary>
    public string HubKey { get; set; } = "";
    /// <summary>Phase 2 (not active yet): offer to join shared queues once the master supports them.</summary>
    public bool SharedQueues { get; set; }
    /// <summary>Heartbeat interval; the master may ask for a different one.</summary>
    public int HeartbeatSeconds { get; set; } = 30;
    public int TimeoutSeconds { get; set; } = 10;
    /// <summary>Opt-out master server shared-config sync (on by default when a master URL is set).
    /// Turn off to use and edit local server.json settings exclusively.</summary>
    public bool SyncConfig { get; set; } = true;
    /// <summary>How often to poll the master server for shared-config updates (seconds, 10..3600).</summary>
    public int ConfigSyncSeconds { get; set; } = 60;

    /// <summary>[master host player list] Show every federated server's online players on this server's operator Players page.
    /// Null (default) = on only when this server runs on the same host as the master server it publishes to. True or false forces it.</summary>
    public bool? ShowAllPlayers { get; set; }
}
