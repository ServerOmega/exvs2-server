// [exvs2-lobbies 2026-11-23 confirmed leaderboard] Publish a match on the leaderboards only after every human cab in it
// confirmed the same result (docs/FEDERATION-MATCHLOG.md "Confirmed leaderboard"; docs-local federation-trust-design.md).
// The card servers keep sending full snapshots (their cards' own totals, unchanged); this ledger decides how much of
// each card's totals the boards may show: the totals at switch-on (grandfathered, so nothing on the boards moves at
// deploy) plus every match that all cabs confirmed, once per (match id, player). Pending, mismatched or missing
// matches are simply not shown. Nothing here ever writes a card or a card server: cards stay owner-only.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServerInfinite.Matchmaking;

/// <summary>Which matches a claim belongs to: a cross-server room (federation) or a room this matchmaker made.</summary>
public static class LeaderboardScope
{
    public const string Cross = "cross", Local = "local";
    public static string Of(uint roomId) => Matchmaker.IsFedRoomId(roomId) ? Cross : Local;
}

/// <summary>A claim's leaderboard row: card server id, opaque card key, board. Kept on this matchmaker only (never
/// written to the signed log and never sent to a peer).</summary>
public sealed record LeaderboardRowRef(uint ServerId, string Key, string Board)
{
    public static LeaderboardRowRef? Clean(uint serverId, string? key, string? board)
    {
        var k = (key ?? "").Trim().ToLowerInvariant();
        var b = LeaderboardBoards.Normalize(board);
        if (serverId == 0 || b is null || k.Length is < 16 or > 64 || !k.All(Uri.IsHexDigit)) return null;
        return new LeaderboardRowRef(serverId, k, b);
    }
}

/// <summary>What the leaderboard store asks before it shows a card's numbers (null = no gate, show the snapshot).</summary>
public interface ILeaderboardGate
{
    bool Active { get; }
    /// <summary>The numbers the boards may show for this card on this board (null = not listed).</summary>
    LeaderboardStats? Publish(uint serverId, string key, string board, LeaderboardStats raw);

    /// <summary>[2026-12-08 board-feed fix] Every card this matchmaker confirmed matches for on <paramref name="board"/>,
    /// whether or not a snapshot row is stored here (a card's snapshot goes to the matchmaker its Client is set to, but its
    /// matches are confirmed on whichever matchmaker hosted the room). Wins and losses are baseline + confirmed; class,
    /// grade and rate are the last accepted ones (zero when none). Never a name.</summary>
    IEnumerable<(uint ServerId, string Key, LeaderboardStats Stats)> ConfirmedAccounts(string board) => Array.Empty<(uint, string, LeaderboardStats)>();
}

public sealed class ConfirmedLeaderboard : ILeaderboardGate
{
    public const string Published = "published", Withheld = "withheld";
    public const int MaxPending = 50_000, MaxDecided = 200_000, MaxAccounts = 200_000;
    /// <summary>A claim may be made a little before the room's commit time on another server's clock.</summary>
    private const long SkewSeconds = 300;

    public sealed class Options
    {
        /// <summary>Cross-server matches count only when every human cab confirmed the same result.</summary>
        public bool RequireCross { get; set; } = true;
        /// <summary>Matches this matchmaker made count only when every human cab confirmed the same result.</summary>
        public bool RequireLocal { get; set; } = true;
        /// <summary>How long a claimed match may stay pending before it is withheld as missing (claim window + verdict delivery).</summary>
        public long PendingSeconds { get; set; } = 25 * 3600;
        /// <summary>Decided (match, player) keys are remembered this long, so a retried claim or verdict is a no-op.</summary>
        public long DecidedKeepSeconds { get; set; } = 14 * 86400;
        /// <summary>[2026-11-24 security audit M2] Class / grade / rate on the boards move only with confirmed matches:
        /// up by at most <see cref="MaxLevelStepPerMatch"/> class steps and <see cref="MaxRateStepPerMatch"/> rate per
        /// confirmed match since the last accepted value (down at any time). false = the card's own numbers, as before.</summary>
        public bool RankFromConfirmed { get; set; } = true;
        /// <summary>One class step = one grade inside a class (10 grades per class, 4 classes).</summary>
        public int MaxLevelStepPerMatch { get; set; } = 5;
        public float MaxRateStepPerMatch { get; set; } = 100;
        /// <summary>Where a card that first shows up after this change starts (a new card's class rate).</summary>
        public float StartRate { get; set; } = 1500;
    }

