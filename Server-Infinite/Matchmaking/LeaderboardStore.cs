using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ServerInfinite.Matchmaking;

/// <summary>[exvs2-lobbies 2026-11-16] Board ids (URL form) and their display names.</summary>
public static class LeaderboardBoards
{
    public const string ClassSolo = "class-solo";
    public const string ClassTeam = "class-team";
    public const string Mix = "mix";
    public static readonly string[] All = { ClassSolo, ClassTeam, Mix };

    public static string? Normalize(string? board)
    {
        var b = (board ?? "").Trim().ToLowerInvariant().Replace('_', '-');
        return b switch
        {
            "class-solo" or "classsolo" or "solo" => ClassSolo,
            "class-team" or "classteam" or "team" => ClassTeam,
            "mix" or "free" or "freesolo" or "mix-match" => Mix,
            _ => null,
        };
    }

    public static bool IsClass(string board) => board is ClassSolo or ClassTeam;

    /// <summary>[2026-11-23 fed-release] The board a matchmaking world's results count on (as the card server's own
    /// counters: Class solo / Class team / Free = mix), null = a world no board counts.</summary>
    public static string? OfWorld(int world) => world switch
    {
        13 => ClassSolo,
        14 or 22 => ClassTeam,
        18 or 19 or 20 or 21 or 23 or 25 => Mix,
        _ => null,
    };
}

/// <summary>One card's record on one board, as a card server reports it.</summary>
public sealed class LeaderboardStats
{
    public uint Wins { get; set; }
    public uint Losses { get; set; }
    /// <summary>Class boards: 1 Pilot, 2 Valiant, 3 Ace, 4 Extreme (0 = unknown).</summary>
    public uint ClassId { get; set; }
    /// <summary>Class boards: grade inside the class (10 -> 1, 0 = not reported).</summary>
    public uint Grade { get; set; }
    /// <summary>Class boards: class rate.</summary>
    public float Rate { get; set; }
    /// <summary>Most played suit on this board (master suit id, 0 = unknown).</summary>
    public uint TopSuitId { get; set; }

    [JsonIgnore] public uint Matches => Wins + Losses;
}

/// <summary>One card in a snapshot. <see cref="Key"/> is an opaque salted hash made by the card server.</summary>
public sealed class LeaderboardEntryIn
{
    public string Key { get; set; } = "";
    /// <summary>[2026-11-23 fed-release] Optional: the card's wire pilot id. Kept on this matchmaker only (never shown),
    /// so a result claim that names only the pilot (older card servers) still moves the right row under the confirm
    /// gate. Taken only when the id carries the submitting card server's own prefix.</summary>
    /// It is the id the matchmaker already sees in every match and claim; only the link to the opaque key is new.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? PilotId { get; set; }
    public string Name { get; set; } = "";
    public bool Hidden { get; set; }
    public LeaderboardStats? ClassSolo { get; set; }
    public LeaderboardStats? ClassTeam { get; set; }
    public LeaderboardStats? Mix { get; set; }
    /// <summary>[2026-12-13 suit usage] Optional: this card's online suit and burst counts (all boards together), counts only.
    /// Only ever shown summed with other cards (<see cref="LeaderboardStore.Usage"/>); older Clients send none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LeaderboardUsageIn? Usage { get; set; }
}

/// <summary>
/// [2026-12-13 suit usage] One card's suit and burst usage in a snapshot. Each row is <c>[id, battles, wins]</c> (a master suit id,
/// or a burst type 0 Extend / 1 Fighting / 2 Shooting). Counts only: no name, key or match is attached to a row.
/// </summary>
public sealed class LeaderboardUsageIn
{
    public List<long[]>? Suits { get; set; }
    public List<long[]>? Bursts { get; set; }
}

/// <summary>One suit or burst type in <see cref="LeaderboardUsagePage"/>: battles, wins and win rate in percent (one decimal).</summary>
public sealed class LeaderboardUsageRow
{
    public uint Id { get; set; }
    public long Battles { get; set; }
    public long Wins { get; set; }
    public double WinRate { get; set; }
}

/// <summary>
/// [2026-12-13 suit usage] GET /leaderboard/usage: this matchmaker's suit and burst usage summed over the cards it holds a
/// snapshot for. Counts only (no names, keys or ids). <see cref="Available"/> is false when fewer than <see cref="MinCards"/>
/// cards shared usage, so a handful of players can't be told apart.
/// </summary>
public sealed class LeaderboardUsagePage
{
    public bool Available { get; set; }
    /// <summary>One plain line when <see cref="Available"/> is false.</summary>
    public string? Reason { get; set; }
    public int MinCards { get; set; }
    /// <summary>Cards that shared usage and are counted here.</summary>
    public int Cards { get; set; }
    /// <summary>Battles counted (the sum of the burst-type battles: every battle uses exactly one burst type).</summary>
    public long Battles { get; set; }
    public DateTime? UpdatedUtc { get; set; }
    public List<LeaderboardUsageRow> Suits { get; set; } = new();
    public List<LeaderboardUsageRow> Bursts { get; set; } = new();
}

/// <summary>POST /tag/leaderboard/submit body.</summary>
public sealed class LeaderboardSubmission
{
    public int Version { get; set; } = 1;
    public uint ServerId { get; set; }
    /// <summary>When the card server built the snapshot (unix ms, its clock). Older or equal = stale, ignored.</summary>
    public long GeneratedUnixMs { get; set; }
    /// <summary>Full snapshot: this server's cards not in it are removed.</summary>
    public bool Full { get; set; } = true;
    public List<LeaderboardEntryIn> Entries { get; set; } = new();
}

