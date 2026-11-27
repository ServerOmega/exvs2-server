using System.Text.Json.Serialization;

namespace ServerInfinite.Models.Config;

/// <summary>
/// [exvs2-lobbies / EXPERIMENTAL, untested with the real game] Online tag (play with a specific partner from another
/// shop), analysis/partner-invites.md. A tag team is created in the WebUI: same-server partners use user id + invitation
/// code; cross-server partners (each on their own card server, same matchmaker) exchange a short partner code.
/// The card server lists the team in LoadCard.MobileUserGroup.tag_teams (36). Cabinets search MMS world 5 with
/// pair key = min(own wire pilot id, partner id). Wire ids are ServerId * 1_000_000 + local card id so they do not
/// collide across card servers.
/// </summary>
public class OnlineTagConfigurations
{
    /// <summary>Send the card's tag teams in LoadCard.MobileUserGroup.tag_teams (field 36).</summary>
    public bool SendTagTeams { get; set; } = true;

    /// <summary>
    /// TagTeamGroup.tag_status (required field). Live test 2026-11-15: with 0, LoadCard sent tag_teams=1
    /// but the in-game オンラインタッグ list stayed empty and the panel was unselectable on both cabs.
    /// Default is therefore 1 (partner-invites.md 6 Step A: try 0, then 1 if the list stays empty).
    /// Still configurable if a later trace shows a different value.
    /// </summary>
    public uint TagStatus { get; set; } = 1;

    /// <summary>Max teams per card in the list (the WebUI allows 20 per leader).</summary>
    public int MaxTeams { get; set; } = 20;

    /// <summary>
    /// The partner's invitation code works once: after a team is created with it, the partner gets a new code
    /// (shown in their WebUI). false = upstream behaviour (the code never changes).
    /// </summary>
    public bool OneTimeInviteCode { get; set; } = true;

    /// <summary>
    /// This card server's id in 1..4000, used to make wire pilot / am ids unique:
    /// Wire = ServerId * 1_000_000 + local card id. 0 = load or generate a persisted id
    /// (see <see cref="ServerIdFile"/>). Set this to a fixed value when you run more than
    /// one card server so they never pick the same random id.
    /// </summary>
    public int ServerId { get; set; } = 0;

    /// <summary>Where a generated ServerId is saved. Default is tag_server_id.txt in the process working directory.</summary>
    public string ServerIdFile { get; set; } = "tag_server_id.txt";

    /// <summary>
    /// URL of the shared matchmaker's /tag API (for example http://matchmaker-host:28090/tag).
    /// Empty: if OnlineMatching.MatchUrl ends with /match, that is rewritten to /tag; otherwise
    /// this process's in-memory invite store is used (all-in-one / the VPS itself).
    /// </summary>
    public string InviteUrl { get; set; } = "";

    /// <summary>JSON file for persisted invites and am_id registrations, used by the process that owns /tag.</summary>
    public string InviteStateFile { get; set; } = "tag_invites.json";

    /// <summary>
    /// Shared secret between card servers and the matchmaker's /tag API (security hardening 2026-11-15).
    /// The process that owns /tag rejects every /tag request without header <c>X-Tag-Secret</c> = this value (401).
    /// Card servers send it on every /tag call. Empty on the /tag owner: /tag answers loopback / LAN sources only.
    /// Keep it out of git; set it in the local server.json (restricted file permissions) or the environment variable
    /// CardServerConfig__OnlineTag__TagSecret. Never logged (the startup config dump omits it).
    /// </summary>
    [JsonIgnore]
    public string TagSecret { get; set; } = "";

    /// <summary>
    /// Write-only secrets per matchmaker (origin = scheme://host:port, or "builtin"), so switching back reuses
    /// the same secret. The active matchmaker's secret is also in <see cref="TagSecret"/>. Never returned or logged
    /// (this list is omitted from JSON dumps).
    /// </summary>
    [JsonIgnore]
    public List<OnlineTagSecretEntry> TagSecrets { get; set; } = new();

    /// <summary>
    /// [2026-11-22 tag keys] Who may get a per-card-server key for /tag (docs/TAG-KEYS.md):
    /// <c>legacy-only</c> (default when missing: only <see cref="TagSecret"/>, exactly as before), <c>open</c> (any card
    /// server registers itself and gets its own key; recommended for a new matchmaker) or <c>invite</c> (registration
    /// needs an invite code the operator made). The shared <see cref="TagSecret"/> keeps working in every mode.
    /// </summary>
    public string TagAccess { get; set; } = "legacy-only";

    /// <summary>[2026-11-22 tag keys] JSON file with key hashes, invite-code hashes and pilot claims (never plain keys).</summary>
    public string TagKeyStateFile { get; set; } = "tag_keys.json";

