using System.Text.Json.Serialization;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [exvs2-lobbies 2026-11-18] A card server's presence report (POST /tag/presence). Pilot id is for joining
/// to a cabinet on this matchmaker only; it is never copied into GET /players.
/// </summary>
public sealed class PresenceReport
{
    public uint PilotId { get; set; }
    public string? Name { get; set; }
    /// <summary>[2026-12-07] Accepted from older Clients but ignored: everyone shows on the player list.</summary>
    public bool Hidden { get; set; }
    /// <summary>wired / wifi / unknown.</summary>
    public string? Connection { get; set; }
    /// <summary>stable / unstable / unknown.</summary>
    public string? Quality { get; set; }
    /// <summary>1 Pilot, 2 Valiant, 3 Ace, 4 Extreme (0 = unknown).</summary>
    public uint ClassId { get; set; }
    /// <summary>[2026-11-19] Optional: the reporting program and its version, e.g. "exvs2-client/0.1.0+abc1234".
    /// Old card servers don't send it (shown as "unknown").</summary>
    public string? ClientVersion { get; set; }
    /// <summary>[2026-11-19] Optional: the game version at that cab, e.g. "IB-1.13-b106547" (from the test menu until the game's own
    /// reported version is read). Old card servers don't send it (shown as "unknown").</summary>
    public string? GameVersion { get; set; }
    /// <summary>[2026-11-19 flair] Optional: the card's default suit (first non-zero favorite slot; master suit id, 0 = none).
    /// Not the LoadCard mst_mobile_suit_id (that is the Triad CPU partner). Omitted (null) keeps the previous
    /// value; explicit 0 clears it.</summary>
    public uint? FavMsId { get; set; }
    /// <summary>[2026-11-19 flair] Optional: the badge the card shows (master badge id, 0 = none).
    /// Omitted (null) keeps the previous value; explicit 0 clears it.</summary>
    public uint? BadgeId { get; set; }
    /// <summary>[2026-11-19 flair] Optional: grade inside <see cref="ClassId"/>, 10 (bottom) .. 1 (top); 0 = unknown.
    /// Omitted (null) keeps the previous value (unless class changed); explicit 0 clears it.</summary>
    public uint? Grade { get; set; }
    /// <summary>[2026-12-13] Optional: the card's player level, 1..9999 (0 = unknown or hidden by the card's "Show player level" setting).
    /// Omitted (null) keeps the previous value; explicit 0 clears it. Shown on GET /players as "level" and drawn by the Client with its level pictures.</summary>
    public uint? Level { get; set; }
    /// <summary>[2026-12-13] Optional: the card's OTHER class board (the Client sends the better of solo and team as <see cref="ClassId"/> /
    /// <see cref="Grade"/> and the other one here), so the list can show the grade that belongs to the class a cab is searching with.
    /// Omitted keeps the previous value (unless the main class changed); an explicit class restates both.</summary>
    public uint? AltClassId { get; set; }
    public uint? AltGrade { get; set; }
    /// <summary>[2026-11-20] Optional connection filter: anyone / wired-or-unknown / wired-only (omitted = anyone).</summary>
    public string? ConnFilter { get; set; }
    /// <summary>[2026-11-20] Optional link-probe session this server issued in an earlier presence reply.</summary>
    public string? ProbeSession { get; set; }
    /// <summary>[2026-11-20 quality] Optional "minimum bars" filter: 0 / omitted = any, 3 / 4 / 5.</summary>
    public int? MinBars { get; set; }
    /// <summary>[2026-11-20 quality] Optional: keep the filters however long the search takes (omitted = widen).</summary>
    public bool? NoWiden { get; set; }
    /// <summary>[2026-11-22] Optional: with ConnFilter "wired-only", keep it however long the search takes (no Wi-Fi or
    /// unknown ever). Older servers ignore it and widen "wired-only" as usual.</summary>
    public bool? StrictWired { get; set; }
    /// <summary>[2026-12-18 max P2P ping] Optional "max P2P ping" in ms: 80 / 120 / 160 / 200; 0, omitted or any other value = Any.
    /// Every report restates it (omitted = Any), so older Clients always mean Any. See ONLINE_MATCHMAKING.md "Max P2P ping".</summary>
    public int? MaxP2pPingMs { get; set; }
    /// <summary>[2026-12-19 lag separation] Optional "Avoid laggy players": "off" / "on" / "always" (omitted or anything else = off).
    /// Every report restates it. See ONLINE_MATCHMAKING.md "Avoid laggy players".</summary>
    public string? AvoidLagPairs { get; set; }
    /// <summary>[2026-12-20 VPN tag] Optional: the Client says this player's game traffic goes out through a VPN. Older Clients don't
    /// send it (treated as not a VPN). Every report restates it, so an omitted value clears it.</summary>
    public bool? Vpn { get; set; }
    /// <summary>[2026-12-20 VPN filter] Optional "Exclude VPN users": don't match this player with players on a VPN, however long the
    /// search takes (never widened or relaxed). Older Clients don't send it (off).</summary>
    public bool? ExcludeVpn { get; set; }
    /// <summary>[2026-11-21 player region] Optional: the player's own region tag (docs/REGIONS.md list), "none" = hide,
    /// "auto" / omitted / "" / unknown = detect from the connection's source IP (never the server's region). The IP
    /// is never stored or served.</summary>
    public string? Region { get; set; }
    /// <summary>[2026-11-20 player region] Optional region-matching preference: "same" = only players of my region
    /// (a player without a region counts as any), omitted / "any" = anyone. Widens at the first step like the others.</summary>
    public string? RegionFilter { get; set; }
    /// <summary>[2026-11-20 status] Optional: online results the card server saved for this card since it started. When
    /// it goes up the card's match is over, so /status stops counting the cab as in a match (old Clients never send it).</summary>
    public int? MatchesDone { get; set; }
    /// <summary>[2026-11-21 leave] True = this card is out (cab closed / crashed / card ended). The store drops it at
    /// once so /players and /status stop counting it; no 90 s TTL wait.</summary>
    public bool Leave { get; set; }
    /// <summary>[2026-11-22 profiles] Optional: "Share my profile with other players". [2026-12-08] Ignored: every
    /// profile is shared, so false no longer drops a stored profile. Kept for older Clients that still send it.</summary>
    public bool? ShareProfile { get; set; }
    /// <summary>[2026-11-22 profiles] Optional profile summary (see <see cref="ProfileSummaryIn"/>), only with ShareProfile.</summary>
    public ProfileSummaryIn? Profile { get; set; }
    /// <summary>[2026-12-06] Optional netcode settings fingerprint of the cab this card is in (<see cref="NetcodeFingerprint"/>).
    /// Omitted or malformed = missing: compatible with everyone. The matchmaker does not read the hook's second-send
    /// setting (<c>MicroDupSendMs</c>); a cab that turns it off is treated like any other cab.</summary>
    public string? NetcodeProfile { get; set; }
    /// <summary>[2026-12-05 hook lock] Optional: SHA-256 of the hook DLL at the cab this card is in (newer Clients).</summary>
    public string? HookKey { get; set; }
    /// <summary>[2026-12-05 hook lock] Optional: SHA-256 of every official hook in the Client's game folders, comma-separated
    /// (sent by Clients since 2026-12-02). Used as the hook key when <see cref="HookKey"/> is missing.</summary>
    public string? HookSha256 { get; set; }
    /// <summary>[2026-12-05 hook lock] Optional: SHA-256 of bngrw.dll (card reader) at the cab this card is in.</summary>
    public string? CardDllKey { get; set; }
    /// <summary>[2026-12-05 hook lock] Optional: SHA-256 of lmgrw.dll (LM library) at the cab this card is in.</summary>
    public string? LmDllKey { get; set; }
    /// <summary>[2026-12-07] Optional: whether the Client's router port mapping (UPnP / PCP / NAT-PMP) opened the cabs' game ports.
    /// Words and port numbers only, never an address. Used for the room-failure log line only; it never changes matching.</summary>
    public PortMapIn? PortMap { get; set; }
    /// <summary>[2026-12-06 netcode active] Optional: SHA-256 of the cab's game exe (64 lower-case hex digits, hash only). Anything else = missing.</summary>
    public string? ExeKey { get; set; }
    /// <summary>[2026-12-06 netcode active] Optional: the cab's game exe is the original (or a listed test override). false = refused; omitted = not known.</summary>
    public bool? ExeOk { get; set; }
    /// <summary>[2026-12-06 netcode active] Optional: the cab's hook turned its netcode on at boot. false = refused; omitted or null = not known.</summary>
    public bool? NetActive { get; set; }
    /// <summary>[2026-12-10 file checks] Optional: the cab's hook DLL (XINPUT9_1_0.dll) is on the Client's approved list. false = refused; omitted = not known.</summary>
    public bool? HookOk { get; set; }
    /// <summary>[2026-12-10 file checks] Optional: the cab's bngrw.dll is a supported one. false = refused; omitted = not known.</summary>
    public bool? ReaderOk { get; set; }
    /// <summary>[2026-12-08 presence] Optional: what the cab is doing when it isn't searching or in a match, from the Client's own
    /// card server: "menu" (card in, at the mode select), "offline" (an offline mode: CPU, local versus), "practice" or "training" (after a training result).
    /// Anything else = not known. Older Clients don't send it. Display only.</summary>
    public string? Activity { get; set; }
    /// <summary>[2026-12-08 presence] Optional: seconds since <see cref="Activity"/> started (0-3600).</summary>
    public int? ActivityAgeSeconds { get; set; }
    /// <summary>[2026-12-20 standing player list tags] Optional: whether the player's PC has a working IPv6 address (true / false).
    /// Omitted or null = not known (an older Client, or still checking): no "No IPv6" tag. Every report restates it. Display only.</summary>
    public bool? Ipv6 { get; set; }
    /// <summary>[2026-12-20 standing player list tags] Optional: the player's router port result, "open", "closed" (the router didn't
    /// open the game port) or "changed" (opened on another port number). Anything else or omitted = not known. Display only.</summary>
    public string? PortStatus { get; set; }
}