public sealed class LeaderboardSubmitResult
{
    public bool Ok { get; set; }
    public bool Stale { get; set; }
    public int Accepted { get; set; }
    public int Rejected { get; set; }
    public int Removed { get; set; }
    public string? Error { get; set; }
    /// <summary>HTTP status the controller should answer (200 / 400 / 404 / 429 / 507).</summary>
    [JsonIgnore] public int Status { get; set; } = 200;
}

/// <summary>A public row: only the name and numbers (never the key or the card server).</summary>
public sealed class LeaderboardRow
{
    public int Rank { get; set; }
    /// <summary>Player name; null when the player hid it.</summary>
    public string? Name { get; set; }
    public bool Hidden { get; set; }
    public uint ClassId { get; set; }
    public uint Grade { get; set; }
    public float Rate { get; set; }
    public uint Wins { get; set; }
    public uint Losses { get; set; }
    public uint Matches { get; set; }
    /// <summary>Win rate in percent, one decimal.</summary>
    public double WinRate { get; set; }
    public uint TopSuitId { get; set; }
    /// <summary>[2026-12-17 friend id] The player's Friend ID (wire pilot id), when the row's snapshot carried one and the player
    /// shows a name. Left out otherwise (older snapshots, hidden players). Older Clients ignore it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public uint PilotId { get; set; }
}

public sealed class LeaderboardPage
{
    public string Board { get; set; } = "";
    public string Region { get; set; } = "";
    public int MinMatches { get; set; }
    /// <summary>Players that meet <see cref="MinMatches"/> (may exceed the rows returned).</summary>
    public int Ranked { get; set; }
    public DateTime? UpdatedUtc { get; set; }
    public List<LeaderboardRow> Rows { get; set; } = new();
    /// <summary>[2026-11-23 result-fixes] Players with at least one match but fewer than <see cref="MinMatches"/>,
    /// when <see cref="ShowProvisional"/> is on. Ranked <see cref="Rows"/> are unchanged.</summary>
    public bool ShowProvisional { get; set; }
    public int ProvisionalCount { get; set; }
    public List<LeaderboardRow> Provisional { get; set; } = new();
}

