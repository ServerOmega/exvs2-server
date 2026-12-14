namespace ServerInfinite.Models.Config;

/// <summary>
/// [exvs2-lobbies 2026-11-20 federation F2/F3] Cross-server matchmaking (docs/FEDERATION.md sections 4, 6 and 13).
/// Off by default. <see cref="Enabled"/> gives the server its signing identity, the public descriptor and the signed
/// peer API; <see cref="SharedQueues"/> additionally shares search tickets with the listed peers. Both operators must
/// list each other (mutual peering); a peer is pinned by its server id (the hash of its public key).
/// </summary>
public sealed class FederationConfigurations
{
    /// <summary>[2026-11-23 room federation] Custom rooms work across peers: room ids carry this server's wire block, a
    /// search for another server's room is matched on that home (normal cross-server offer / commit), and the room API
    /// (join, leave, pick) forwards to the home. Needs <see cref="Enabled"/> and <see cref="SharedQueues"/>.</summary>
    public bool SharedRooms { get; set; } = true;

    /// <summary>[2026-11-25 in-store federation] Off by default. In-store match (worlds 15 / 16) across peers: the cabinets
    /// of one shop (same public IP, or the same OnlineMatching.ShopKeys name on every server) that search on different
    /// matchmakers meet in one room, hosted by the normal cross-server rule (lower server id). Only peers that turned this
    /// on too get in-store searches. Needs <see cref="Enabled"/>, <see cref="SharedQueues"/> and
    /// OnlineMatching.InStoreScope = "Site". Results still go to each card's own server.</summary>
    public bool SharedInStore { get; set; }

