namespace ServerInfinite.Models.Config;

/// <summary>
/// [exvs2-lobbies 2026-11-15] Friend requests and block (NG) lists.
/// The game sends RegisterOption (306) from the results screen (hold Start → フレンド申請 / NG): mobile_user_id = the
/// sender's wire pilot id, friend_pilot_id = the partner to befriend, ng_pilot_id = a player to block. The card server
/// always answers it (empty success) and forwards it to the shared matchmaker's /tag/friends API (same X-Tag-Secret as
/// /tag), which keeps friendships and blocks for every card server. See ONLINE_MATCHMAKING.md "Friends".
/// </summary>
public class FriendsConfigurations
{
    /// <summary>Optional proof-preserving friends authority, independent of room/tag federation. Off by default.</summary>
    public SharedFriendsConfigurations Shared { get; set; } = new();
    /// <summary>[2026-12-14] Peer-to-peer friends between players' home servers over federation (docs/FEDERATED-FRIENDS.md).
    /// On by default since 0.7.3 (it still needs Federation.Enabled). When <see cref="Shared"/> is on, shared mode wins
    /// and peer-to-peer friends stay off (logged at startup).</summary>
    public FederatedFriendsConfigurations Federated { get; set; } = new();

    /// <summary>Handle RegisterOption (306) and serve the Friends page. false = upstream behaviour (306 is
    /// "Unhandled case" unless PostMatchStubs is on) and the Friends API answers 404.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>When a request becomes mutual (both asked, or one accepted on the Friends page), create a joined online
    /// tag team for the two players (the official service turned a friend request into an online tag team).
    /// Only used by the process that owns /tag (the matchmaker).</summary>
    public bool AutoCreateTagTeam { get; set; } = true;

    /// <summary>Send this card's block list in LoadCard.MobileUserGroup.partner_recruit_am_id_nglist (field 25). The
    /// cabinet copies it into EntryMatching.bl_banapassport_am_ids, which the matchmaker honours (partner recruit).</summary>
    public bool SendNgList { get; set; } = true;

    /// <summary>Most block-list entries sent in LoadCard field 25 (newest first).</summary>
    public int MaxNgListEntries { get; set; } = 100;

    /// <summary>JSON file for friendships, requests, blocks and known names (process that owns /tag only).</summary>
    public string StateFile { get; set; } = "friends.json";

    /// <summary>Card-server side: requests / blocks the matchmaker could not take yet (retried later) and the last
    /// block list seen per card (used for LoadCard when the matchmaker is unreachable).</summary>
    public string OutboxFile { get; set; } = "friends_outbox.json";

    /// <summary>Limits per player (bound abuse and file size).</summary>
    public int MaxFriends { get; set; } = 500;
    public int MaxBlocked { get; set; } = 500;
    public int MaxOutgoingRequests { get; set; } = 100;
    public int MaxIncomingRequests { get; set; } = 200;

    /// <summary>A request nobody answered is dropped after this many days (0 = never).</summary>
    public double PendingExpiryDays { get; set; } = 30;

    /// <summary>LoadCard waits at most this long for the block list before using the cached copy.</summary>
    public int LoadCardTimeoutMs { get; set; } = 2500;

    /// <summary>Card server: after a saved versus result, send the partner / foes ids to the matchmaker so friends'
    /// "last played" follows real matches (POST /tag/friends/played, background, best effort).</summary>
    public bool TrackLastPlayed { get; set; } = true;
}

public sealed class SharedFriendsConfigurations
{
    public FriendEnrollmentConfigurations Enrollment { get; set; } = new();
    /// <summary>off | gateway | authority. Activation requires reviewed identity/data migration; see docs/SHARED-FRIENDS.md.</summary>
    public string Mode { get; set; } = "off";
    /// <summary>Gateway only: HTTPS origin of the explicitly chosen authority (no path, query or credentials).</summary>
    public string AuthorityUrl { get; set; } = "";
    /// <summary>A separately issued, restricted server-id-0 /tag key on the authority, never the regional shared secret.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string AuthorityKey { get; set; } = "";
    /// <summary>[2026-12-13 master-list peers] Gateway with Federation.MasterListPeers.ShareFriends and no AuthorityKey: the
    /// authority's federation id ("srv1-..."). Empty = the master-list peer whose listed host is AuthorityUrl's host.</summary>
    public string AuthorityServerId { get; set; } = "";
    /// <summary>Authority only: separate state; existing regional Friends.StateFile is never imported or overwritten.</summary>
    public string StateFile { get; set; } = "shared_friends.json";
    /// <summary>Authority only: explicitly allowed IDs of separately issued restricted gateway keys. Empty grants nothing.</summary>
    public List<string> GatewayKeyIds { get; set; } = new();
    public int TimeoutMs { get; set; } = 5000;
    /// <summary>Tests/private loopback only. Public deployment requires HTTPS.</summary>
    public bool AllowHttpLoopback { get; set; }
    public int MaxIdentities { get; set; } = 20_000;
    public int MaxLiveProofs { get; set; } = 20_000;
    /// <summary>Authority: live mutation replay barriers per proven card; never evict a valid barrier to make space.</summary>
    public int MaxLiveProofsPerCard { get; set; } = 100;
    /// <summary>Authority: only reviewed, offline-seeded identities may act. Never enroll an unknown card by first claim.</summary>
    public bool RequireSeededIdentities { get; set; } = true;
    /// <summary>Gateway: optional outage-only list snapshot lifetime, 0 (off) to 300 seconds. Never used for blocked IDs.</summary>
    public int ReadCacheSeconds { get; set; }
    /// <summary>Gateway cache bounds, including payloads; evicted entries are unavailable rather than empty.</summary>
    public int ReadCacheEntries { get; set; } = 200;
    public int ReadCacheBytes { get; set; } = 4 * 1024 * 1024;
}