    /// <summary>[2026-11-22 tag keys] Registrations per source IP per hour (0 = no limit).</summary>
    public int RegisterPerHour { get; set; } = 10;

    /// <summary>[2026-11-22 tag keys] Registrations a source IP may make at once before the hourly rate applies.</summary>
    public int RegisterBurst { get; set; } = 3;

    /// <summary>[2026-11-22 tag keys] Most keys this matchmaker hands out (revoked ones count until reset). 0 = no limit.</summary>
    public int MaxKeys { get; set; } = 2000;

    /// <summary>[2026-11-22 tag keys] A pilot another card server's key (or the shared secret) acted for is off limits to
    /// a different key until it has been idle this many days (0 = forever, until the operator releases it).</summary>
    public double PilotClaimIdleDays { get; set; } = 30;

    /// <summary>
    /// [2026-11-23 fed-release] false (default): the shared <see cref="TagSecret"/> may no longer act for a pilot whose
    /// card server id has its own key on this matchmaker (or a prefixed pilot a key is using), nor submit a leaderboard
    /// snapshot for such a server id: 403 (X-Tag-Key: pilot-claimed). Shared-secret card servers keep working for
    /// their own pilots and for unprefixed (server id 0) pilots exactly as before. true = the old rule (the shared
    /// secret may act for anyone).
    /// </summary>
    public bool SharedSecretActsForKeyedCardServers { get; set; }

    /// <summary>
    /// [2026-11-24 security audit H1] Card proof on /tag calls (header X-Pilot-Proof, docs/TAG-KEYS.md "Card proof"):
    /// <c>bind</c> (default): a Client that signs its requests with the card binds that pilot to the card; from then on
    /// only that card may act for it (through any key). Pilots that never sent a proof keep the old rules, so older
    /// Clients and other card servers see no change. <c>require</c>: also refuse untrusted keys without a server id
    /// (exvs2-client) that act for a pilot without a proof; set it only after every Client on this matchmaker is
    /// updated. <c>off</c>: ignore proofs and bindings (the behaviour before 2026-11-24).
    /// </summary>
    public string PilotProof { get; set; } = "bind";

    /// <summary>[2026-11-24 security audit H1] Clock difference allowed on a card proof, in seconds.</summary>
    public int PilotProofMaxSkewSeconds { get; set; } = 300;

    /// <summary>[2026-11-24 security audit H1] Most pilots one card may be bound to (0 = no limit).</summary>
    public int MaxPilotsPerCard { get; set; } = 4;

    /// <summary>[2026-11-24 security audit H1] true (default): an untrusted key without a server id (exvs2-client) may
    /// not act for a pilot whose wire prefix is a server id another card server uses here (its own key, or seen on
    /// shared-secret calls). false = the old rule (first use only).</summary>
    public bool ZeroIdKeysStayOutOfServerPrefixes { get; set; } = true;

    /// <summary>[2026-11-24 security audit M3] Most pilots one untrusted key without a server id may hold (0 = no
    /// limit). Keys with a server id are limited to their own prefix block already.</summary>
    public int MaxPilotClaimsPerKey { get; set; } = 500;

    /// <summary>[2026-11-24 security audit M3] Most pilot claims overall; idle ones (PilotClaimIdleDays) go first (0 = no limit).</summary>
    public int MaxPilotClaims { get; set; } = 200_000;

    /// <summary>[2026-11-24 security audit M3] Most live keys registered from one source address (0 = no limit).</summary>
    public int MaxKeysPerSource { get; set; } = 20;

    /// <summary>[2026-11-24 security audit M3] When MaxKeys is reached, keys without a server id that never acted after
    /// registering and are older than this many days are forgotten to make room (0 = never).</summary>
    public double PruneUnusedKeysDays { get; set; } = 14;

    /// <summary>[2026-11-22 tag keys] Defaults for a new invite code: uses (0 = unlimited) and days valid (0 = never expires).</summary>
    public int InviteDefaultUses { get; set; } = 1;
    public double InviteDefaultDays { get; set; } = 7;

    /// <summary>An unjoined partner code expires this many days after it was created or last shown (0 = never).</summary>
    public double OpenCodeExpiryDays { get; set; } = 7;

    /// <summary>A joined (team) code expires after this many days with no use: no LoadCard registration, Teams tab
    /// refresh or settings save from either partner (0 = never).</summary>
    public double JoinedCodeExpiryDays { get; set; } = 90;
}

/// <summary>One stored online tag secret. Secret is [JsonIgnore] so config dumps never include it;
/// configuration binding still reads it from server.json.</summary>
public class OnlineTagSecretEntry
{
    public string Origin { get; set; } = "";
    [JsonIgnore]
    public string Secret { get; set; } = "";
}