    public bool Enabled { get; set; }
    /// <summary>Opt-in: offer this server's long-waiting searches to peers and host cross-server rooms.</summary>
    public bool SharedQueues { get; set; }
    /// <summary>Base URL peers use to reach this server's /fed/v1 API (put in the signed descriptor).</summary>
    public string PublicUrl { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>ES256 identity key (PKCS#8, owner-only). Created on first start. Back it up: the server id is its hash.</summary>
    public string IdentityKeyFile { get; set; } = "Data/federation/identity.key";
    /// <summary>Last verified descriptor of each peer, so a restart with every master down still finds peers.</summary>
    public string PeerCacheFile { get; set; } = "Data/federation/peers.cache.json";
    /// <summary>Local first: a search goes cross-server only after this long without a local room. Keep it below
    /// OnlineMatching.FillAfterSeconds, or team-world solos get their CPU-filled room first.</summary>
    public double CrossServerAfterSeconds { get; set; } = 10;
    /// <summary>[2026-12-11 offer race] After an offer from here loses a race for the same players (this server yielded to a
    /// lower-id host, or a home answered "reserved"), the other servers' searches of that offer are not offered from here again for
    /// a random time between OfferRaceBackoffMinSeconds and OfferRaceBackoffMaxSeconds. Max 0 = off.</summary>
    public double OfferRaceBackoffMinSeconds { get; set; } = 1;
    public double OfferRaceBackoffMaxSeconds { get; set; } = 3;
    public int PushIntervalMs { get; set; } = 1000;
    public int RequestTimeoutMs { get; set; } = 2500;
    /// <summary>Room offer: every home must reserve its ticket within this time, else the offer is aborted.</summary>
    public int OfferTimeoutMs { get; set; } = 3000;
    /// <summary>Commit: every home must take the room within this time (retried), else the room is aborted.</summary>
    public int CommitTimeoutMs { get; set; } = 4000;
    /// <summary>A home holds a reserved ticket this long before asking the host what happened.</summary>
    public double ReserveSeconds { get; set; } = 8;
    /// <summary>A peer's ticket is dropped when it isn't refreshed for this long (peer down = its tickets vanish).</summary>
    public double TicketTtlSeconds { get; set; } = 6;
    /// <summary>Estimated cross-server pair RTT cap (ms, 0 = off); dropped at the last widening step.</summary>
    public int MaxCrossPairRttMs { get; set; }
    public int MaxClockSkewSeconds { get; set; } = 120;
    /// <summary>A peer counts as down after this long without a successful exchange.</summary>
    public double PeerDownAfterSeconds { get; set; } = 5;
    /// <summary>Allow http:// peer URLs (tests / private LAN only; real peers should use https).</summary>
    public bool AllowHttpPeers { get; set; }
    /// <summary>Inbound signed requests per peer per second (token bucket).</summary>
    public int RequestsPerSecondPerPeer { get; set; } = 40;
    /// <summary>[2026-12-13 room data flood] Outbound /roomdata messages per peer per second (token bucket, burst 2x);
    /// the rest are dropped and counted (live numbers come again next second).</summary>
    public int RoomDataPerSecondPerPeer { get; set; } = 20;
    /// <summary>[2026-12-13 room data flood] At most this many /roomdata calls in flight at once.</summary>
    public int RoomDataMaxConcurrent { get; set; } = 4;
    /// <summary>Look peers' descriptors up on the masters in MasterServer.Urls (when a peer has no Url, or its Url fails).</summary>
    public bool DiscoverViaMasters { get; set; } = true;
    /// <summary>With shared queues on, hand out cabinet node ids from a range picked by this server's wire block
    /// (1000 + (block % 2000) * 1,000,000), so two federated servers never give two cabinets in one room the same id
    /// (the cabinet finds itself in the room by node id). Ids only ever grow, so switching it on is safe; ids stay
    /// below 2^31. False = the old 1000.. sequence (cross rooms then skip pairs whose ids collide).</summary>
    public bool NodeIdRanges { get; set; } = true;
    /// <summary>[2026-12-13 auto-pause] On (default): a peer whose signed descriptor shows a different server version than this
    /// server's ("0.7.0+3271299": release line + git commit) is paused. No tickets, offers or rooms go to it or are taken from it
    /// until its descriptor shows the same version again (it is checked every <see cref="PausedPollSeconds"/> s, and at once when it
    /// calls us), then peering resumes by itself. See <see cref="ServerInfinite.Federation.FedVersionGate"/>. Off = never pause on version.</summary>
    public bool RequireMatchingVersion { get; set; } = true;
    /// <summary>[2026-12-13 auto-pause] With <see cref="RequireMatchingVersion"/>: also require the same git commit when both servers
    /// know theirs (default). Off = the release line alone ("0.7.0") decides. A commit unknown on either side is never compared.</summary>
    public bool RequireSameBuild { get; set; } = true;
    /// <summary>[2026-12-13 auto-pause] How often a paused peer's (public, unsigned) descriptor is read again to see whether it was updated.</summary>
    public double PausedPollSeconds { get; set; } = 15;
    public List<FederationPeer> Peers { get; set; } = new();
    /// <summary>[2026-12-13 master-list peers] Opt-in: peer automatically with the servers listed on trusted master lists
    /// (and, with <see cref="MasterListPeersConfigurations.ShareFriends"/>, share friends with them). Off by default.</summary>
    public MasterListPeersConfigurations MasterListPeers { get; set; } = new();
    /// <summary>[2026-11-23 federation trust T0] Local signed match log + watch-only result check (needs Enabled).</summary>
    public FedMatchLogConfigurations MatchLog { get; set; } = new();
}

/// <summary>
/// [exvs2-lobbies 2026-11-23 federation trust T0] (docs/FEDERATION-MATCHLOG.md) Off by default. On: the signed match
/// records of cross-server rooms are kept in an append-only, hash-chained log on disk, result claims for this
/// server's players are added (and sent to the room's host), and the host writes a watch-only verdict per match
/// (agree / mismatch / missing). Nothing in it changes cards, stats, leaderboards, rooms or what a Client sees.
/// Needs Federation.Enabled (the log is signed with the federation identity key).
/// </summary>
public sealed class FedMatchLogConfigurations
{
    public bool Enabled { get; set; }
    /// <summary>Owner-only directory of the log segments (relative = next to the server).</summary>
    public string Directory { get; set; } = "Data/federation/matchlog";
    /// <summary>A new segment file is started past this size (KiB).</summary>
    public int MaxSegmentKb { get; set; } = 8192;
    /// <summary>Oldest segments beyond this many are deleted (8 MiB x 32 = 256 MiB at most; about 600 bytes per entry).</summary>
    public int MaxSegments { get; set; } = 32;
    /// <summary>How long the host waits for every side's claim before a match counts as "missing" (incomplete).</summary>
    public double ClaimWindowHours { get; set; } = 24;
    /// <summary>Send this server's claims for rooms a peer hosted to that peer (signed peer call POST /fed/v1/claim).</summary>
    public bool ForwardClaims { get; set; } = true;
    /// <summary>Accept POST /tag/result-claim from card servers on this matchmaker (same /tag secret / key rules).</summary>
    public bool AcceptCardServerClaims { get; set; } = true;
    /// <summary>Answer peers' signed POST /fed/v1/log/head and /fed/v1/log/entries (read-only; configured peers only).</summary>
    public bool ServeToPeers { get; set; } = true;
}

public sealed class FederationPeer
{
    /// <summary>The peer's server id ("srv1-..."), shown on its Settings page. Pins its key.</summary>
    public string ServerId { get; set; } = "";
    /// <summary>Optional: the peer's base URL. Empty = take it from the peer's signed descriptor on the masters.</summary>
    public string Url { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// [2026-12-13 master-list peers] (docs/FEDERATION.md "Auto peering from a master list") Off by default. On: every
/// PollSeconds this server reads the public list of each trusted master (<see cref="Urls"/>; empty = the masters in
/// MasterServer.Url / Urls) and adds every listed server that publishes a federation id as a peer, live, without a restart.
/// A listed server's federation id is the hash of its key, so its self-signed descriptor (from the master, then from the
/// server itself) must verify against exactly that id before it is used. Peers that leave the list are dropped again after
/// <see cref="DropAfterMissedPolls"/> good polls; a failed poll never drops anyone. Static Federation.Peers are never
/// added, changed or removed by this. Both servers must turn this on (mutual), as with static peers.
/// </summary>
public sealed class MasterListPeersConfigurations
{
    public bool Enabled { get; set; }
    /// <summary>Also authorize master-list peers for shared friends (docs/SHARED-FRIENDS.md): an authority accepts friends
    /// calls signed with a listed peer's federation key instead of a separately issued gateway key, and a gateway signs its
    /// calls to the authority that way when Friends.Shared.AuthorityKey is empty. Needs <see cref="Enabled"/>.</summary>
    public bool ShareFriends { get; set; }
    /// <summary>Trusted master base URLs (https). Empty = the masters this server publishes to (MasterServer.Url / Urls).</summary>
    public List<string> Urls { get; set; } = new();
    public int PollSeconds { get; set; } = 60;
    /// <summary>Allow http:// master URLs (tests / private LAN only).</summary>
    public bool AllowHttp { get; set; }
    /// <summary>Only rows the master itself verified (it reached the server's /status).</summary>
    public bool RequireVerified { get; set; } = true;
    /// <summary>The peer's signed descriptor endpoint must be on the same host as its master-list endpoint.</summary>
    public bool RequireSameHost { get; set; } = true;
    /// <summary>Also use rows a master relayed from another master's list (off: only servers registered on the master itself).</summary>
    public bool IncludeRelayed { get; set; }
    /// <summary>Never auto-peer with these (federation ids "srv1-..." or master-list ids).</summary>
    public List<string> ExcludeServerIds { get; set; } = new();
    /// <summary>Most auto peers at once.</summary>
    public int MaxPeers { get; set; } = 64;
    /// <summary>A peer missing from this many good polls in a row is dropped (1 = at once).</summary>
    public int DropAfterMissedPolls { get; set; } = 2;
    /// <summary>[2026-12-13 fed sim] ...and only once it has been missing at least this many seconds. A server that restarts leaves the
    /// list on purpose (it deregisters when it stops) and is back after its first heartbeat; a restart or two in a row must not cost
    /// anyone its peer, its shared-friends trust or its queued tickets. 0 = the poll count alone decides.</summary>
    public int DropGraceSeconds { get; set; } = 90;
    public int TimeoutSeconds { get; set; } = 10;
}