    private sealed class Account
    {
        public uint S { get; set; }
        public string K { get; set; } = "";
        public string B { get; set; } = "";
        /// <summary>Baseline wins / losses (the card's totals when the gate was switched on: grandfathered).</summary>
        public uint Bw { get; set; }
        public uint Bl { get; set; }
        /// <summary>Confirmed wins / losses since then.</summary>
        public uint Cw { get; set; }
        public uint Cl { get; set; }
        /// <summary>Withheld wins / losses (by the card's own claim; for the operator only).</summary>
        public uint Ww { get; set; }
        public uint Wl { get; set; }
        /// <summary>Class / grade / rate / top suit as last shown with no match pending.</summary>
        public LeaderboardStats? Clean { get; set; }
        /// <summary>[2026-11-24 security audit M2] Class / grade / rate accepted from confirmed matches, and the confirmed
        /// match count (Cw + Cl) when it was accepted.</summary>
        public LeaderboardStats? R { get; set; }
        public uint Rn { get; set; }
        /// <summary>[2026-11-24 security audit M2] Made after the rank rule existed: starts from a new card's rank
        /// instead of being grandfathered.</summary>
        public bool T { get; set; }
        [JsonIgnore] public int Pending;
    }

    private sealed class Pend
    {
        public uint Room { get; set; }
        public string Gid { get; set; } = "";
        public long At { get; set; }
        public string Out { get; set; } = "";
        public string Scope { get; set; } = LeaderboardScope.Local;
        public uint S { get; set; }
        public string? K { get; set; }
        public string? B { get; set; }
        /// <summary>[fed-release] wire pilot id and matchmaking world (0 = unknown): the row is found from these when the
        /// claim named no row (older card servers) and the board from the world when it named no board.</summary>
        public uint P { get; set; }
        public int W { get; set; }
        /// <summary>Decided already (kept until the window passes so a retried claim stays a duplicate).</summary>
        public bool Done { get; set; }
    }

    private sealed class State
    {
        public int V { get; set; } = 1;
        public long ActivatedAt { get; set; }
        public List<Account> Accounts { get; set; } = new();
        public List<Pend> Pending { get; set; } = new();
        public Dictionary<string, long> Decided { get; set; } = new();
        public long PublishedCount { get; set; }
        public long WithheldCount { get; set; }
        public long DuplicateCount { get; set; }
        public Dictionary<string, long> WithheldReasons { get; set; } = new();
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly object _gate = new();
    private readonly string? _path;
    private readonly Options _opt;
    private readonly Func<DateTimeOffset> _utc;
    private readonly Action<string>? _say;
    private State _st = new();
    private readonly Dictionary<(uint, string, string), Account> _acct = new();

    public ConfirmedLeaderboard(string? path, Options? options = null, Func<DateTimeOffset>? utc = null, Action<string>? say = null)
    {
        _path = string.IsNullOrWhiteSpace(path) ? null : path;
        _opt = options ?? new Options();
        _utc = utc ?? (() => DateTimeOffset.UtcNow);
        _say = say;
        Load();
    }

    public Options Settings => _opt;

    /// <summary>[2026-11-23 fed-release] The card's leaderboard row by wire pilot id, from the card servers' own snapshots
    /// (<see cref="LeaderboardStore.RowOfPilot"/>). It wins over a row the claim named (a claim can't move another card's
    /// row), and fills one in when the claim named none. Must not call back into this ledger.</summary>
    public Func<uint, (uint ServerId, string Key)?>? RowOfPilot { get; set; }
    public long RowsFromPilot, RowsOverridden, BoardsFromWorld;

    /// <summary>Resolve (server, key, board) for a pending claim; leaves it unresolved when nothing is known yet.</summary>
    private void Resolve(Pend p)
    {
        if (p.P != 0 && RowOfPilot?.Invoke(p.P) is { } r)
        {
            if (p.K is null) RowsFromPilot++;
            else if (p.S != r.ServerId || p.K != r.Key) RowsOverridden++;
            p.S = r.ServerId; p.K = r.Key;
        }
        // [2026-11-23 result-fixes] the match world's board wins over a board the Client named (a continued tag team
        // was sometimes tagged class-solo because the cab still thought it was in that queue)
        var fromWorld = p.W != 0 ? LeaderboardBoards.OfWorld(p.W) : null;
        if (fromWorld is { Length: > 0 })
        {
            if (p.B is { Length: > 0 } && !string.Equals(p.B, fromWorld, StringComparison.OrdinalIgnoreCase))
                BoardsFromWorld++;
            p.B = fromWorld;
        }
    }