/// <summary>[2026-12-20 standing player list tags] Port status words a Client may report (see <see cref="PresenceReport.PortStatus"/>).</summary>
public static class PresencePortStatus
{
    public const string Open = "open", Closed = "closed", Changed = "changed";
    public static string? Clean(string? v) => (v ?? "").Trim().ToLowerInvariant() switch
    {
        Open => Open, Closed => Closed, Changed => Changed, _ => null,
    };
}

/// <summary>[2026-12-08 presence] Activity words a Client may report (see <see cref="PresenceReport.Activity"/>).</summary>
public static class PresenceActivity
{
    public const string Menu = "menu", Offline = "offline", Practice = "practice", Training = "training";
    public static string? Clean(string? v) => (v ?? "").Trim().ToLowerInvariant() switch
    {
        Menu => Menu, Offline => Offline, Practice => Practice, Training => Training, _ => null,
    };
}

/// <summary>[2026-12-08 presence] A custom room on GET /players. Public rooms carry their name, id (to join from a player list)
/// and size; private rooms carry the kind only. Never a room code, member list or owner.</summary>
public sealed record PlayerRoomRow(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Id = null,
    [property: JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonPropertyName("mode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode = null,
    [property: JsonPropertyName("members"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Members = null,
    [property: JsonPropertyName("limit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Limit = null,
    [property: JsonPropertyName("home"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Home = null,
    [property: JsonPropertyName("classMin"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? ClassMin = null,
    [property: JsonPropertyName("classMax"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? ClassMax = null,
    [property: JsonPropertyName("open"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Open = null)
{
    public const string Public = "public", Private = "private";

    /// <summary>[2026-12-08 private rooms] A redacted private room: the room id (a handle, not the code), its name if the host set
    /// one, counts, mode, class range, open. No code, member ids or names. Used for the "privateRooms" list (only for callers that
    /// ask ?privateRooms=1) and the "privateRoom" field on a player's row (a new field older Clients ignore; "room" stays kind only).</summary>
    public static PlayerRoomRow Locked(CustomRoom r, DateTime utcNow) =>
        new(Private, r.RoomId, string.IsNullOrWhiteSpace(r.Name) ? null : r.Name,
            r.MatchingType == 2 ? "team" : r.MatchingType == 3 ? "mix" : "solo",
            r.MemberCount > 0 ? r.MemberCount : r.Members.Count, (int)r.MemberLimit, r.HomeServer,
            r.ClassIdMin, r.ClassIdMax, r.IsOpenAt(utcNow));

    /// <summary>The public row for a room: everything for a public room, the kind only for a private one.</summary>
    public static PlayerRoomRow Of(CustomRoom r, DateTime utcNow)
    {
        if (r.TagType != 4) return new PlayerRoomRow(Private);
        return new PlayerRoomRow(Public, r.RoomId, string.IsNullOrWhiteSpace(r.Name) ? null : r.Name,
            r.MatchingType == 2 ? "team" : r.MatchingType == 3 ? "mix" : "solo",
            r.MemberCount > 0 ? r.MemberCount : r.Members.Count, (int)r.MemberLimit, r.HomeServer,
            r.ClassIdMin, r.ClassIdMax, r.IsOpenAt(utcNow));
    }
}

/// <summary>[2026-12-07] The Client's router port mapping result as sent in presence (see <see cref="PortMapInfo"/> for the cleaned form).</summary>
public sealed class PortMapIn
{
    public string? State { get; set; }
    public string? Via { get; set; }
    public List<PortMapPortIn>? Ports { get; set; }
}

/// <summary>One cab's game UDP port (48000 + seat) and the router port it was opened on (0 = not open).</summary>
public sealed class PortMapPortIn
{
    public int Port { get; set; }
    public int ExternalPort { get; set; }
    public bool Mapped { get; set; }
}

/// <summary>[2026-12-07] Cleaned router port mapping of a player's Client: a known state word, a known protocol word or null,
/// and up to 16 game ports with the router port each was opened on (0 = not open).</summary>
public sealed record PortMapInfo(string State, string? Via, IReadOnlyList<PortMapPort> Ports)
{
    private static readonly HashSet<string> States = new(StringComparer.Ordinal) { "mapped", "partial", "failed", "shared", "working" };
    private static readonly HashSet<string> Vias = new(StringComparer.Ordinal) { "UPnP", "PCP", "NAT-PMP" };

    /// <summary>Unknown state word or no report = null. Game ports outside 48001-48016 and router ports outside 0-65535 are dropped.</summary>
    public static PortMapInfo? Clean(PortMapIn? p)
    {
        if (p?.State is not { } st || !States.Contains(st)) return null;
        var ports = (p.Ports ?? new()).Where(x => x is { Port: >= 48001 and <= 48016, ExternalPort: >= 0 and <= 65535 }).Take(16)
            .Select(x => new PortMapPort(x.Port, x.Mapped ? x.ExternalPort : 0, x.Mapped && x.ExternalPort > 0)).ToList();
        return new PortMapInfo(st, p.Via is { } v && Vias.Contains(v) ? v : null, ports);
    }
}

/// <summary>One game port of a <see cref="PortMapInfo"/>.</summary>
public readonly record struct PortMapPort(int Port, int ExternalPort, bool Mapped);

/// <summary>
/// [2026-11-19] Bounds for the optional flair fields on presence and GET /players. Numbers only (master ids); names
/// come from the viewer's own label table. Anything out of range is dropped (0 = blank), never clamped into a wrong id.
/// </summary>
public static class PresenceFlair
{
    public const uint MaxMsId = 999_999;
    public const uint MaxBadgeId = 65_535;
    public const uint MaxGrade = 10;

    public static uint MsId(long v) => v is > 0 and <= MaxMsId ? (uint)v : 0;
    public static uint BadgeId(long v) => v is > 0 and <= MaxBadgeId ? (uint)v : 0;
    public static uint Grade(long v) => v is > 0 and <= MaxGrade ? (uint)v : 0;
    public static uint ClassId(long v) => v is > 0 and <= 4 ? (uint)v : 0;
    /// <summary>[2026-12-13] Player level 1..9999 (the Client has pictures for 1..1000); anything else is blank.</summary>
    public const uint MaxLevel = 9999;
    public static uint Level(long v) => v is > 0 and <= MaxLevel ? (uint)v : 0;
}

/// <summary>One public row of GET /players. No identifiers of any kind.</summary>
public sealed record PlayerListRow(
    [property: JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("mode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode,
    [property: JsonPropertyName("connection")] string Connection,
    [property: JsonPropertyName("quality")] string Quality,
    [property: JsonPropertyName("classId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] uint ClassId = 0,
    // [2026-11-19] versions the player's card server reported ("unknown" when it didn't, e.g. an older card server)
    [property: JsonPropertyName("clientVersion")] string ClientVersion = PlayerPresenceStore.Unknown,
    [property: JsonPropertyName("gameVersion")] string GameVersion = PlayerPresenceStore.Unknown,
    // [2026-11-19 flair] numbers only; left out when unknown (older card servers, or nothing set on the card)
    [property: JsonPropertyName("grade"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] uint Grade = 0,
    [property: JsonPropertyName("favMsId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] uint FavMsId = 0,
    [property: JsonPropertyName("badgeId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] uint BadgeId = 0,
    // [2026-11-20 quality] connection bars 1-5 measured by this server (null = not measured / bars off; never raw numbers)
    [property: JsonPropertyName("bars"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Bars = null,
    // [2026-11-20 region] the player's region tag (docs/REGIONS.md): [player region] their own pick, else this server's
    // RegionCode; "none" = they chose no region (show no chip, don't fall back); left out when neither is set
    [property: JsonPropertyName("region"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Region = null,
    // [2026-11-22 batch] the last measured ping (median probe RTT, whole ms) to this server, the number the bars come
    // from; left out when not measured / bars off. Older Clients ignore it.
    [property: JsonPropertyName("rttMs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RttMs = null,
    // [2026-12-13] the player's level (1..9999); left out when unknown or hidden. Older Clients ignore it.
    [property: JsonPropertyName("level"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] uint Level = 0)
{
    /// <summary>[2026-12-20 VPN tag] The player's Client said their game traffic goes through a VPN. Left out when not.</summary>
    [JsonPropertyName("vpn"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Vpn { get; init; }

    /// <summary>[2026-11-22 profiles] Opaque profile key, only for players who share their profile (GET /tag/profile/{key}).</summary>
    [JsonPropertyName("profileKey"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileKey { get; init; }

    /// <summary>[2026-12-08 presence] Idle rows: what the cab is doing ("menu", "offline", "practice", "training"; null = not known).</summary>
    [JsonPropertyName("activity"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Activity { get; init; }

    /// <summary>[2026-12-08 presence] The custom room this player searches or plays in (null = none).</summary>
    [JsonPropertyName("room"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlayerRoomRow? Room { get; init; }

    /// <summary>[2026-12-08 private rooms] The private room this player is in, redacted (room id, name if set, counts, mode,
    /// class range, open). Separate from <see cref="Room"/> so Clients built before it keep seeing the old "private room" pill.
    /// Never the code, member ids or names.</summary>
    [JsonPropertyName("privateRoom"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlayerRoomRow? PrivateRoom { get; init; }

    /// <summary>[relay indicator] true = this player's game data goes through the server relay in the current match. Only sent
    /// when true, and only by the server that carries the match's relay (absent = direct or unknown). Older Clients ignore it.</summary>
    [JsonPropertyName("relayed"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Relayed { get; init; }

    /// <summary>[2026-12-08 presence] true = between two searches (waiting in practice), still waiting for a match.</summary>
    [JsonPropertyName("waiting"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Waiting { get; init; }

    /// <summary>[2026-12-15 player list filter note] The wire pilot id of this row's player (0 = not known). Never serialized: only
    /// <see cref="PlayerFilterNote"/> reads it, to answer a viewer's POST /tag/players/filtered. A test keeps it out of the JSON.</summary>
    [JsonIgnore]
    public uint PilotId { get; init; }

    /// <summary>[2026-12-20 standing player list tags] false = this player's Client says its PC has no working IPv6. Sent only when
    /// false; left out when it has IPv6 or didn't say (older Client). Older Clients ignore it.</summary>
    [JsonPropertyName("ipv6"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Ipv6 { get; init; }

    /// <summary>[2026-12-20 standing player list tags] "closed" or "changed": this player's Client says its router didn't open the game
    /// port, or opened it on another port number. Left out when open or not known. Older Clients ignore it.</summary>
    [JsonPropertyName("portStatus"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PortStatus { get; init; }
}

/// <summary>Public GET /players reply. Totals plus a privacy-safe player list.</summary>
public sealed record PlayerListReply(
    [property: JsonPropertyName("service")] string Service,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("online")] int Online,
    [property: JsonPropertyName("searching")] int Searching,
    [property: JsonPropertyName("inMatch")] int InMatch,
    [property: JsonPropertyName("matches")] int Matches,
    [property: JsonPropertyName("updatedAt")] DateTime UpdatedAt,
    [property: JsonPropertyName("cacheSeconds")] int CacheSeconds,
    [property: JsonPropertyName("players")] IReadOnlyList<PlayerListRow> Players,
    [property: JsonPropertyName("truncated"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Truncated = false,
    [property: JsonPropertyName("region"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Region = null,
    [property: JsonPropertyName("searchingClassPartner")] int SearchingClassPartner = 0)
{
    /// <summary>[2026-12-08 presence] Today's public custom rooms kept by this server (no codes), so a Client can list and join
    /// them. Null when the server has none or rooms are off. Older Clients ignore it.</summary>
    [JsonPropertyName("publicRooms"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PlayerRoomRow>? PublicRooms { get; init; }
    /// <summary>[2026-12-08 private rooms] Today's private custom rooms, redacted (room id, name if set, counts, mode, class
    /// range, open; never the code, member ids or names). Only in replies to GET /players?privateRooms=1.</summary>
    [JsonPropertyName("privateRooms"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PlayerRoomRow>? PrivateRooms { get; init; }
    /// <summary>[2026-12-08 presence] Listed players in a custom room (searching or playing in one). Older servers omit it.</summary>
    [JsonPropertyName("inCustom")] public int? InCustom { get; init; }
    /// <summary>[2026-12-08 presence] Listed players whose Client reports the main menu.</summary>
    [JsonPropertyName("atMenu")] public int? AtMenu { get; init; }
    /// <summary>[2026-12-10 bars] true = this server measures connection bars for its player list (probes run and
    /// Bars.ShowOnPlayerList is on), even when the connection filter is off. false = it doesn't, so a Client shows no bars
    /// instead of "not measured yet". Always written by this version; older servers omit it.</summary>
    [JsonPropertyName("barsMeasured"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? BarsMeasured { get; init; }
}

/// <summary>Live cabinet from the matchmaker queue / recent rooms (internal; not serialized).</summary>
/// <param name="RoomTag">[2026-12-08 presence] Custom Match room id the cab searches / plays in (0 = not a custom room).</param>
/// <param name="HeldSince">[2026-12-08 presence] &gt; 0: not in the queue right now, but it searched at this time and is still
/// waiting for a match (practice between two searches). Display only: /status counts never include it.</param>
public readonly record struct LiveCabinet(uint AmId, string State, string WorldName, uint ClassId, long RoomTag = 0, double HeldSince = 0, bool Relayed = false);

/// <summary>
/// [exvs2-lobbies 2026-11-18] In-memory presence (card-in heartbeats) plus the matchmaker's searching / in-match
/// cabinets, assembled into a public list. Hidden reports are omitted entirely. Thread-safe.
/// </summary>
public sealed class PlayerPresenceStore
{
    public const int DefaultMaxPlayers = 200;
    public const double DefaultTtl = 90;
    public const string Unknown = "unknown";

    private readonly object _gate = new();
    private readonly Dictionary<uint, Held> _byPilot = new();
    /// <summary>[2026-11-20 status] Pilots whose presence lapsed (card out), with when: <see cref="CardIn"/> = false.</summary>
    private readonly Dictionary<uint, double> _gone = new();

    /// <summary>
    /// [2026-11-20 status] Is this pilot's card in? true = fresh presence, false = its card server reported it and then
    /// stopped (TTL lapsed: card out / Client closed; remembered for an hour), null = never reported here (old card
    /// server, or no card). /status and /players use it so players who left stop counting right away.
    /// </summary>
    /// <summary>[2026-11-20 status] When this pilot's card server last said a match of theirs ended (null = never).</summary>
    public double? MatchEndedAt(uint pilotId)
    {
        if (pilotId == 0) return null;
        lock (_gate) return _byPilot.TryGetValue(pilotId, out var h) && !double.IsNegativeInfinity(h.MatchEndedAt) ? h.MatchEndedAt : null;
    }

    public bool? CardIn(uint pilotId, double now, double ttl = DefaultTtl)
    {
        if (pilotId == 0) return null;
        if (ttl <= 0) ttl = DefaultTtl;
        lock (_gate)
        {
            if (_byPilot.TryGetValue(pilotId, out var h)) return now - h.At <= ttl;
            if (_gone.TryGetValue(pilotId, out var at)) { if (now - at <= 3600) return false; _gone.Remove(pilotId); }
            return null;
        }
    }

    private sealed class Held
    {
        public string Name = "";
        public bool Hidden;
        public string Connection = "unknown";
        public string Quality = "unknown";
        public uint ClassId;
        public string ClientVersion = Unknown;
        public string GameVersion = Unknown;
        public uint Grade, FavMsId, BadgeId;
        /// <summary>[2026-12-13] Player level (0 = unknown) and the card's other class board.</summary>
        public uint Level, AltClassId, AltGrade;
        public ConnPref Pref;
        public string? ProbeSession;
        public int MinBars;
        public bool NoWiden;
        public bool StrictWired;
        public int MaxP2pMs;
        public int AvoidLag;
        /// <summary>[2026-12-20 VPN tag / filter]</summary>
        public bool Vpn, ExcludeVpn;
        /// <summary>[2026-11-21 player region] "" / Auto = detect, <see cref="Exvs2.Master.Protocol.RegionCodes.None"/>, or a code.</summary>
        public string PlayerRegion = "";
        /// <summary>Last Auto-detected region (never an IP). Empty when unknown or the player picked a code / None.</summary>
        public string DetectedRegion = "";
        public bool SameRegion;
        public int MatchesDone;
        /// <summary>[2026-12-05 hook lock] Hook, bngrw.dll and lmgrw.dll keys ("" = unknown); every report replaces them.</summary>
        public string HookKey = "";
        public string CardDllKey = "";
        public string LmDllKey = "";
        public double MatchEndedAt = double.NegativeInfinity;
        /// <summary>[2026-12-06] Last netcode settings fingerprint reported (null = none).</summary>
        public string? Netcode;
        /// <summary>[2026-12-07] Last router port mapping reported (null = none).</summary>
        public PortMapInfo? PortMap;
        /// <summary>[2026-12-06 netcode active] Last exe hash / exe check / netcode-active values reported (null = not known).</summary>
        public string? ExeKey;
        public bool? ExeOk, NetActive, HookOk, ReaderOk;
        /// <summary>[2026-12-08 presence] Last activity word (null = not known) and when it started (this server's clock).</summary>
        public string? Activity;
        public double ActivityAt;
        /// <summary>[2026-12-20 standing player list tags] Last reported IPv6 (null = not known) and port status (null = not known).</summary>
        public bool? Ipv6;
        public string? PortStatus;
        public double At;
        /// <summary>[2026-12-17 operator player list] When this presence started, and the address its reports come from
        /// (memory only; shown only to operators with the player IP permission).</summary>
        public double Since;
        public string Ip = "";
    }

    public int Count
    {
        get { lock (_gate) return _byPilot.Count; }
    }

    public void Upsert(PresenceReport report, double now, System.Net.IPAddress? from = null)
    {
        if (report.PilotId == 0 || report.Leave) { if (report.Leave) Leave(report.PilotId, now); return; }
        lock (_gate)
        {
            if (!_byPilot.TryGetValue(report.PilotId, out var h))
                _byPilot[report.PilotId] = h = new Held { Since = now };
            if (from is not null) h.Ip = (from.IsIPv4MappedToIPv6 ? from.MapToIPv4() : from).ToString();
            _gone.Remove(report.PilotId);
            var name = TagInviteStore.CleanName(report.Name);
            if (name.Length > 0) h.Name = name;
            // [2026-12-07] The Client hide switch is retired: everyone shows. Older Clients may still send hidden.
            h.Hidden = false;
            h.Connection = NormBadge(report.Connection, "wired", "wifi", "unknown");
            h.Quality = NormBadge(report.Quality, "stable", "unstable", "unknown");
            var prevClass = h.ClassId;
            if (report.ClassId is > 0 and <= 4) h.ClassId = report.ClassId;
            // Omitted flair (null) keeps the previous value, like versions. Explicit 0 / out-of-range clears it.
            if (report.FavMsId.HasValue) h.FavMsId = PresenceFlair.MsId(report.FavMsId.Value);
            if (report.BadgeId.HasValue) h.BadgeId = PresenceFlair.BadgeId(report.BadgeId.Value);
            if (report.Grade.HasValue)
                h.Grade = h.ClassId > 0 ? PresenceFlair.Grade(report.Grade.Value) : 0;
            else if (h.ClassId != prevClass)
                h.Grade = 0; // grade belongs to the previous class
            // [2026-12-13] level, and the other class board (restated whole when sent; dropped when the main class moved and no new one came)
            if (report.Level.HasValue) h.Level = PresenceFlair.Level(report.Level.Value);
            if (report.AltClassId.HasValue)
            {
                h.AltClassId = PresenceFlair.ClassId(report.AltClassId.Value);
                h.AltGrade = h.AltClassId > 0 && report.AltGrade.HasValue ? PresenceFlair.Grade(report.AltGrade.Value) : 0;
            }
            else if (h.ClassId != prevClass) { h.AltClassId = 0; h.AltGrade = 0; }
            if (BuildInfo.CleanVersion(report.ClientVersion) is { } cv) h.ClientVersion = cv;
            if (BuildInfo.CleanVersion(report.GameVersion) is { } gv) h.GameVersion = gv;
            h.Pref = ConnectionFilter.ParsePref(report.ConnFilter);
            h.MinBars = ConnectionFilter.CleanMinBars(report.MinBars);
            h.NoWiden = report.NoWiden == true;
            h.StrictWired = report.StrictWired == true;
            h.MaxP2pMs = ConnectionFilter.CleanMaxP2pMs(report.MaxP2pPingMs);
            h.AvoidLag = ConnectionFilter.ParseAvoidLag(report.AvoidLagPairs);
            h.Vpn = report.Vpn == true;
            h.ExcludeVpn = report.ExcludeVpn == true;
            h.PlayerRegion = Exvs2.Master.Protocol.RegionCodes.CleanPlayer(report.Region);
            if (Exvs2.Master.Protocol.RegionCodes.IsAuto(h.PlayerRegion))
            {
                try
                {
                    var detected = Geo?.RegionOf(from);
                    if (!string.IsNullOrEmpty(detected)) h.DetectedRegion = detected;
                }
                catch (Exception) { /* a GeoIP failure must not drop presence; leave the last detection if any */ }
            }
            else h.DetectedRegion = "";
            h.SameRegion = ParseRegionFilter(report.RegionFilter);
            // [2026-12-05 hook lock] a Client that stops reporting a key goes back to unknown
            h.HookKey = HookLock.KeyOf(report.HookKey, report.HookSha256);
            h.CardDllKey = HookLock.Normalize(report.CardDllKey);
            h.LmDllKey = HookLock.Normalize(report.LmDllKey);
            // [2026-11-20 status] the counter rising (or restarting lower after a Client restart, when >0) = a match ended now
            if (report.MatchesDone is int md && md > 0 && md != h.MatchesDone) { h.MatchesDone = md; h.MatchEndedAt = now; }
            // [2026-12-06] the Client sends it on every report while known, so an omitted value clears it
            h.Netcode = NetcodeFingerprint.Clean(report.NetcodeProfile);
            // [2026-12-07] same: the Client sends it while it is known, so an omitted value clears it
            h.PortMap = PortMapInfo.Clean(report.PortMap);
            // [2026-12-06 netcode active] same: every report restates them, so an omitted value clears it
            h.ExeKey = NetcodeGate.CleanKey(report.ExeKey);
            h.ExeOk = report.ExeOk;
            h.NetActive = report.NetActive;
            h.HookOk = report.HookOk;
            h.ReaderOk = report.ReaderOk;
            // [2026-12-08 presence] every report restates it, so an omitted value clears it
            h.Activity = PresenceActivity.Clean(report.Activity);
            h.ActivityAt = h.Activity is null ? 0 : now - Math.Clamp(report.ActivityAgeSeconds ?? 0, 0, 3600);
            // [2026-12-20 standing player list tags] every report restates them, so an omitted value goes back to not known
            h.Ipv6 = report.Ipv6;
            h.PortStatus = PresencePortStatus.Clean(report.PortStatus);
            h.At = now;
        }
    }

    /// <summary>[2026-12-20 VPN tag / filter] Whether a pilot with fresh presence said they are on a VPN, and whether they exclude VPN users.
    /// (false, false) without fresh presence or for an older Client.</summary>
    public (bool Vpn, bool ExcludeVpn) VpnOf(uint pilotId, double now, double ttl)
    {
        if (pilotId == 0) return (false, false);
        if (ttl <= 0) ttl = DefaultTtl;
        lock (_gate)
        {
            if (!_byPilot.TryGetValue(pilotId, out var h) || now - h.At > ttl) return (false, false);
            return (h.Vpn, h.ExcludeVpn);
        }
    }

    /// <summary>
    /// [2026-11-21 leave] The card is out now: drop its presence and remember it as gone so CardIn is false
    /// (and /status drops the cabinet from online / in-match at once).
    /// </summary>
    public void Leave(uint pilotId, double now)
    {
        if (pilotId == 0) return;
        lock (_gate)
        {
            _byPilot.Remove(pilotId);
            _gone[pilotId] = now;
        }
    }

    /// <summary>[2026-12-06] Netcode settings fingerprint of a pilot with fresh presence (null = none reported, or no fresh presence).</summary>
    public string? NetcodeOf(uint pilotId, double now, double ttl = DefaultTtl)
    {
        if (pilotId == 0) return null;
        if (ttl <= 0) ttl = DefaultTtl;
        lock (_gate)
            return _byPilot.TryGetValue(pilotId, out var h) && now - h.At <= ttl ? h.Netcode : null;
    }

    /// <summary>[2026-12-07] Router port mapping of a pilot with fresh presence (null = none reported, or no fresh presence). Log use only.</summary>
    public PortMapInfo? PortMapOf(uint pilotId, double now, double ttl = DefaultTtl)
    {
        if (pilotId == 0) return null;
        if (ttl <= 0) ttl = DefaultTtl;
        lock (_gate)
            return _byPilot.TryGetValue(pilotId, out var h) && now - h.At <= ttl ? h.PortMap : null;
    }

    private static string? KnownVersion(string? v) => string.IsNullOrEmpty(v) || v == Unknown ? null : v;

    /// <summary>[2026-12-06 netcode active] What a pilot with fresh presence reported about their cab (null = no fresh presence).
    /// Individual values inside it are null when not reported.</summary>
    public NetcodeStatus? NetStatusOf(uint pilotId, double now, double ttl = DefaultTtl)
    {
        if (pilotId == 0) return null;
        if (ttl <= 0) ttl = DefaultTtl;
        lock (_gate)
            return _byPilot.TryGetValue(pilotId, out var h) && now - h.At <= ttl ? new NetcodeStatus(h.ExeKey, h.ExeOk, h.NetActive, h.HookOk, h.ReaderOk, KnownVersion(h.ClientVersion)) : null;
    }

    /// <summary>[2026-12-06 netcode active] The last stored values, ignoring freshness (for "changed" logging only).</summary>
    public NetcodeStatus? LastNetStatusOf(uint pilotId)
    {
        lock (_gate) return _byPilot.TryGetValue(pilotId, out var h) ? new NetcodeStatus(h.ExeKey, h.ExeOk, h.NetActive, h.HookOk, h.ReaderOk, KnownVersion(h.ClientVersion)) : null;
    }

    internal PartnerNetcodeEvidence? PartnerNetcodeOf(uint pilotId, double now, double ttl)
    {
        if (pilotId == 0) return null;
        if (ttl <= 0) ttl = DefaultTtl;
        lock (_gate)
            return _byPilot.TryGetValue(pilotId, out var h) && now - h.At < ttl
                ? new PartnerNetcodeEvidence(
                    new NetcodeStatus(h.ExeKey, h.ExeOk, h.NetActive, h.HookOk, h.ReaderOk, KnownVersion(h.ClientVersion)),
                    h.Netcode, new DllSet(h.HookKey, h.CardDllKey, h.LmDllKey), ttl - Math.Max(0, now - h.At))
                : null;
    }

    /// <summary>[2026-12-06] The last stored fingerprint, ignoring freshness (for "changed" logging only).</summary>
    public string? LastNetcodeOf(uint pilotId)
    {
        lock (_gate) return _byPilot.TryGetValue(pilotId, out var h) ? h.Netcode : null;
    }

    /// <summary>[2026-12-05 hook lock] The hook key a pilot with fresh presence reported (<see cref="HookLock.Unknown"/> when none or stale).</summary>
    public string HookKeyOf(uint pilotId, double now, double ttl = DefaultTtl) => DllsOf(pilotId, now, ttl).Hook;

    /// <summary>[2026-12-05 hook lock] Hook, bngrw.dll and lmgrw.dll keys for a pilot with fresh presence (all unknown when none or stale).</summary>
    public DllSet DllsOf(uint pilotId, double now, double ttl = DefaultTtl)
    {
        if (pilotId == 0) return DllSet.Empty;
        if (ttl <= 0) ttl = DefaultTtl;
        lock (_gate)
            return _byPilot.TryGetValue(pilotId, out var h) && now - h.At <= ttl
                ? new DllSet(h.HookKey, h.CardDllKey, h.LmDllKey)
                : DllSet.Empty;
    }

    /// <summary>[2026-11-20] Bind a pilot's presence to a probe session (null clears it).</summary>
    public void SetProbeSession(uint pilotId, string? session)
    {
        lock (_gate)
            if (_byPilot.TryGetValue(pilotId, out var h)) h.ProbeSession = session;
    }

    /// <summary>[2026-11-20] Reported connection, filter and probe session of a pilot with fresh presence (else null).</summary>
    public (LinkKind Reported, ConnPref Pref, string? ProbeSession)? ConnOf(uint pilotId, double now, double ttl) =>
        PrefsOf(pilotId, now, ttl) is { } p ? (p.Reported, p.Pref, p.ProbeSession) : null;

    /// <summary>[2026-11-20 quality] <see cref="ConnOf"/> plus the minimum-bars filter and the never-widen choice.</summary>
    public (LinkKind Reported, ConnPref Pref, string? ProbeSession, int MinBars, bool NoWiden, bool StrictWired, int MaxP2pMs, int AvoidLag)? PrefsOf(uint pilotId, double now, double ttl)
    {
        if (pilotId == 0) return null;
        if (ttl <= 0) ttl = DefaultTtl;
        lock (_gate)
        {
            if (!_byPilot.TryGetValue(pilotId, out var h) || now - h.At > ttl) return null;
            return (ConnectionFilter.ParseKind(h.Connection), h.Pref, h.ProbeSession, h.MinBars, h.NoWiden, h.StrictWired, h.MaxP2pMs, h.AvoidLag);
        }
    }

    /// <summary>[2026-11-20 current room] The public profile of a pilot with fresh presence (else null), for the room view
    /// their own room's players see: name, hidden switch, flair and the relay quality word. No ids, no addresses.</summary>
    public SeatProfile? ProfileOf(uint pilotId, double now, double ttl)
    {
        if (pilotId == 0) return null;
        if (ttl <= 0) ttl = DefaultTtl;
        lock (_gate)
        {
            if (!_byPilot.TryGetValue(pilotId, out var h) || now - h.At > ttl) return null;
            return h.Hidden ? new SeatProfile(null, true, 0, 0, 0, h.Quality)
                : new SeatProfile(string.IsNullOrEmpty(h.Name) ? null : h.Name, false, h.FavMsId, h.ClassId, h.ClassId > 0 ? h.Grade : 0, h.Quality) { ProfileKey = PKey(pilotId, now), PilotId = pilotId };
        }
    }

    /// <summary>[2026-11-20 player region] "same" (also "same-region", "mine") = only my region; anything else = any.</summary>
    public static bool ParseRegionFilter(string? s) =>
        (s ?? "").Trim().ToLowerInvariant().Replace("_", "-") is "same" or "same-region" or "mine";

    /// <summary>[2026-11-20 player region] The region a pilot with fresh presence matches as (own pick, else this
    /// server's; null = None / unset = counts as any) and their "same region only" choice. Null without fresh presence.</summary>
    public (string? Region, bool SameRegion)? RegionOf(uint pilotId, double now, double ttl)
    {
        if (pilotId == 0) return null;
        if (ttl <= 0) ttl = DefaultTtl;
        lock (_gate)
        {
            if (!_byPilot.TryGetValue(pilotId, out var h) || now - h.At > ttl) return null;
            return (Exvs2.Master.Protocol.RegionCodes.Resolve(h.PlayerRegion, h.DetectedRegion), h.SameRegion);
        }
    }

    private string? ServerRegion()
    {
        try { return Exvs2.Master.Protocol.RegionCodes.Clean(RegionCode?.Invoke()) is { Length: > 0 } rc ? rc : null; }
        catch (Exception) { return null; }
    }

    /// <summary>[2026-11-21 player region] The row's "region": the player's own pick, "none" when they chose None,
    /// Auto-detected region, or null (no chip). Never the server's region — that stays on the reply's top-level region.</summary>
    private static string? RowRegion(Held? h, string? server) =>
        h?.PlayerRegion == Exvs2.Master.Protocol.RegionCodes.None ? "none"
            : Exvs2.Master.Protocol.RegionCodes.Resolve(h?.PlayerRegion, h?.DetectedRegion);

    /// <summary>The region this pilot should show (pick or Auto-detected), or "" when none / unknown. Never an IP,
    /// never the server's region.</summary>
    public string ShownOf(uint pilotId, double now, double ttl)
    {
        if (ttl <= 0) ttl = DefaultTtl;
        lock (_gate)
        {
            if (!_byPilot.TryGetValue(pilotId, out var h) || now - h.At > ttl) return "";
            if (h.PlayerRegion == Exvs2.Master.Protocol.RegionCodes.None) return "";
            return Exvs2.Master.Protocol.RegionCodes.Shown(h.PlayerRegion, h.DetectedRegion);
        }
    }

    /// <summary>[2026-11-20 quality] Measured link per pilot for GET /players: the word (wired / wifi / unknown) the
    /// matchmaker filters on and the bars (0 = not measured). Null = show what the card server reported (probes off).</summary>
    public Func<uint, double, (string Link, int Bars, double? RttMs)?>? MeasuredLink { get; set; }

    /// <summary>[2026-11-20 region] This server's region code (operator setting, read per build so a change in Settings
    /// shows at once). It is the reply's top-level "region" (the "via" label). It is not stamped onto player rows.</summary>
    public Func<string?>? RegionCode { get; set; }

    /// <summary>[2026-12-10 bars] Whether this server measures bars for GET /players (reply "barsMeasured"). Set by Program;
    /// null = not said.</summary>
    public Func<bool>? BarsMeasured { get; set; }

    /// <summary>[2026-11-22 profiles] Profile key of a pilot who shares a profile (null = not sharing). Set by Program.</summary>
    public Func<uint, double, string?>? ProfileKeyOf { get; set; }

    /// <summary>[2026-12-16 player list level] Level from the pilot's stored profile summary (0 = none). Set by Program.</summary>
    public Func<uint, double, uint>? ProfileLevelOf { get; set; }

    /// <summary>[2026-12-16 player list level] The level the row shows: the one presence reported, else the one in the same
    /// profile summary the profile viewer shows. A Client before pre.13 sends no presence level, and any Client sends 0 when the
    /// card's "Show player level" setting is off, while the profile summary always carries the level.</summary>
    private uint RowLevel(Held? h, uint pilot, double now)
    {
        if (h is { Level: > 0 }) return h.Level;
        if (ProfileLevelOf is null || pilot == 0) return h?.Level ?? 0;
        try { var lv = ProfileLevelOf(pilot, now); return lv > 0 ? PresenceFlair.Level(lv) : h?.Level ?? 0; }
        catch (Exception) { return h?.Level ?? 0; }
    }

    private string? PKey(uint pilot, double now)
    {
        if (ProfileKeyOf is null || pilot == 0) return null;
        try { return ProfileKeyOf(pilot, now); } catch (Exception) { return null; }
    }

    /// <summary>[2026-11-21] Coarse GeoIP used for Auto. Null = no detection (Auto shows no chip, not the server's region).</summary>
    public ServerInfinite.PlayerList.IGeoRegionLookup? Geo { get; set; }

    public static string NormBadge(string? value, string a, string b, string fallback)
    {
        var v = (value ?? "").Trim().ToLowerInvariant();
        return v == a || v == b ? v : fallback;
    }

    /// <summary>[2026-12-17 operator player list] Every fresh presence (hidden ones too) with the fields the operator page
    /// needs. One copy under the lock; callers cache it (OperatorPlayerList), so the matchmaker never waits on the page.</summary>
    public List<OperatorPresence> OperatorSnapshot(double now, double ttl)
    {
        if (ttl <= 0) ttl = DefaultTtl;
        lock (_gate)
        {
            var list = new List<OperatorPresence>(_byPilot.Count);
            foreach (var (id, h) in _byPilot)
            {
                if (now - h.At > ttl) continue;
                var region = !string.IsNullOrEmpty(h.DetectedRegion) ? h.DetectedRegion : h.PlayerRegion;
                list.Add(new OperatorPresence(id, h.Name, h.Level, h.ClassId, h.Grade, h.ClientVersion, h.GameVersion,
                    string.IsNullOrEmpty(h.HookKey) ? "" : h.HookKey, h.Connection, region ?? "", h.Activity, h.Since, h.At, h.Ip, h.Vpn,
                    h.Ipv6 == false ? false : null, h.PortStatus is PresencePortStatus.Closed or PresencePortStatus.Changed ? h.PortStatus : null));
            }
            return list;
        }
    }

    public PlayerListReply Build(Matchmaker.StatusCounts counts, IReadOnlyList<LiveCabinet> live, double now,
        double ttl, int maxPlayers, string version, int cacheSeconds, DateTime updatedAt)
    {
        if (ttl <= 0) ttl = DefaultTtl;
        if (maxPlayers <= 0) maxPlayers = DefaultMaxPlayers;
        List<PlayerListRow> rows;
        bool truncated;
        int inCustom, atMenu;
        var region = ServerRegion();
        lock (_gate)
        {
            foreach (var id in _byPilot.Where(kv => now - kv.Value.At > ttl).Select(kv => kv.Key).ToList())
            { _byPilot.Remove(id); _gone[id] = now; }
            if (_gone.Count > 8192)
                foreach (var id in _gone.OrderBy(kv => kv.Value).Take(_gone.Count - 4096).Select(kv => kv.Key).ToList()) _gone.Remove(id);

            var used = new HashSet<uint>();
            var searching = new List<PlayerListRow>();
            var inMatch = new List<PlayerListRow>();
            var idle = new List<PlayerListRow>();

            var utc = DateTime.UtcNow;
            foreach (var cab in live)
            {
                Held? h = null;
                if (cab.AmId != 0) _byPilot.TryGetValue(cab.AmId, out h);
                if (h is { Hidden: true })
                {
                    if (cab.AmId != 0) used.Add(cab.AmId);
                    continue;
                }
                // [2026-12-08 presence] a held search ends when the Client says the cab went back to the main menu after it
                if (cab.HeldSince > 0 && h is { Activity: PresenceActivity.Menu } && h.ActivityAt > cab.HeldSince) continue;
                if (cab.AmId != 0) used.Add(cab.AmId);
                var row = ToRow(h, cab.State, string.IsNullOrEmpty(cab.WorldName) ? null : cab.WorldName,
                    cab.ClassId, Measured(cab.AmId, h, now), RowRegion(h, region), RowLevel(h, cab.AmId, now)) with
                {
                    ProfileKey = h is null ? null : PKey(cab.AmId, now),
                    PilotId = h is null ? 0 : cab.AmId,
                    Room = RoomRow(cab.RoomTag, utc),
                    PrivateRoom = PrivateRow(cab.RoomTag, utc),
                    Waiting = cab.HeldSince > 0 ? true : null,
                    Relayed = cab.Relayed ? true : null,
                    Vpn = h is { Vpn: true },
                };
                if (cab.State == "searching") searching.Add(row);
                else inMatch.Add(row);
            }

            foreach (var kv in _byPilot)
            {
                if (used.Contains(kv.Key) || kv.Value.Hidden) continue;
                idle.Add(ToRow(kv.Value, "idle", null, 0, Measured(kv.Key, kv.Value, now), RowRegion(kv.Value, region), RowLevel(kv.Value, kv.Key, now)) with
                {
                    ProfileKey = PKey(kv.Key, now),
                    PilotId = kv.Key,
                    Activity = kv.Value.Activity,
                    Vpn = kv.Value.Vpn,
                });
            }

            var all = new List<PlayerListRow>(searching.Count + inMatch.Count + idle.Count);
            all.AddRange(searching);
            all.AddRange(inMatch);
            all.AddRange(idle);
            inCustom = all.Count(r => r.Room is not null);
            atMenu = all.Count(r => r.Activity == PresenceActivity.Menu);
            truncated = all.Count > maxPlayers;
            rows = truncated ? all.Take(maxPlayers).ToList() : all;
        }

        IReadOnlyList<PlayerRoomRow>? pub = null;
        try { pub = PublicRooms?.Invoke(); } catch (Exception) { pub = null; }
        return new PlayerListReply(MatchmakerStatus.ServiceName, version, counts.Online, counts.Searching,
            counts.InMatch, counts.Matches, updatedAt, cacheSeconds, rows, truncated, region, counts.SearchingClassPartner)
        { PublicRooms = pub is { Count: > 0 } ? pub : null, InCustom = inCustom, AtMenu = atMenu, BarsMeasured = BarsMeasuredFlag() };
    }

    private bool? BarsMeasuredFlag()
    {
        if (BarsMeasured is null) return null;
        try { return BarsMeasured(); } catch (Exception) { return null; }
    }

    /// <summary>[2026-12-08 presence] Custom room by id (local store, or a copy of another server's room). Set by Program.</summary>
    public Func<long, CustomRoom?>? RoomLookup { get; set; }

    /// <summary>[2026-12-08 private rooms] Today's private custom rooms (redacted: no code, member ids or names), sent only when
    /// the caller asks (?privateRooms=1). Set by Program (null = off).</summary>
    public Func<IReadOnlyList<PlayerRoomRow>?>? PrivateRooms { get; set; }

    /// <summary>True when the operator turned room listing off (ListPublicRooms): then no private handles on player rows either.</summary>
    public Func<bool>? RoomsListingOff { get; set; }

    public IReadOnlyList<PlayerRoomRow>? PrivateRoomList()
    {
        try { var l = PrivateRooms?.Invoke(); return l is { Count: > 0 } ? l : null; } catch (Exception) { return null; }
    }

    /// <summary>The redacted private-room row for a player's custom room tag: null unless the tag is a private room (tag type 2)
    /// this server knows.</summary>
    public PlayerRoomRow? PrivateRow(long roomTag, DateTime utc)
    {
        if (roomTag <= 0 || RoomsListingOff?.Invoke() == true) return null;
        CustomRoom? r;
        try { r = RoomLookup?.Invoke(roomTag); } catch (Exception) { r = null; }
        return r is null || r.TagType != 2 ? null : PlayerRoomRow.Locked(r, utc);
    }

    /// <summary>[2026-12-08 presence] Today's public rooms for the reply. Set by Program (null = none listed).</summary>
    public Func<IReadOnlyList<PlayerRoomRow>?>? PublicRooms { get; set; }

    private PlayerRoomRow? RoomRow(long roomTag, DateTime utc)
    {
        if (roomTag <= 0) return null;
        CustomRoom? r;
        try { r = RoomLookup?.Invoke(roomTag); } catch (Exception) { r = null; }
        // a room this server can't read (another server's, not cached here): a custom room, kind unknown, so treated as private
        return r is null ? new PlayerRoomRow(PlayerRoomRow.Private) : PlayerRoomRow.Of(r, utc);
    }

    private (string Link, int Bars, double? RttMs)? Measured(uint pilot, Held? h, double now)
    {
        if (MeasuredLink is null || pilot == 0 || h is null) return null;
        try { return MeasuredLink(pilot, now); } catch (Exception) { return null; }
    }

    private static PlayerListRow ToRow(Held? h, string state, string? mode, uint liveClass, (string Link, int Bars, double? RttMs)? measured = null, string? region = null, uint level = 0)
    {
        var name = h is null || string.IsNullOrEmpty(h.Name) ? null : h.Name;
        // [2026-11-20 quality] with probes on, the list shows the server's own word, not the card server's badge
        var connection = measured?.Link ?? h?.Connection ?? "unknown";
        var quality = h?.Quality ?? "unknown";
        // [2026-11-19] the class the cab is searching / playing with wins (it is the mode being played); otherwise the
        // card's own class from presence (so idle players show theirs too). Grade only goes with the card's class.
        liveClass = PresenceFlair.ClassId(liveClass);
        var cardClass = h?.ClassId ?? 0;
        var classId = liveClass > 0 ? liveClass : cardClass;
        // [2026-12-13] the grade that goes with the class shown: the card's main board, or its other board when that is the class being played
        var grade = h is null || classId == 0 ? 0 : classId == cardClass ? h.Grade : classId == h.AltClassId ? h.AltGrade : 0;
        return new PlayerListRow(name, state, mode, connection, quality, classId,
            h?.ClientVersion ?? Unknown, h?.GameVersion ?? Unknown, grade, h?.FavMsId ?? 0, h?.BadgeId ?? 0, measured?.Bars, region,
            measured?.RttMs is double r && r is >= 0 and <= 5000 && measured?.Bars > 0 ? (int)Math.Round(r) : null,
            level) with
        {
            // [2026-12-20 standing player list tags] only the tag-worthy values leave the server
            Ipv6 = h?.Ipv6 == false ? false : null,
            PortStatus = h?.PortStatus is PresencePortStatus.Closed or PresencePortStatus.Changed ? h.PortStatus : null,
        };
    }
}

/// <summary>[2026-12-17 operator player list] One presence as the operator page sees it. <see cref="Ip"/> is only sent
/// to operators allowed to see player IPs.</summary>
public sealed record OperatorPresence(uint PilotId, string Name, uint Level, uint ClassId, uint Grade, string ClientVersion,
    string GameVersion, string HookKey, string Connection, string Region, string? Activity, double Since, double LastReport, string Ip,
    // [2026-12-20 VPN tag]
    bool Vpn = false,
    // [2026-12-20 standing player list tags] false = no working IPv6 (null = has it or not known); "closed" / "changed" (null = open or not known)
    bool? Ipv6 = null, string? PortStatus = null);