/// <summary>
/// [exvs2-lobbies 2026-11-16] Global leaderboard store on the matchmaker (the process that owns /tag). Rows are keyed
/// by (card server id, opaque card key); a card server's newest full snapshot replaces its rows. Stale snapshots are
/// ignored, sizes and rates are bounded, rows expire when not refreshed. Thread-safe; persisted to a JSON file.
/// Holds no card secrets (the card server only ever sends a salted hash, a display name and numbers).
/// </summary>
public sealed class LeaderboardStore
{
    public const int MaxNameLength = TagInviteStore.MaxNameLength;
    private static readonly Regex KeyFormat = new("^[0-9a-f]{16,64}$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };

    private readonly object _gate = new();
    private readonly string? _path;
    private readonly Dictionary<(uint Server, string Key), StoredRow> _rows = new();
    private readonly Dictionary<uint, ServerState> _servers = new();
    // [2026-12-14 unhide] wire pilot id -> the last real name (and favorite suit) this matchmaker saw for that pilot, from
    // presence reports, friend names and snapshots that carried a name. Older Clients blank the name (and the favorite suit)
    // of a card that turned off "Show player level" before sending their snapshot, so such a row arrives with no name;
    // the board fills it in from here. Never served as ids: only the name and suit go on a row.
    private readonly Dictionary<uint, string> _knownNames = new();
    private readonly Dictionary<uint, uint> _knownSuits = new();

    public LeaderboardStore(string? path = null)
    {
        _path = string.IsNullOrWhiteSpace(path) ? null : path;
        Load();
    }

    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;
    /// <summary>When set, banned or timed-out pilots are left off every board read.</summary>
    public Func<uint, bool>? PilotBanned { get; set; }
    public bool AcceptSubmissions { get; set; } = true;
    public string Region { get; set; } = "";
    public int MinMatches { get; set; } = 5;
    public bool ShowProvisional { get; set; } = true;
    public int MaxRows { get; set; } = 100;
    public TimeSpan MinSubmitInterval { get; set; } = TimeSpan.FromSeconds(20);
    public int MaxEntriesPerSubmit { get; set; } = 2000;
    public int MaxEntriesPerServer { get; set; } = 5000;
    public int MaxTotalEntries { get; set; } = 100_000;
    public int MaxServers { get; set; } = 1000;
    public TimeSpan? EntryTtl { get; set; } = TimeSpan.FromDays(60);
    public TimeSpan MaxClockSkew { get; set; } = TimeSpan.FromMinutes(10);
    public TimeSpan MaxSnapshotAge { get; set; } = TimeSpan.FromHours(24);
    public Action<string>? Log { get; set; }
    /// <summary>[2026-12-13 suit usage] Usage is summed only over cards refreshed within this time, so a player who moved to
    /// another server isn't counted twice for long. Null = every stored card.</summary>
    public TimeSpan? UsageMaxAge { get; set; } = TimeSpan.FromDays(30);
    /// <summary>[2026-12-13 suit usage] Fewer cards than this and the usage page shows nothing (privacy).</summary>
    public int UsageMinCards { get; set; } = 3;
    public const int MaxUsageSuits = 400, MaxUsageBursts = 8;
    private const long MaxUsageCount = 10_000_000;

    /// <summary>[2026-11-23 confirmed leaderboard] When set and active, the boards show only what every cab confirmed
    /// (see <see cref="ConfirmedLeaderboard"/>). The stored rows stay the card servers' raw snapshots either way, so the
    /// state file format is unchanged and switching the gate off shows today's numbers again.</summary>
    public ILeaderboardGate? Gate { get; set; }

    public int Count { get { lock (_gate) return _rows.Count; } }

    /// <summary>Every stored card's numbers per board, as the card servers sent them (for the gate's one-time baseline).</summary>
    public List<(uint ServerId, string Key, string Board, LeaderboardStats Stats)> RawRows()
    {
        lock (_gate)
        {
            var list = new List<(uint, string, string, LeaderboardStats)>();
            foreach (var r in _rows.Values)
                foreach (var b in LeaderboardBoards.All)
                    if (Pick(r, b) is { } st) list.Add((r.ServerId, r.Key, b, st));
            return list;
        }
    }

    public LeaderboardSubmitResult Submit(LeaderboardSubmission? s)
    {
        if (!AcceptSubmissions) return Fail(404, "leaderboard submissions are off on this matchmaker.");
        if (s == null) return Fail(400, "empty snapshot.");
        if (s.ServerId == 0) return Fail(400, "serverId is required.");
        var entries = s.Entries ?? new List<LeaderboardEntryIn>();
        if (entries.Count > MaxEntriesPerSubmit) return Fail(400, $"at most {MaxEntriesPerSubmit} cards per snapshot.");

        var now = UtcNow();
        var nowMs = new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        if (s.GeneratedUnixMs <= 0) return Fail(400, "generatedUnixMs is required.");
        if (s.GeneratedUnixMs > nowMs + (long)MaxClockSkew.TotalMilliseconds)
            return Fail(400, "snapshot time is in the future (check the card server's clock).");

        lock (_gate)
        {
            _servers.TryGetValue(s.ServerId, out var st);
            if (st == null && _servers.Count >= MaxServers) return Fail(507, "too many card servers on this board.");
            if (st != null && s.GeneratedUnixMs <= st.LastGeneratedUnixMs)
                return new LeaderboardSubmitResult { Ok = true, Stale = true };
            if (s.GeneratedUnixMs < nowMs - (long)MaxSnapshotAge.TotalMilliseconds)
                return new LeaderboardSubmitResult { Ok = true, Stale = true };
            if (st != null && st.LastAcceptedUtc.HasValue && now - st.LastAcceptedUtc.Value < MinSubmitInterval)
                return Fail(429, $"one snapshot per {MinSubmitInterval.TotalSeconds:0} s per card server.");

            st ??= new ServerState { ServerId = s.ServerId };
            var result = new LeaderboardSubmitResult { Ok = true };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var existingForServer = _rows.Keys.Count(k => k.Server == s.ServerId);
            foreach (var e in entries)
            {
                var key = (e?.Key ?? "").Trim().ToLowerInvariant();
                if (e == null || !KeyFormat.IsMatch(key) || !seen.Add(key))
                {
                    result.Rejected++;
                    continue;
                }
                var rk = (s.ServerId, key);
                var isNew = !_rows.ContainsKey(rk);
                if (isNew && (existingForServer >= MaxEntriesPerServer || _rows.Count >= MaxTotalEntries))
                {
                    result.Rejected++;
                    continue;
                }
                _rows.TryGetValue(rk, out var prev);
                var pilot = e.PilotId is uint pid && pid / (uint)ServerInfinite.Matchmaking.PilotId.Block == s.ServerId && pid % (uint)ServerInfinite.Matchmaking.PilotId.Block != 0 ? pid : 0;
                if (pilot == 0 && prev is { PilotId: not 0 }) pilot = prev.PilotId;   // [2026-12-14 unhide] keep the link when a snapshot leaves it out
                // [2026-12-13 show names] the name is kept even when the sender marked the row hidden (older Clients and
                // card servers did): leaderboards show every pilot's real name. Hidden only when there is no name.
                // [2026-12-14 unhide] an older Client sends no name for a card that turned off "Show player level": keep the
                // name this row already had, else the name this matchmaker last saw for that pilot.
                var name = TagInviteStore.CleanName(e.Name);
                if (name.Length > 0) { if (pilot != 0 && (!_knownNames.TryGetValue(pilot, out var kn) || kn != name)) { _knownNames[pilot] = name; } }
                else if (prev is not null && !string.IsNullOrEmpty(prev.Name)) name = prev.Name;
                else if (pilot != 0 && _knownNames.TryGetValue(pilot, out var known)) name = known;
                var row = new StoredRow
                {
                    ServerId = s.ServerId,
                    Key = key,
                    PilotId = pilot,
                    Name = name,
                    Hidden = string.IsNullOrEmpty(name),
                    ClassSolo = Clean(e.ClassSolo, true),
                    ClassTeam = Clean(e.ClassTeam, true),
                    Mix = Clean(e.Mix, false),
                    Usage = CleanUsage(e.Usage),
                    UpdatedUtc = now,
                };
                // [2026-12-14 unhide] an older Client also leaves out the favorite suit of such a card: keep the suit the row had,
                // else the favorite suit this matchmaker last saw for that pilot
                foreach (var (bst, was) in new[] { (row.ClassSolo, prev?.ClassSolo), (row.ClassTeam, prev?.ClassTeam), (row.Mix, prev?.Mix) })
                {
                    if (bst is null || bst.TopSuitId != 0) continue;
                    if (was is { TopSuitId: not 0 }) bst.TopSuitId = was.TopSuitId;
                    else if (pilot != 0 && _knownSuits.TryGetValue(pilot, out var ks)) bst.TopSuitId = ks;
                }
                foreach (var bst2 in new[] { row.ClassSolo, row.ClassTeam, row.Mix })
                    if (pilot != 0 && bst2 is { TopSuitId: not 0 } && (!_knownSuits.TryGetValue(pilot, out var os) || os != bst2.TopSuitId)) { _knownSuits[pilot] = bst2.TopSuitId; }
                _rows[rk] = row;
                if (isNew) existingForServer++;
                result.Accepted++;
            }

            if (s.Full)
            {
                foreach (var k in _rows.Keys.Where(k => k.Server == s.ServerId && !seen.Contains(k.Key)).ToList())
                {
                    _rows.Remove(k);
                    result.Removed++;
                }
            }

            st.LastGeneratedUnixMs = s.GeneratedUnixMs;
            st.LastAcceptedUtc = now;
            _servers[s.ServerId] = st;
            PruneExpired(now);
            ReindexPilots();
            Persist();
            Log?.Invoke($"LEADERBOARD submit server={s.ServerId} cards={entries.Count} accepted={result.Accepted} " +
                        $"rejected={result.Rejected} removed={result.Removed} total={_rows.Count}");
            return result;
        }
    }

    /// <summary>Remove every stored row for this pilot. Used when a ban is added.</summary>
    public int DropPilot(uint pilotId)
    {
        if (pilotId == 0) return 0;
        lock (_gate)
        {
            var keys = _rows.Where(kv => kv.Value.PilotId == pilotId).Select(kv => kv.Key).ToList();
            foreach (var k in keys) _rows.Remove(k);
            if (keys.Count > 0) { ReindexPilots(); Persist(); }
            return keys.Count;
        }
    }

    public LeaderboardPage Board(string board, int? limit = null, int? minMatches = null)
    {
        var b = LeaderboardBoards.Normalize(board) ?? LeaderboardBoards.Mix;
        var min = Math.Max(1, minMatches ?? MinMatches);
        var take = Math.Clamp(limit ?? MaxRows, 1, Math.Max(1, MaxRows));
        lock (_gate)
        {
            PruneExpired(UtcNow());
            var gate = Gate is { Active: true } g ? g : null;
            var candidates = _rows.Values
                .Where(r => r.PilotId == 0 || PilotBanned is null || !PilotBanned(r.PilotId))
                .Select(r => (Row: r, Stats: Pick(r, b)))
                .Select(x => (x.Row, Stats: gate is null || x.Stats is null ? x.Stats : gate.Publish(x.Row.ServerId, x.Row.Key, b, x.Stats)))
                .Where(x => x.Stats != null && x.Stats.Matches >= min)
                .Select(x => (x.Row, Stats: x.Stats!))
                .ToList();
            var ordered = LeaderboardBoards.IsClass(b)
                ? candidates.OrderByDescending(x => x.Stats.ClassId)
                    .ThenByDescending(x => x.Stats.Rate)
                    .ThenByDescending(x => Wilson(x.Stats.Wins, x.Stats.Matches))
                    .ThenByDescending(x => x.Stats.Matches)
                : candidates.OrderByDescending(x => Wilson(x.Stats.Wins, x.Stats.Matches))
                    .ThenByDescending(x => x.Stats.Wins)
                    .ThenByDescending(x => x.Stats.Matches);
            var list = ordered.ThenBy(x => x.Row.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Row.Key, StringComparer.Ordinal)
                .ToList();
            var page = new LeaderboardPage
            {
                Board = b,
                Region = Region ?? "",
                MinMatches = min,
                Ranked = list.Count,
                UpdatedUtc = _rows.Count == 0 ? null : _rows.Values.Max(r => r.UpdatedUtc),
            };
            var rank = 0;
            foreach (var (row, st) in list.Take(take))
            {
                rank++;
                page.Rows.Add(new LeaderboardRow
                {
                    Rank = rank,
                    Name = ShownName(row) is { Length: > 0 } sn ? sn : null,
                    Hidden = ShownName(row).Length == 0,
                    ClassId = st.ClassId,
                    Grade = st.Grade,
                    Rate = MathF.Round(st.Rate, 1),
                    Wins = st.Wins,
                    Losses = st.Losses,
                    Matches = st.Matches,
                    WinRate = st.Matches == 0 ? 0 : Math.Round(100.0 * st.Wins / st.Matches, 1),
                    TopSuitId = ShownSuit(row, st.TopSuitId),
                    PilotId = ShownName(row).Length == 0 ? 0 : row.PilotId,   // [2026-12-17 friend id]
                });
            }
            page.ShowProvisional = ShowProvisional;
            if (ShowProvisional)
            {
                var under = _rows.Values
                    .Where(r => r.PilotId == 0 || PilotBanned is null || !PilotBanned(r.PilotId))
                    .Select(r => (Row: r, Stats: Pick(r, b)))
                    .Select(x => (x.Row, Stats: gate is null || x.Stats is null ? x.Stats : gate.Publish(x.Row.ServerId, x.Row.Key, b, x.Stats)))
                    .Where(x => x.Stats != null && x.Stats.Matches > 0 && x.Stats.Matches < min)
                    .Select(x => (x.Row, Stats: x.Stats!))
                    .ToList();
                var orderedUnder = LeaderboardBoards.IsClass(b)
                    ? under.OrderByDescending(x => x.Stats.ClassId)
                        .ThenByDescending(x => x.Stats.Rate)
                        .ThenByDescending(x => Wilson(x.Stats.Wins, x.Stats.Matches))
                        .ThenByDescending(x => x.Stats.Matches)
                    : under.OrderByDescending(x => Wilson(x.Stats.Wins, x.Stats.Matches))
                        .ThenByDescending(x => x.Stats.Wins)
                        .ThenByDescending(x => x.Stats.Matches);
                var underList = orderedUnder.ThenBy(x => x.Row.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(x => x.Row.Key, StringComparer.Ordinal)
                    .ToList();
                page.ProvisionalCount = underList.Count;
                var pr = 0;
                foreach (var (row, st) in underList.Take(take))
                {
                    pr++;
                    page.Provisional.Add(new LeaderboardRow
                    {
                        Rank = pr,
                        Name = ShownName(row) is { Length: > 0 } spn ? spn : null,
                        Hidden = ShownName(row).Length == 0,
                        ClassId = st.ClassId,
                        Grade = st.Grade,
                        Rate = MathF.Round(st.Rate, 1),
                        Wins = st.Wins,
                        Losses = st.Losses,
                        Matches = st.Matches,
                        WinRate = st.Matches == 0 ? 0 : Math.Round(100.0 * st.Wins / st.Matches, 1),
                        TopSuitId = ShownSuit(row, st.TopSuitId),
                        PilotId = ShownName(row).Length == 0 ? 0 : row.PilotId,   // [2026-12-17 friend id]
                    });
                }
            }
            return page;
        }
    }

    /// <summary>[2026-12-08 board position] One card's place on one board, by its board key. <see cref="Rank"/> is the
    /// number the board page shows for it (0 = not on the ranked board: too few matches, or no row here),
    /// <see cref="Ranked"/> how many cards are on that board, <see cref="ClassId"/> the class the board shows for it.</summary>
    public sealed class BoardPosition
    {
        public int Rank { get; set; }
        public int Ranked { get; set; }
        public uint ClassId { get; set; }
    }

    /// <summary>[2026-12-08 board position] Where the card with board key <paramref name="key"/> stands on the class solo and
    /// class team boards of this matchmaker. Same candidates, confirmed-match gate, minimum matches and order as
    /// <see cref="Board"/>, without the row limit, so a place past the page's last row is still found. A key stored under
    /// two card server ids takes its best place. Read only.</summary>
    public (BoardPosition Solo, BoardPosition Team) PositionsOf(string key)
    {
        var k = (key ?? "").Trim().ToLowerInvariant();
        lock (_gate)
        {
            PruneExpired(UtcNow());
            return (PositionOn(LeaderboardBoards.ClassSolo, k), PositionOn(LeaderboardBoards.ClassTeam, k));
        }
    }

    private BoardPosition PositionOn(string b, string key)
    {
        var min = Math.Max(1, MinMatches);
        var gate = Gate is { Active: true } g ? g : null;
        var candidates = _rows.Values
            .Select(r => (Row: r, Stats: Pick(r, b)))
            .Select(x => (x.Row, Stats: gate is null || x.Stats is null ? x.Stats : gate.Publish(x.Row.ServerId, x.Row.Key, b, x.Stats)))
            .Where(x => x.Stats != null && x.Stats.Matches >= min)
            .Select(x => (x.Row, Stats: x.Stats!))
            .ToList();
        var ordered = LeaderboardBoards.IsClass(b)
            ? candidates.OrderByDescending(x => x.Stats.ClassId)
                .ThenByDescending(x => x.Stats.Rate)
                .ThenByDescending(x => Wilson(x.Stats.Wins, x.Stats.Matches))
                .ThenByDescending(x => x.Stats.Matches)
            : candidates.OrderByDescending(x => Wilson(x.Stats.Wins, x.Stats.Matches))
                .ThenByDescending(x => x.Stats.Wins)
                .ThenByDescending(x => x.Stats.Matches);
        var list = ordered.ThenBy(x => x.Row.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Row.Key, StringComparer.Ordinal)
            .ToList();
        var pos = new BoardPosition { Ranked = list.Count };
        if (!KeyFormat.IsMatch(key)) return pos;
        var rank = 0;
        foreach (var (row, st) in list)
        {
            rank++;
            if (!string.Equals(row.Key, key, StringComparison.Ordinal)) continue;
            pos.Rank = rank;
            pos.ClassId = st.ClassId;
            break;
        }
        return pos;
    }

    /// <summary>[2026-12-06 combined board] One stored card's numbers on a board, for a master that merges boards.
    /// <see cref="Pid"/> is <see cref="BoardPid.Of"/> of the card key, never the key. <see cref="Confirmed"/> is what this
    /// matchmaker's own board shows (after the confirmed-match gate), <see cref="Reported"/> is the card's own lifetime total
    /// from its snapshot. The master caps a summed total by <see cref="Reported"/>, so a card's matches are never counted twice.</summary>
    public sealed record AggregatorRow(string Pid, string? Name, bool Hidden, LeaderboardStats Confirmed, LeaderboardStats? Reported);

    /// <summary>[2026-12-06 combined board] Every card with at least one confirmed match on <paramref name="board"/> (below the
    /// public minimum too: the master applies its own minimum to the merged totals). Only for the signed master feed.
    /// [2026-12-08 board-feed fix] A card's snapshot and its confirmed matches can sit on different matchmakers (the snapshot
    /// goes to the matchmaker its Client is set to; a match is confirmed on the one that hosted the room), so this also lists
    /// (1) a card whose snapshot is stored here but has no confirmed match here yet: confirmed 0, with its name, hidden flag
    /// and card total, so the master can name it and cap the sum from the other servers, and (2) a card with confirmed matches
    /// here but no snapshot here: its confirmed numbers, no name, and no card total (Reported null: the master adds it to
    /// the rows of the servers that do hold the snapshot, and doesn't let it raise the cap on the sum). Before this the top players of a
    /// busy server were left off the "All servers" board. One row per player id.</summary>
    public List<AggregatorRow> AggregatorRows(string board)
    {
        var b = LeaderboardBoards.Normalize(board) ?? LeaderboardBoards.Mix;
        lock (_gate)
        {
            PruneExpired(UtcNow());
            var gate = Gate is { Active: true } g ? g : null;
            var list = new List<AggregatorRow>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            // [2026-12-08 board names] The name and hidden flag belong to the card, not to one board: a snapshot stored here names
            // the card on every board, even one where the snapshot has no numbers (a card that played class here and Mix on the
            // server that hosted the room). Before, such a card reached the master with no name and showed as "Hidden pilot".
            var identity = new Dictionary<string, (string? Name, bool Hidden)>(StringComparer.Ordinal);
            foreach (var r in _rows.Values)
            {
                var pid = BoardPid.Of(r.Key);
                // [2026-12-13 show names] a stored name counts even if the row was marked hidden
                var name = ShownName(r) is { Length: > 0 } shn ? shn : null;
                if (!identity.TryGetValue(pid, out var id)) identity[pid] = (name, name is null);
                else { var n2 = id.Name ?? name; identity[pid] = (n2, n2 is null); }
            }
            foreach (var r in _rows.Values)
            {
                if (Pick(r, b) is not { } raw) continue;
                var shown = gate is null ? raw : gate.Publish(r.ServerId, r.Key, b, raw);
                if (shown is null || shown.Matches == 0)
                {
                    // the gate shows nothing for this card here: keep it as a zero row so its name and total still reach the master
                    if (gate is null || raw.Matches == 0) continue;
                    shown = new LeaderboardStats { TopSuitId = raw.TopSuitId };
                }
                var pid = BoardPid.Of(r.Key);
                if (!seen.Add(pid)) continue;
                var id = identity[pid];
                list.Add(new AggregatorRow(pid, id.Name, id.Name is null, shown, raw));
            }
            if (gate is not null)
            {
                // confirmed here, snapshot elsewhere: one row per player id (a card seen under two card server ids adds up)
                var extra = new Dictionary<string, LeaderboardStats>(StringComparer.Ordinal);
                foreach (var (_, key, st) in gate.ConfirmedAccounts(b))
                {
                    var pid = BoardPid.Of(key);
                    if (seen.Contains(pid) || st.Matches == 0) continue;
                    if (!extra.TryGetValue(pid, out var cur)) { extra[pid] = st; continue; }
                    var more = st.ClassId > cur.ClassId || st.ClassId == cur.ClassId && st.Rate > cur.Rate ? st : cur;
                    extra[pid] = new LeaderboardStats
                    {
                        Wins = Math.Min(cur.Wins + st.Wins, MaxCount), Losses = Math.Min(cur.Losses + st.Losses, MaxCount),
                        ClassId = more.ClassId, Grade = more.Grade, Rate = more.Rate, TopSuitId = more.TopSuitId,
                    };
                }
                foreach (var (pid, st) in extra.OrderBy(x => x.Key, StringComparer.Ordinal))
                {
                    // the snapshot here has no numbers on this board, but it still names the card (Reported stays null: no card
                    // total for this board here, so the master doesn't cap the sum with it)
                    var id = identity.GetValueOrDefault(pid);
                    list.Add(new AggregatorRow(pid, id.Name, id.Name is null, st, null));
                    seen.Add(pid);
                }
            }
            // [2026-12-08 board names] a snapshot here with no numbers on this board and no confirmed match here: send the name
            // (and hidden flag) alone, so the master can name the card when another server confirmed its matches on this board.
            // Confirmed 0 and Reported null: it adds nothing to any total.
            foreach (var (pid, id) in identity.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                if (seen.Contains(pid) || (id.Name is null && !id.Hidden)) continue;
                list.Add(new AggregatorRow(pid, id.Name, id.Name is null, new LeaderboardStats(), null));
                seen.Add(pid);
            }
            return list;
        }
    }

    /// <summary>[2026-12-13 suit usage] Whitelist copy of one card's usage rows: ids in range, counts bounded, wins never above battles,
    /// one row per id, at most <see cref="MaxUsageSuits"/> suits and <see cref="MaxUsageBursts"/> burst types. Null when nothing is left.</summary>
    private static StoredUsage? CleanUsage(LeaderboardUsageIn? u)
    {
        if (u is null) return null;
        static List<long[]> Rows(List<long[]>? src, long maxId, long minId, int cap)
        {
            var seen = new HashSet<long>();
            var list = new List<long[]>();
            foreach (var r in src ?? new List<long[]>())
            {
                if (r is null || r.Length < 3) continue;
                var id = r[0];
                var battles = Math.Clamp(r[1], 0, MaxUsageCount);
                var wins = Math.Clamp(r[2], 0, battles);
                if (id < minId || id > maxId || battles == 0 || !seen.Add(id)) continue;
                list.Add(new[] { id, battles, wins });
                if (list.Count >= cap) break;
            }
            return list;
        }
        var s = new StoredUsage { Suits = Rows(u.Suits, 99_999, 1, MaxUsageSuits), Bursts = Rows(u.Bursts, 7, 0, MaxUsageBursts) };
        return s.Suits.Count == 0 && s.Bursts.Count == 0 ? null : s;
    }

    /// <summary>
    /// [2026-12-13 suit usage] Suit and burst usage summed over the cards that shared it. A card stored under two card-server ids
    /// counts once (its larger record). Cards not refreshed within <see cref="UsageMaxAge"/> are left out. Counts only: nothing
    /// here names a card. With fewer than <see cref="UsageMinCards"/> cards it answers not available.
    /// </summary>
    public LeaderboardUsagePage Usage()
    {
        lock (_gate)
        {
            var now = UtcNow();
            PruneExpired(now);
            var best = new Dictionary<string, StoredRow>(StringComparer.Ordinal);
            long Total(StoredRow r) => r.Usage is null ? 0 : r.Usage.Bursts.Sum(x => x[1]) + r.Usage.Suits.Sum(x => x[1]);
            foreach (var r in _rows.Values)
            {
                if (r.Usage is null) continue;
                if (UsageMaxAge is { } age && now - r.UpdatedUtc > age) continue;
                var pid = BoardPid.Of(r.Key);
                if (!best.TryGetValue(pid, out var cur) || Total(r) > Total(cur)) best[pid] = r;
            }
            var page = new LeaderboardUsagePage { MinCards = Math.Max(1, UsageMinCards), Cards = best.Count, UpdatedUtc = best.Count == 0 ? null : best.Values.Max(r => r.UpdatedUtc) };
            if (best.Count < page.MinCards)
            {
                page.Cards = 0; page.UpdatedUtc = null;
                page.Reason = best.Count == 0 ? "No player has shared suit usage on this server yet." : "Not enough players have shared suit usage on this server yet.";
                return page;
            }
            static List<LeaderboardUsageRow> Sum(IEnumerable<long[]> rows) => rows.GroupBy(x => x[0])
                .Select(g => (Id: g.Key, B: g.Sum(x => x[1]), W: g.Sum(x => x[2])))
                .OrderByDescending(x => x.B).ThenBy(x => x.Id)
                .Select(x => new LeaderboardUsageRow { Id = (uint)x.Id, Battles = x.B, Wins = x.W, WinRate = x.B == 0 ? 0 : Math.Round(100.0 * x.W / x.B, 1) })
                .ToList();
            page.Available = true;
            page.Suits = Sum(best.Values.SelectMany(r => r.Usage!.Suits));
            page.Bursts = Sum(best.Values.SelectMany(r => r.Usage!.Bursts));
            page.Battles = page.Bursts.Count > 0 ? page.Bursts.Sum(x => x.Battles) : page.Suits.Sum(x => x.Battles);
            return page;
        }
    }

    /// <summary>Lower bound of the 95% Wilson score interval: ranks 9-1 below 45-5 and above 1-0.</summary>
    public static double Wilson(uint wins, uint matches)
    {
        if (matches == 0) return 0;
        const double z = 1.96;
        double n = matches, p = wins / n;
        return (p + z * z / (2 * n) - z * Math.Sqrt((p * (1 - p) + z * z / (4 * n)) / n)) / (1 + z * z / n);
    }

    private static LeaderboardStats? Pick(StoredRow r, string board) => board switch
    {
        LeaderboardBoards.ClassSolo => r.ClassSolo,
        LeaderboardBoards.ClassTeam => r.ClassTeam,
        _ => r.Mix,
    };

    private const uint MaxCount = 10_000_000;

    private static LeaderboardStats? Clean(LeaderboardStats? s, bool classBoard)
    {
        if (s == null) return null;
        var wins = Math.Min(s.Wins, MaxCount);
        var losses = Math.Min(s.Losses, MaxCount);
        if (wins + losses == 0) return null;
        var rate = float.IsFinite(s.Rate) ? Math.Clamp(s.Rate, 0f, 100_000f) : 0f;
        return new LeaderboardStats
        {
            Wins = wins,
            Losses = losses,
            ClassId = classBoard && s.ClassId <= 4 ? s.ClassId : 0,
            Grade = classBoard && s.Grade <= 10 ? s.Grade : 0,
            Rate = classBoard ? rate : 0,
            TopSuitId = s.TopSuitId <= 100_000_000 ? s.TopSuitId : 0,
        };
    }

    // [2026-11-23 fed-release] pilot id -> (card server, key); its own lock, never taken while holding the ledger's
    // (the ledger asks this while it holds its own; the store holds its _gate while it asks the ledger)
    private readonly object _pilotGate = new();
    private Dictionary<uint, (uint ServerId, string Key)> _byPilot = new();

    /// <summary>[2026-11-23 fed-release] The row of a card by its wire pilot id (from the snapshots that sent it), else null.</summary>
    public (uint ServerId, string Key)? RowOfPilot(uint pilot)
    {
        if (pilot == 0) return null;
        lock (_pilotGate) return _byPilot.TryGetValue(pilot, out var r) ? r : null;
    }

    private void ReindexPilots()
    {
        var d = new Dictionary<uint, (uint, string)>();
        foreach (var r in _rows.Values)
            if (r.PilotId != 0 && r.PilotId / (uint)ServerInfinite.Matchmaking.PilotId.Block == r.ServerId) d[r.PilotId] = (r.ServerId, r.Key);
        lock (_pilotGate) _byPilot = d;
    }

    private void PruneExpired(DateTime now)
    {
        if (EntryTtl is not { } ttl || ttl <= TimeSpan.Zero) return;
        foreach (var k in _rows.Where(kv => now - kv.Value.UpdatedUtc > ttl).Select(kv => kv.Key).ToList())
            _rows.Remove(k);
    }

    private static LeaderboardSubmitResult Fail(int status, string error) =>
        new() { Ok = false, Status = status, Error = error };

    /// <summary>[2026-12-14 unhide] The row's own name, else the last name seen for its pilot.</summary>
    private string ShownName(StoredRow r) =>
        !string.IsNullOrEmpty(r.Name) ? r.Name
        : r.PilotId != 0 && _knownNames.TryGetValue(r.PilotId, out var n) ? n : "";

    /// <summary>[2026-12-14 unhide] The board's suit, else the pilot's last reported favorite suit when the sender left it out.</summary>
    private uint ShownSuit(StoredRow r, uint suit) =>
        suit != 0 ? suit : r.PilotId != 0 && _knownSuits.TryGetValue(r.PilotId, out var f) ? f : 0;

    /// <summary>
    /// [2026-12-14 unhide] Remembers a pilot's real name (and favorite suit) as seen elsewhere on this matchmaker, such as a
    /// presence report or the friends list. Older Clients send the name in presence even for a card hidden on the boards.
    /// </summary>
    public void RememberPilot(uint pilot, string? name, uint favSuit = 0)
    {
        if (pilot == 0) return;
        var clean = TagInviteStore.CleanName(name);
        lock (_gate)
        {
            var changed = false;
            if (clean.Length > 0 && (!_knownNames.TryGetValue(pilot, out var old) || old != clean)) { _knownNames[pilot] = clean; changed = true; }
            if (favSuit is > 0 and <= 100_000_000 && (!_knownSuits.TryGetValue(pilot, out var of) || of != favSuit)) { _knownSuits[pilot] = favSuit; changed = true; }
            if (!changed) return;
            Persist();
        }
    }

    // ---------------- persistence ----------------

    private sealed class StoredRow
    {
        public uint ServerId { get; set; }
        public string Key { get; set; } = "";
        /// <summary>[fed-release] wire pilot id (0 = not sent); only for <see cref="RowOfPilot"/>, never on a public row.</summary>
        public uint PilotId { get; set; }
        public string Name { get; set; } = "";
        public bool Hidden { get; set; }
        public LeaderboardStats? ClassSolo { get; set; }
        public LeaderboardStats? ClassTeam { get; set; }
        public LeaderboardStats? Mix { get; set; }
        /// <summary>[2026-12-13 suit usage] The card's suit / burst counts (null = none sent). Never on a public row.</summary>
        public StoredUsage? Usage { get; set; }
        public DateTime UpdatedUtc { get; set; }
    }

    private sealed class StoredUsage
    {
        public List<long[]> Suits { get; set; } = new();
        public List<long[]> Bursts { get; set; } = new();
    }

    private sealed class ServerState
    {
        public uint ServerId { get; set; }
        public long LastGeneratedUnixMs { get; set; }
        public DateTime? LastAcceptedUtc { get; set; }
    }

    private sealed class Snapshot
    {
        public int Version { get; set; } = 1;
        public List<StoredRow> Rows { get; set; } = new();
        public List<ServerState> Servers { get; set; } = new();
        /// <summary>[2026-12-14 unhide] pilot id -> last known name / favorite suit (absent in older files).</summary>
        public Dictionary<uint, string>? KnownNames { get; set; }
        public Dictionary<uint, uint>? KnownSuits { get; set; }
    }

    private void Load()
    {
        if (_path == null || !File.Exists(_path)) return;
        try
        {
            var snap = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(_path), JsonOpts);
            if (snap == null) return;
            foreach (var r in snap.Rows.Where(r => r.ServerId != 0 && KeyFormat.IsMatch(r.Key ?? "")))
                _rows[(r.ServerId, r.Key)] = r;
            foreach (var kv in snap.KnownNames ?? new())
                if (kv.Key != 0 && !string.IsNullOrEmpty(kv.Value)) _knownNames[kv.Key] = kv.Value;
            foreach (var kv in snap.KnownSuits ?? new())
                if (kv.Key != 0 && kv.Value != 0) _knownSuits[kv.Key] = kv.Value;
            foreach (var r in _rows.Values)   // names stored on rows are known names too
                if (r.PilotId != 0 && !string.IsNullOrEmpty(r.Name)) _knownNames.TryAdd(r.PilotId, r.Name);
            foreach (var s in snap.Servers.Where(s => s.ServerId != 0))
                _servers[s.ServerId] = s;
            ReindexPilots();
        }
        catch (Exception ex)
        {
            Log?.Invoke($"LEADERBOARD state file unreadable ({ex.GetType().Name}); starting empty");
        }
    }

    private void Persist()
    {
        if (_path == null) return;
        try
        {
            var snap = new Snapshot { Rows = _rows.Values.ToList(), Servers = _servers.Values.ToList(), KnownNames = new(_knownNames), KnownSuits = new(_knownSuits) };
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snap, JsonOpts));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log?.Invoke($"LEADERBOARD state not saved ({ex.GetType().Name}: {ex.Message})");
        }
    }
}

/// <summary>Card server -> leaderboard store: in-process on an all-in-one server, HTTP (/tag/leaderboard) otherwise.</summary>
public interface ILeaderboardClient
{
    Task<LeaderboardSubmitResult> SubmitAsync(LeaderboardSubmission submission, CancellationToken ct = default);
    Task<LeaderboardPage> BoardAsync(string board, int? limit = null, CancellationToken ct = default);
}

public sealed class InProcessLeaderboardClient : ILeaderboardClient
{
    private readonly LeaderboardStore _store;
    public InProcessLeaderboardClient(LeaderboardStore store) => _store = store;

    public Task<LeaderboardSubmitResult> SubmitAsync(LeaderboardSubmission submission, CancellationToken ct = default) =>
        Task.FromResult(_store.Submit(submission));

    public Task<LeaderboardPage> BoardAsync(string board, int? limit = null, CancellationToken ct = default) =>
        Task.FromResult(_store.Board(board, limit));
}