    private static uint PilotOfGid(string gid) =>
        gid.LastIndexOf('/') is var i and >= 0 && uint.TryParse(gid.AsSpan(i + 1), out var v) ? v : 0;
    public bool Active { get { lock (_gate) return _st.ActivatedAt > 0 && (_opt.RequireCross || _opt.RequireLocal); } }
    public bool Required(string scope) => scope == LeaderboardScope.Cross ? _opt.RequireCross : _opt.RequireLocal;
    public long ActivatedAt { get { lock (_gate) return _st.ActivatedAt; } }
    public long PublishedCount { get { lock (_gate) return _st.PublishedCount; } }
    public long WithheldCount { get { lock (_gate) return _st.WithheldCount; } }
    public long DuplicateCount { get { lock (_gate) return _st.DuplicateCount; } }
    public int PendingCount { get { lock (_gate) return _st.Pending.Count(p => !p.Done); } }
    private long Now() => _utc().ToUnixTimeSeconds();

    /// <summary>
    /// First switch-on only: every card already on the boards keeps exactly the numbers it shows today (its baseline).
    /// Later calls change nothing, so a restart or a redeploy never resets or re-baselines anyone.
    /// </summary>
    public bool Activate(IEnumerable<(uint ServerId, string Key, string Board, LeaderboardStats Stats)> currentRows)
    {
        lock (_gate)
        {
            if (_st.ActivatedAt > 0 || !(_opt.RequireCross || _opt.RequireLocal)) return false;
            var n = 0;
            foreach (var (s, k, b, st) in currentRows)
            {
                var a = Get(s, k, b, create: true);
                if (a is null) break;
                a.Bw = st.Wins; a.Bl = st.Losses; a.Clean = CleanOf(st);
                a.R = CleanOf(st); a.Rn = 0;   // baseline rank too: nothing moves at switch-on
                n++;
            }
            _st.ActivatedAt = Now();
            Save();
            _say?.Invoke($"LEADERBOARD confirm gate on: {n} card board(s) kept as they are (baseline); new matches count once every cab confirmed");
            return true;
        }
    }

    /// <summary>A card server on this matchmaker (or this server's own) saved a result for one of its pilots.</summary>
    public void NoteClaim(uint roomId, string gid, string outcome, LeaderboardRowRef? row, long? at = null, int world = 0)
    {
        var now = at ?? Now();
        var scope = LeaderboardScope.Of(roomId);
        lock (_gate)
        {
            if (_st.ActivatedAt <= 0) return;
            var dup = _st.Pending.FirstOrDefault(p => p.Room == roomId && p.Gid == gid && Math.Abs(p.At - now) <= _opt.PendingSeconds);
            if (dup != null)
            {
                _st.DuplicateCount++;
                if (!dup.Done && dup.K is null && row != null) { dup.S = row.ServerId; dup.K = row.Key; dup.B ??= row.Board; Resolve(dup); Recount(); Save(); }
                return;
            }
            if (_st.Pending.Count >= MaxPending) Prune(now, force: true);
            var p = new Pend { Room = roomId, Gid = gid, At = now, Out = outcome, Scope = scope, S = row?.ServerId ?? 0, K = row?.Key, B = row?.Board,
                P = PilotOfGid(gid), W = world };
            Resolve(p);
            _st.Pending.Add(p);
            if (!Required(scope))
                Apply(p, $"{scope}:{roomId}:{gid}:{now}", publish: true, reason: "");   // that scope isn't gated: own claim counts
            Recount();
            Save();
        }
    }

