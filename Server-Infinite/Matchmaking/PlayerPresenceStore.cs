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
    /// <summary>[2026-11-22 profiles] Optional: "Share my profile with other players". false = drop any shared profile
    /// now; true = <see cref="Profile"/> is shared; omitted (older card servers) = no change.</summary>
    public bool? ShareProfile { get; set; }
    /// <summary>[2026-11-22 profiles] Optional profile summary (see <see cref="ProfileSummaryIn"/>), only with ShareProfile.</summary>
    public ProfileSummaryIn? Profile { get; set; }
    /// <summary>[2026-12-06] Optional netcode settings fingerprint of the cab this card is in (<see cref="NetcodeFingerprint"/>).
    /// Omitted or malformed = missing: compatible with everyone.</summary>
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
    [property: JsonPropertyName("rttMs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RttMs = null)
{
    /// <summary>[2026-11-22 profiles] Opaque profile key, only for players who share their profile (GET /tag/profile/{key}).</summary>
    [JsonPropertyName("profileKey"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileKey { get; init; }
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
    [property: JsonPropertyName("region"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Region = null);

/// <summary>Live cabinet from the matchmaker queue / recent rooms (internal; not serialized).</summary>
public readonly record struct LiveCabinet(uint AmId, string State, string WorldName, uint ClassId);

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
        public ConnPref Pref;
        public string? ProbeSession;
        public int MinBars;
        public bool NoWiden;
        public bool StrictWired;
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
        public bool? ExeOk, NetActive;
        public double At;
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
                _byPilot[report.PilotId] = h = new Held();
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
            if (BuildInfo.CleanVersion(report.ClientVersion) is { } cv) h.ClientVersion = cv;
            if (BuildInfo.CleanVersion(report.GameVersion) is { } gv) h.GameVersion = gv;
            h.Pref = ConnectionFilter.ParsePref(report.ConnFilter);
            h.MinBars = ConnectionFilter.CleanMinBars(report.MinBars);
            h.NoWiden = report.NoWiden == true;
            h.StrictWired = report.StrictWired == true;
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
            h.At = now;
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

    /// <summary>[2026-12-06 netcode active] What a pilot with fresh presence reported about their cab (null = no fresh presence).
    /// Individual values inside it are null when not reported.</summary>
    public NetcodeStatus? NetStatusOf(uint pilotId, double now, double ttl = DefaultTtl)
    {
        if (pilotId == 0) return null;
        if (ttl <= 0) ttl = DefaultTtl;
        lock (_gate)
            return _byPilot.TryGetValue(pilotId, out var h) && now - h.At <= ttl ? new NetcodeStatus(h.ExeKey, h.ExeOk, h.NetActive) : null;
    }

    /// <summary>[2026-12-06 netcode active] The last stored values, ignoring freshness (for "changed" logging only).</summary>
    public NetcodeStatus? LastNetStatusOf(uint pilotId)
    {
        lock (_gate) return _byPilot.TryGetValue(pilotId, out var h) ? new NetcodeStatus(h.ExeKey, h.ExeOk, h.NetActive) : null;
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
    public (LinkKind Reported, ConnPref Pref, string? ProbeSession, int MinBars, bool NoWiden, bool StrictWired)? PrefsOf(uint pilotId, double now, double ttl)
    {
        if (pilotId == 0) return null;
        if (ttl <= 0) ttl = DefaultTtl;
        lock (_gate)
        {
            if (!_byPilot.TryGetValue(pilotId, out var h) || now - h.At > ttl) return null;
            return (ConnectionFilter.ParseKind(h.Connection), h.Pref, h.ProbeSession, h.MinBars, h.NoWiden, h.StrictWired);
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
                : new SeatProfile(string.IsNullOrEmpty(h.Name) ? null : h.Name, false, h.FavMsId, h.ClassId, h.ClassId > 0 ? h.Grade : 0, h.Quality) { ProfileKey = PKey(pilotId, now) };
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

    /// <summary>[2026-11-22 profiles] Profile key of a pilot who shares a profile (null = not sharing). Set by Program.</summary>
    public Func<uint, double, string?>? ProfileKeyOf { get; set; }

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

    public PlayerListReply Build(Matchmaker.StatusCounts counts, IReadOnlyList<LiveCabinet> live, double now,
        double ttl, int maxPlayers, string version, int cacheSeconds, DateTime updatedAt)
    {
        if (ttl <= 0) ttl = DefaultTtl;
        if (maxPlayers <= 0) maxPlayers = DefaultMaxPlayers;
        List<PlayerListRow> rows;
        bool truncated;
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

            foreach (var cab in live)
            {
                Held? h = null;
                if (cab.AmId != 0) _byPilot.TryGetValue(cab.AmId, out h);
                if (h is { Hidden: true })
                {
                    if (cab.AmId != 0) used.Add(cab.AmId);
                    continue;
                }
                if (cab.AmId != 0) used.Add(cab.AmId);
                var row = ToRow(h, cab.State, string.IsNullOrEmpty(cab.WorldName) ? null : cab.WorldName,
                    cab.ClassId, Measured(cab.AmId, h, now), RowRegion(h, region)) with { ProfileKey = h is null ? null : PKey(cab.AmId, now) };
                if (cab.State == "searching") searching.Add(row);
                else inMatch.Add(row);
            }

            foreach (var kv in _byPilot)
            {
                if (used.Contains(kv.Key) || kv.Value.Hidden) continue;
                idle.Add(ToRow(kv.Value, "idle", null, 0, Measured(kv.Key, kv.Value, now), RowRegion(kv.Value, region)) with { ProfileKey = PKey(kv.Key, now) });
            }

            var all = new List<PlayerListRow>(searching.Count + inMatch.Count + idle.Count);
            all.AddRange(searching);
            all.AddRange(inMatch);
            all.AddRange(idle);
            truncated = all.Count > maxPlayers;
            rows = truncated ? all.Take(maxPlayers).ToList() : all;
        }

        return new PlayerListReply(MatchmakerStatus.ServiceName, version, counts.Online, counts.Searching,
            counts.InMatch, counts.Matches, updatedAt, cacheSeconds, rows, truncated, region);
    }

    private (string Link, int Bars, double? RttMs)? Measured(uint pilot, Held? h, double now)
    {
        if (MeasuredLink is null || pilot == 0 || h is null) return null;
        try { return MeasuredLink(pilot, now); } catch (Exception) { return null; }
    }

    private static PlayerListRow ToRow(Held? h, string state, string? mode, uint liveClass, (string Link, int Bars, double? RttMs)? measured = null, string? region = null)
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
        var grade = h is not null && classId > 0 && classId == cardClass ? h.Grade : 0;
        return new PlayerListRow(name, state, mode, connection, quality, classId,
            h?.ClientVersion ?? Unknown, h?.GameVersion ?? Unknown, grade, h?.FavMsId ?? 0, h?.BadgeId ?? 0, measured?.Bars, region,
            measured?.RttMs is double r && r is >= 0 and <= 5000 && measured?.Bars > 0 ? (int)Math.Round(r) : null);
    }
}
