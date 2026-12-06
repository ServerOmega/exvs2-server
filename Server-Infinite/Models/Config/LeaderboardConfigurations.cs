namespace ServerInfinite.Models.Config;

/// <summary>
/// [exvs2-lobbies 2026-11-16] Global leaderboards (Class solo, Class team, Mix). Card servers send a snapshot of
/// their cards' online records to the shared matchmaker's /tag API (same X-Tag-Secret, rate limit and allowlist as
/// online tag / friends); the matchmaker keeps one board per region (one matchmaker = one region) and serves it to
/// card servers (/tag/leaderboard) and, if <see cref="PublicPage"/>, to anyone (/leaderboard).
/// No card secret ever leaves the card server: each card is sent as an opaque salted hash, a name and numbers.
/// See ONLINE_MATCHMAKING.md "Global leaderboards".
/// </summary>
public class LeaderboardConfigurations
{
    /// <summary>Master switch on both sides. false: no snapshots are sent, /tag/leaderboard and /leaderboard answer 404,
    /// and the WebUI hides the Leaderboards section.</summary>
    public bool Enabled { get; set; } = true;

    // ---------------- card-server side ----------------

    /// <summary>Card server: send snapshots to the matchmaker (periodically and soon after each saved online result).</summary>
    public bool SubmitEnabled { get; set; } = true;

    /// <summary>Card server: full snapshot every this many minutes (min 1).</summary>
    public double SubmitIntervalMinutes { get; set; } = 10;

    /// <summary>Card server: after a saved online Class / Mix result, send a snapshot this many seconds later
    /// (results of one match are batched). 0 = only the periodic snapshot.</summary>
    public double SubmitAfterResultSeconds { get; set; } = 15;

    /// <summary>Card server: a card is sent once it has at least this many matches on any board.</summary>
    public int SubmitMinMatches { get; set; } = 1;

    /// <summary>Card server: random per-server salt for the card hash (created on first use, keep it with the DB).</summary>
    public string SaltFile { get; set; } = "leaderboard_salt.txt";

    /// <summary>Card server: cards whose players chose to hide their name on the boards.</summary>
    public string HiddenFile { get; set; } = "leaderboard_hidden.json";

    /// <summary>Card server: hide every name unless the player opts in (Stats tab). false = names shown unless hidden.</summary>
    public bool HideNamesByDefault { get; set; } = false;

    /// <summary>Card server: the WebUI's board reply is cached this many seconds.</summary>
    public int ViewCacheSeconds { get; set; } = 30;

    // ---------------- matchmaker side (the process that owns /tag) ----------------

    /// <summary>Matchmaker: accept snapshots from card servers.</summary>
    public bool AcceptSubmissions { get; set; } = true;

    /// <summary>Matchmaker: JSON file with the stored rows.</summary>
    public string StateFile { get; set; } = "leaderboard.json";

    // ---------------- [2026-11-23 confirmed leaderboard] (docs/FEDERATION-MATCHLOG.md) ----------------
    // Needs the signed match log (Federation.Enabled + Federation.MatchLog.Enabled): without it nothing can confirm a
    // match, so the boards stay exactly as before (snapshot numbers) and the operator page says the gate is inactive.

    /// <summary>Matchmaker: a cross-server match counts on the boards only after EVERY human cab in it (up to 4) reported the
    /// same result (CPU seats exempt). Mismatched or missing = not shown; the players' own cards are never changed.</summary>
    public bool RequireAllCabsConfirm { get; set; } = true;

    /// <summary>Matchmaker: the same rule for matches this matchmaker made itself (all cabs on this matchmaker, any card
    /// server). On by default so every board number means the same thing; switch off to count a local match on the
    /// player's own card server's word (the old behaviour for local matches).</summary>
    public bool RequireAllCabsConfirmLocal { get; set; } = true;