    /// <summary>
    /// A decided match (this server hosted it, or the host's signed verdict for a peer room). For each of OUR players in
    /// <paramref name="ourGids"/>: published once when the match was confirmed and the outcome matches what our own card
    /// server claimed; otherwise withheld. Idempotent by (match id, gid).
    /// </summary>
    public int Decide(string matchId, uint roomId, long committedAt, IEnumerable<string> ourGids, IReadOnlyDictionary<string, string>? confirmed, string reason,
        int world = 0)
    {
        var applied = 0;
        lock (_gate)
        {
            if (_st.ActivatedAt <= 0) return 0;
            foreach (var gid in ourGids)
            {
                var id = matchId + "|" + gid;
                if (_st.Decided.ContainsKey(id)) { _st.DuplicateCount++; continue; }
                var p = _st.Pending.Where(x => !x.Done && x.Room == roomId && x.Gid == gid && x.At >= committedAt - SkewSeconds && x.At - committedAt <= _opt.PendingSeconds * 2)
                    .OrderBy(x => Math.Abs(x.At - committedAt)).FirstOrDefault();
                if (p is null)
                {
                    // nothing claimed here for this player: nothing to show, but remember the decision
                    _st.Decided[id] = Now();
                    continue;
                }
                if (p.W == 0) p.W = world;
                var ok = confirmed != null && confirmed.TryGetValue(gid, out var o) && o == p.Out;
                Apply(p, id, ok, ok ? "" : confirmed != null ? "home-disagrees" : reason);
                applied++;
            }
            if (applied > 0) { Recount(); Save(); }
        }
        return applied;
    }

    /// <summary>Claims nobody decided in time are withheld (missing). Old decided keys are forgotten. Call periodically.</summary>
    public int Expire()
    {
        var now = Now();
        var n = 0;
        lock (_gate)
        {
            if (_st.ActivatedAt <= 0) return 0;
            foreach (var p in _st.Pending.Where(p => !p.Done && now - p.At > _opt.PendingSeconds).ToList())
            {
                Apply(p, $"expired:{p.Room}:{p.Gid}:{p.At}", publish: false, reason: "missing");
                n++;
            }
            var pruned = Prune(now, force: false);
            if (n > 0 || pruned || _rankDirty) { Recount(); Save(); }
        }
        return n;
    }

    private void Apply(Pend p, string id, bool publish, string reason)
    {
        Resolve(p);   // [fed-release] the card's snapshot may have arrived after its claim
        p.Done = true;
        _st.Decided[id] = Now();
        var a = p.K is null || p.B is null ? null : Get(p.S, p.K, p.B, create: true);
        if (publish)
        {
            _st.PublishedCount++;
            if (a != null)
            {
                if (p.Out == "win") a.Cw++;
                else if (p.Out == "loss") a.Cl++;
            }
        }
        else
        {
            _st.WithheldCount++;
            var r = string.IsNullOrEmpty(reason) ? "withheld" : reason;
            _st.WithheldReasons[r] = _st.WithheldReasons.GetValueOrDefault(r) + 1;
            if (a != null)
            {
                if (p.Out == "win") a.Ww++;
                else if (p.Out == "loss") a.Wl++;
            }
            _say?.Invoke($"LEADERBOARD withheld room={p.Room} ({r}); the card keeps its own result");
        }
    }

    /// <summary>The numbers the boards show: never more wins or losses than baseline + confirmed, and the card's class /
    /// grade / rate only when none of its matches on that board is still pending.</summary>
    public LeaderboardStats? Publish(uint serverId, string key, string board, LeaderboardStats raw)
    {
        lock (_gate)
        {
            if (_st.ActivatedAt <= 0 || !(_opt.RequireCross || _opt.RequireLocal)) return raw;
            _acct.TryGetValue((serverId, key, board), out var a);
            var w = Math.Min(raw.Wins, (a?.Bw ?? 0) + (a?.Cw ?? 0));
            var l = Math.Min(raw.Losses, (a?.Bl ?? 0) + (a?.Cl ?? 0));
            if (w + l == 0) return null;
            LeaderboardStats? shown;
            if (a is null || a.Pending == 0)
            {
                shown = CleanOf(raw);
                if (a != null && _opt.RankFromConfirmed) shown = RankOf(a, raw);
                if (a != null) a.Clean = shown;
            }
            else shown = a.Clean;
            return new LeaderboardStats
            {
                Wins = w, Losses = l,
                ClassId = shown?.ClassId ?? 0, Grade = shown?.Grade ?? 0, Rate = shown?.Rate ?? 0, TopSuitId = shown?.TopSuitId ?? 0,
            };
        }
    }