public sealed class FriendEnrollmentConfigurations
{
    public bool Enabled { get; set; }
    /// <summary>Operator-selected authority identifier, identical on the authority and its enrollment gateways.</summary>
    public string Audience { get; set; } = "";
    public int MaxAgeSeconds { get; set; } = 30;
    /// <summary>Gateway only: protected operator approval ledger, never inferred from first-use card proofs.</summary>
    public string EligibilityFile { get; set; } = "";
    /// <summary>Gateway only, default off: also count a binding as eligible when this gateway's own card database
    /// issued that Friend ID to that card (provenance recorded when the card was created here). Revoked or conflicting
    /// ledger entries still win. Older rows, copied rows and unregistered cards are never auto-eligible.</summary>
    public bool AutoApproveIssuedIdentities { get; set; }
    public string GatewayKeyId { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public string GatewaySecret { get; set; } = "";
    /// <summary>Authority only: separate, narrow enrollment permission in addition to the ordinary friends key allowlist.</summary>
    public List<FriendEnrollmentGateway> Gateways { get; set; } = new();
}

public sealed class FriendEnrollmentGateway
{
    public string KeyId { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public string Secret { get; set; } = "";
    public int MaxIdentities { get; set; } = 500;
}

/// <summary>[2026-12-14] Peer-to-peer federated friends (docs/FEDERATED-FRIENDS.md). Every player has one friends home: a
/// server the player picked (signed by the player's card). Cross-server requests, accepts, removals and presence go
/// straight to the other player's home over the signed federation channel. No central server, no keys to exchange.</summary>
public sealed class FederatedFriendsConfigurations
{
    /// <summary>Master switch (needs Federation.Enabled). Advertises the fed-friends-v1 capability. On by default since
    /// 0.7.3; set false to turn peer-to-peer friends off. Ignored (off) while Friends.Shared.Mode isn't "off".</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Durable federated state: homes, cross-server link phases, outbox, seen operations.</summary>
    public string StateFile { get; set; } = "friends_federated.json";
    /// <summary>Answer and ask online status for mutual friends.</summary>
    public bool Presence { get; set; } = true;
    public int PresenceTtlSeconds { get; set; } = 30;
    /// <summary>A peer may ask for presence at most this often.</summary>
    public int PresenceMinIntervalSeconds { get; set; } = 5;
    /// <summary>A remote home record is re-checked after this long.</summary>
    public int LocateCacheSeconds { get; set; } = 600;
    /// <summary>Undelivered friend requests are dropped after this many days; other operations after <see cref="OpExpiryDays"/>.</summary>
    public double RequestExpiryDays { get; set; } = 7;
    public double OpExpiryDays { get; set; } = 30;
    /// <summary>New cross-server requests a peer may deliver to this server per hour.</summary>
    public int MaxNewRequestsPerPeerPerHour { get; set; } = 60;
    /// <summary>New cross-server requests one player may send (and receive from one sender) per hour.</summary>
    public int MaxNewRequestsPerSenderPerHour { get; set; } = 10;
    /// <summary>Pending incoming requests from one peer's players, in total.</summary>
    public int MaxIncomingPerPeer { get; set; } = 2000;
    /// <summary>Locate calls a peer may make per minute.</summary>
    public int MaxLocatesPerPeerPerMinute { get; set; } = 120;
    /// <summary>Peers (federation ids) whose friend operations are refused. Matchmaking federation is untouched.</summary>
    public List<string> MutedPeers { get; set; } = new();
    /// <summary>false = this server's players can't receive cross-server requests.</summary>
    public bool AcceptRemoteRequests { get; set; } = true;
    /// <summary>Wire-pilot blocks (id / 1,000,000) left out of cross-server friends: legacy, test and cab-side ids.
    /// Ids below one block (unprefixed) are always left out.</summary>
    public List<int> ExcludedBlocks { get; set; } = new() { 0, 3, 4, 884 };

    public static string? Conflict(CardServerConfig cfg) =>
        cfg.Friends.Federated.Enabled && cfg.Friends.Shared.Mode != "off"
            ? "Friends.Federated.Enabled and Friends.Shared.Mode=\"" + cfg.Friends.Shared.Mode + "\" are both on. Shared mode wins and peer-to-peer friends stay off. To use peer-to-peer friends, set Friends.Shared.Mode to \"off\"."
            : null;
}
