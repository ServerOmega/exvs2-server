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