    public IEnumerable<(uint ServerId, string Key, LeaderboardStats Stats)> ConfirmedAccounts(string board)
    {
        var list = new List<(uint, string, LeaderboardStats)>();
        lock (_gate)
        {
            if (_st.ActivatedAt <= 0 || !(_opt.RequireCross || _opt.RequireLocal)) return list;
            foreach (var a in _acct.Values)
            {
                if (!string.Equals(a.B, board, StringComparison.Ordinal)) continue;
                var w = a.Bw + a.Cw;
                var l = a.Bl + a.Cl;
                if (w + l == 0) continue;
                var rank = a.R ?? a.Clean;
                list.Add((a.S, a.K, new LeaderboardStats
                {
                    Wins = w, Losses = l,
                    ClassId = rank?.ClassId ?? 0, Grade = rank?.Grade ?? 0, Rate = rank?.Rate ?? 0, TopSuitId = rank?.TopSuitId ?? 0,
                }));
            }
        }
        return list;
    }

    /// <summary>Linear class step: class 1 grade 10 = 1 ... class 4 grade 1 = 40 (grade 0 = bottom of its class).</summary>
    internal static int LevelOf(uint classId, uint grade)
    {
        if (classId == 0) return 0;
        var g = grade is >= 1 and <= 10 ? (int)grade : 10;
        return ((int)Math.Min(classId, 4u) - 1) * 10 + (11 - g);
    }

    private static (uint ClassId, uint Grade) FromLevel(int level, uint rawGrade)
    {
        if (level <= 0) return (0, 0);
        var c = (uint)((level - 1) / 10 + 1);
        var g = (uint)(11 - ((level - 1) % 10 + 1));
        return (c, rawGrade == 0 && g == 10 ? 0u : g);
    }

    /// <summary>[2026-11-24 security audit M2] The class / grade / rate the boards may show: the card's own numbers when
    /// they are no higher than the last accepted ones plus what the confirmed matches since then allow.</summary>
    private LeaderboardStats RankOf(Account a, LeaderboardStats raw)
    {
        var n = a.Cw + a.Cl;
        if (a.R is null)
        {
            if (!a.T)
            {
                // grandfathered (on the boards before this rule): what the boards show today
                a.R = a.Clean is { } c0 ? CleanOf(c0) : CleanOf(raw);
                a.Rn = n;
            }
            else
            {
                a.R = new LeaderboardStats { ClassId = raw.ClassId == 0 ? 0u : 1u, Grade = raw.Grade == 0 ? 0u : 10u, Rate = Math.Min(raw.Rate, _opt.StartRate) };
                a.Rn = 0;
            }
        }
        var r = a.R;
        if (raw.ClassId == 0 && r.ClassId != 0)   // the card didn't report a class: keep the accepted one, never reset it
            return new LeaderboardStats { ClassId = r.ClassId, Grade = r.Grade, Rate = r.Rate, TopSuitId = raw.TopSuitId };
        var steps = (int)Math.Min(n > a.Rn ? n - a.Rn : 0, 1000);
        var lastLevel = LevelOf(r.ClassId, r.Grade);
        var rawLevel = LevelOf(raw.ClassId, raw.Grade);
        var level = Math.Min(rawLevel, lastLevel + steps * Math.Max(0, _opt.MaxLevelStepPerMatch));
        var rate = Math.Min(raw.Rate, r.Rate + steps * Math.Max(0, _opt.MaxRateStepPerMatch));
        var (cls, grade) = level == rawLevel ? (raw.ClassId, raw.Grade) : FromLevel(level, raw.Grade);
        var shown = new LeaderboardStats { ClassId = cls, Grade = grade, Rate = rate, TopSuitId = raw.TopSuitId };
        if (steps > 0 || level < lastLevel || rate < r.Rate)
        {
            a.R = new LeaderboardStats { ClassId = shown.ClassId, Grade = shown.Grade, Rate = shown.Rate };
            a.Rn = n;
            _rankDirty = true;
        }
        return shown;
    }

    private bool _rankDirty;

    private static LeaderboardStats CleanOf(LeaderboardStats s) => new() { ClassId = s.ClassId, Grade = s.Grade, Rate = s.Rate, TopSuitId = s.TopSuitId };

