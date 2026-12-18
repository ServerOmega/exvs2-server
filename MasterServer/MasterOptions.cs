namespace Exvs2.Master;

/// <summary>"Master" section of appsettings.json (docs/MASTER-SERVER.md). Secrets are never here: server keys live in
/// {DataDir}/keys.json and the operator password hash in {DataDir}/operator.json, both written by the CLI or the
/// operator page with owner-only permissions.</summary>
public sealed class MasterOptions
{
    public string DataDir { get; set; } = "./data";
    /// <summary>Heartbeat interval the master asks servers for.</summary>
    public int HeartbeatSeconds { get; set; } = 30;
    /// <summary>No heartbeat for this long = hidden from the list.</summary>
    public int StaleAfterSeconds { get; set; } = 95;
    /// <summary>No heartbeat for this long = forgotten.</summary>
    public int ForgetAfterSeconds { get; set; } = 900;
    public int MaxClockSkewSeconds { get; set; } = 120;
    public int MaxServers { get; set; } = 500;
    public int MaxBodyBytes { get; set; } = 16384;
    public int ListCacheSeconds { get; set; } = 5;
    public int ListRequestsPerMinute { get; set; } = 60;
    public int ListBurst { get; set; } = 30;
    public int HeartbeatsPerMinutePerServer { get; set; } = 12;
    public int HeartbeatBurstPerServer { get; set; } = 6;
    public int SignedRequestsPerMinutePerIp { get; set; } = 120;
    public int SignedBurstPerIp { get; set; } = 40;
    public int AuthFailuresPerMinutePerIp { get; set; } = 10;
    /// <summary>Accept endpoints on loopback / LAN addresses (tests and private LAN masters only).</summary>
    public bool AllowPrivateEndpoints { get; set; }
    /// <summary>The master GETs each endpoint's /status itself and marks it verified.</summary>
    public bool VerifyEndpoints { get; set; } = true;
    public int VerifyEverySeconds { get; set; } = 300;
    public int VerifyTimeoutMs { get; set; } = 3000;
    /// <summary>Only list servers whose endpoint answered (needs VerifyEndpoints).</summary>
    public bool RequireVerified { get; set; }
    public bool LoopbackIsOperator { get; set; } = true;
    /// <summary>Behind a reverse proxy on this machine: take the client address from X-Forwarded-For.</summary>
    public bool TrustForwardedFor { get; set; }
    public int SessionHours { get; set; } = 12;
    public bool PublicPage { get; set; } = true;
    /// <summary>Phase 4 hook: newest Server-Infinite version, echoed in heartbeat replies (empty = unknown).</summary>
    public string LatestServerVersion { get; set; } = "";
    /// <summary>Phase 3 hook: newest game-data version, echoed in heartbeat replies (empty = unknown).</summary>
    public string LatestGameDataVersion { get; set; } = "";
    /// <summary>[2026-11-20 F3] Other masters to pull signed server descriptors from (their base URLs). Empty = no gossip.</summary>
    public List<string> GossipPeers { get; set; } = new();
    public int GossipEverySeconds { get; set; } = 30;
    /// <summary>[2026-11-23 fed-release] Also pull each gossip peer's public server list and serve its servers here
    /// (marked <c>relayedBy</c>), so a Client on this master still sees servers that only heartbeat to a master that is
    /// down. A relayed row is taken only when the server's own signed descriptor names that endpoint, and stays listed
    /// while the peer saw it recently or this master's own /status check of it succeeds (VerifyEndpoints).</summary>
    public bool RelayPeerLists { get; set; } = true;
    /// <summary>[2026-12-13 master-list peers] Opt-in: put each row's federation id ("fedId", the hash of the server's own
    /// descriptor key) in the public list, so matchmakers with Federation.MasterListPeers on can auto-peer with listed
    /// servers. Off = the list carries no federation ids (as before).</summary>
    public bool ListFederationIds { get; set; }

    /// <summary>[2026-12-06 combined board] Pull each verified, listed server's signed board (GET /fed/v1/board) and serve the
    /// merged "All servers" board at GET /api/v1/leaderboard/{board} (docs/COMBINED-BOARD.md). Off: that path answers 404.</summary>
    public bool CombinedBoard { get; set; } = true;
    public int BoardPullSeconds { get; set; } = 60;
    /// <summary>A server that stops answering keeps its last good board in the merge this long, then it is skipped.</summary>
    public int BoardKeepSeconds { get; set; } = 900;
    public int BoardTimeoutMs { get; set; } = 8000;
    public int BoardMaxBytes { get; set; } = 8_000_000;
    /// <summary>Ranked from this many merged matches (the same rule a single matchmaker uses).</summary>
    public int BoardMinMatches { get; set; } = 5;
    public int BoardMaxRows { get; set; } = 200;
    /// <summary>Also publish the players under the minimum (named "provisional" in the reply). On by default, like a matchmaker's
    /// own board (Leaderboard.ShowProvisional), so the "All servers" board shows the same players a server's board does.</summary>
    public bool BoardShowProvisional { get; set; } = true;

    public string KeysPath => Path.Combine(Path.GetFullPath(DataDir), "keys.json");
    public string OperatorPath => Path.Combine(Path.GetFullPath(DataDir), "operator.json");
    public string SharedConfigPath => Path.Combine(Path.GetFullPath(DataDir), "shared_config.json");
}

/// <summary>Swappable clock (tests).</summary>
public interface IClock { DateTime UtcNow { get; } }
public sealed class SystemClock : IClock { public DateTime UtcNow => DateTime.UtcNow; }