    /// <summary>[2026-11-24 security audit M2] Matchmaker, with the confirm gate on: a card's class / grade / rate on the
    /// boards move only with confirmed matches: up by at most <see cref="RankMaxClassStepsPerMatch"/> grades and
    /// <see cref="RankMaxRatePerMatch"/> rate per confirmed match since the last accepted value (down at any time). Cards
    /// already on the boards keep what they show today. false = the card's own numbers (the behaviour before).</summary>
    public bool RankFromConfirmed { get; set; } = true;
    public int RankMaxClassStepsPerMatch { get; set; } = 5;
    public float RankMaxRatePerMatch { get; set; } = 100;
    /// <summary>A card new to the boards starts at the lowest grade of class 1 and this rate (a new card's class rate).</summary>
    public float RankStartRate { get; set; } = 1500;

    /// <summary>Matchmaker: hours a claimed match may wait for every cab (and, for a peer's room, for the host's verdict)
    /// before it is withheld as missing. 0 = Federation.MatchLog.ClaimWindowHours + 1.</summary>
    public double ConfirmPendingHours { get; set; } = 0;

    /// <summary>Matchmaker: the confirm ledger (baselines, confirmed counts, decided (match, player) keys). Keep it with
    /// <see cref="StateFile"/>: deleting it re-baselines at the next start (never takes numbers off the boards).</summary>
    public string ConfirmLedgerFile { get; set; } = "leaderboard_confirmed.json";

    /// <summary>Region label shown on the boards (for example "Los Angeles" or "Europe"). Empty = none.</summary>
    public string RegionName { get; set; } = "";

    /// <summary>Matchmaker: a player is listed on a board after this many matches on it.</summary>
    public int MinMatches { get; set; } = 5;

    /// <summary>Matchmaker: also return players who have at least one match but fewer than <see cref="MinMatches"/>,
    /// in a separate provisional / unranked list. Ranked rows are unchanged. Default on so early records are visible
    /// after a wipe; set false to hide them.</summary>
    public bool ShowProvisional { get; set; } = true;

    /// <summary>Matchmaker: most rows a board reply returns (also caps ?limit=).</summary>
    public int MaxRows { get; set; } = 100;

    /// <summary>Matchmaker: one snapshot per card server every this many seconds; faster ones get 429.</summary>
    public int MinSubmitIntervalSeconds { get; set; } = 20;

    /// <summary>Matchmaker: largest snapshot body in bytes (413 above it).</summary>
    public int MaxSubmitBytes { get; set; } = 512 * 1024;

    /// <summary>Matchmaker: most cards in one snapshot.</summary>
    public int MaxEntriesPerSubmit { get; set; } = 2000;

    /// <summary>Matchmaker: most stored cards per card server and in total, and most card servers.</summary>
    public int MaxEntriesPerServer { get; set; } = 5000;
    public int MaxTotalEntries { get; set; } = 100_000;
    public int MaxServers { get; set; } = 1000;

    /// <summary>Matchmaker: rows not refreshed for this many days are dropped (0 = never).</summary>
    public double EntryExpiryDays { get; set; } = 60;

    /// <summary>Matchmaker: snapshots stamped more than this many minutes in the future are refused, and snapshots
    /// older than <see cref="MaxSnapshotAgeHours"/> are ignored as stale.</summary>
    public double MaxClockSkewMinutes { get; set; } = 10;
    public double MaxSnapshotAgeHours { get; set; } = 24;

    /// <summary>[2026-12-06 combined board] Matchmaker: answer the signed GET /fed/v1/board from a master this server publishes
    /// to, so the master can merge this board with the other servers' into one "All servers" board with one row per player
    /// (docs/COMBINED-BOARD.md). Rows carry a one-way player id and the board's numbers, never a card key or id. Off: that
    /// path answers 404 and the server stays out of the combined board. Needs <c>MasterServer</c> publishing.</summary>
    public bool ShareWithMasters { get; set; } = true;

    /// <summary>Matchmaker: serve the read-only page /leaderboard and its JSON /leaderboard/data to anyone (also from
    /// the internet when Security.AccessMode is PublicMatchmaker). false = boards only via /tag (card servers).</summary>
    public bool PublicPage { get; set; } = true;

    /// <summary>Matchmaker: per source IP token bucket for /leaderboard (0 = off).</summary>
    public int PublicRequestsPerMinute { get; set; } = 60;
    public int PublicBurst { get; set; } = 20;
}