    private Account? Get(uint s, string k, string b, bool create)
    {
        if (_acct.TryGetValue((s, k, b), out var a)) return a;
        if (!create || _acct.Count >= MaxAccounts) return null;
        a = new Account { S = s, K = k, B = b, T = true };
        _acct[(s, k, b)] = a;
        _st.Accounts.Add(a);
        return a;
    }

    private void Recount()
    {
        foreach (var a in _st.Accounts) a.Pending = 0;
        foreach (var p in _st.Pending)
            if (!p.Done && p.K != null && p.B != null && _acct.TryGetValue((p.S, p.K, p.B), out var a)) a.Pending++;
    }

    private bool Prune(long now, bool force)
    {
        var before = _st.Pending.Count + _st.Decided.Count;
        _st.Pending.RemoveAll(p => p.Done && now - p.At > _opt.PendingSeconds * 2);
        foreach (var k in _st.Decided.Where(kv => now - kv.Value > _opt.DecidedKeepSeconds).Select(kv => kv.Key).ToList()) _st.Decided.Remove(k);
        if (force || _st.Decided.Count > MaxDecided)
        {
            foreach (var k in _st.Decided.OrderBy(kv => kv.Value).Take(Math.Max(0, _st.Decided.Count - MaxDecided * 9 / 10)).Select(kv => kv.Key).ToList())
                _st.Decided.Remove(k);
            if (_st.Pending.Count >= MaxPending)
                _st.Pending.RemoveAll(p => p.Done);
        }
        return _st.Pending.Count + _st.Decided.Count != before;
    }

    // ---------------- operator view ----------------

    public System.Text.Json.Nodes.JsonObject StatusJson()
    {
        lock (_gate)
        {
            var reasons = new System.Text.Json.Nodes.JsonObject();
            foreach (var (k, v) in _st.WithheldReasons.OrderBy(k => k.Key, StringComparer.Ordinal)) reasons[k] = v;
            var pend = _st.Pending.Where(p => !p.Done).ToList();
            return new System.Text.Json.Nodes.JsonObject
            {
                ["active"] = _st.ActivatedAt > 0 && (_opt.RequireCross || _opt.RequireLocal),
                ["requireCross"] = _opt.RequireCross, ["requireLocal"] = _opt.RequireLocal,
                ["pendingHours"] = Math.Round(_opt.PendingSeconds / 3600.0, 1),
                ["activatedAt"] = _st.ActivatedAt,
                ["pending"] = pend.Count, ["pendingCross"] = pend.Count(p => p.Scope == LeaderboardScope.Cross),
                ["published"] = _st.PublishedCount, ["withheld"] = _st.WithheldCount, ["duplicates"] = _st.DuplicateCount,
                ["withheldReasons"] = reasons, ["cards"] = _st.Accounts.Count,
                ["rowsFromPilot"] = RowsFromPilot, ["rowsOverridden"] = RowsOverridden,
            };
        }
    }

    // ---------------- persistence (atomic replace; a bad file never stops the server) ----------------

    private void Load()
    {
        if (_path == null || !File.Exists(_path)) return;
        try
        {
            var st = JsonSerializer.Deserialize<State>(File.ReadAllText(_path), Json);
            if (st == null) return;
            _st = st;
            _st.Accounts ??= new(); _st.Pending ??= new(); _st.Decided ??= new(); _st.WithheldReasons ??= new();
            foreach (var a in _st.Accounts.Where(a => a.S != 0 && a.K.Length > 0 && a.B.Length > 0)) _acct[(a.S, a.K, a.B)] = a;
            _st.Accounts = _acct.Values.ToList();
            Recount();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // keep the unreadable file for inspection and start a new ledger: the next switch-on takes today's numbers as the
            // baseline again, so a broken file can only stop hiding matches, never take anything off the boards
            try { File.Copy(_path, _path + ".corrupt-" + Now(), overwrite: false); } catch (Exception) { }
            _say?.Invoke($"LEADERBOARD confirm ledger unreadable ({ex.GetType().Name}); kept as .corrupt, starting a new one");
        }
    }

    private void Save()
    {
        _rankDirty = false;
        if (_path == null) return;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(_path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_st, Json));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _say?.Invoke($"LEADERBOARD confirm ledger not saved ({ex.GetType().Name})");
        }
    }
}
