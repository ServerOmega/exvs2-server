namespace Exvs2.Master.Boards;

/// <summary>
/// [exvs2-lobbies 2026-12-06 combined board] Merges the boards of every server the master lists into one board with one row
/// per player (docs/COMBINED-BOARD.md). Pure code: no network, no clock, no state, so it is easy to test.
///
/// A server's feed row carries an opaque player id (<c>p1-…</c>, derived from the card's board key, never the key itself),
/// the numbers that server's own board shows (<see cref="FeedRow.Confirmed"/>) and the card's own lifetime total from its
/// snapshot (<see cref="FeedRow.Reported"/>). Rules, per player and board:
///  • Wins and losses: the sum of the confirmed numbers over the servers the player is on, never more than the largest
///    lifetime total any server reports for that card. A card's matches are therefore never counted twice, whether a
///    server shows its confirmed matches only, shows the raw snapshot, or both servers share an older baseline.
///    No <c>Reported</c> in a feed (an older server) counts as Reported = Confirmed, which makes the total the best single row.
///    A row from a server that confirmed matches but holds no snapshot of the card (<see cref="FeedRow.NoSnapshot"/>) is added to the
///    sum and doesn't count toward the cap; with no row that holds the snapshot, the sum is uncapped.
///  • Class, grade and rate (class boards): one row's values, the one with the highest class then rate (rate can't be added;
///    every server only lets a rank climb by a limited step per confirmed match, so the highest is the most advanced
///    and is still bounded). Ties go to the row with more matches.
///  • Favorite suit: that of the row with the most matches that names one.
///  • Name: the name of the row with the most matches that has one ([2026-12-13 show names]: a hidden flag from a server no
///    longer hides it); hidden only when no server sent a name.
///  • The master's own minimum applies to the merged total, so 3 matches on one server and 3 on another rank at 6 of 5.
/// The output has no id of any kind.
/// </summary>
public static class CombinedBoard
{
    public const int MaxRowsPerServer = 5000, MaxNameChars = 40;
    public const uint MaxCount = 10_000_000;

    public sealed record Stats(uint Wins, uint Losses, uint ClassId, uint Grade, float Rate, uint TopSuitId)
    {
        public uint Matches => (uint)Math.Min((ulong)Wins + Losses, uint.MaxValue);
    }

    /// <param name="NoSnapshot">The server confirmed matches for this card but holds no snapshot of it (the card's Client is set to another
    /// server): its numbers are added to the sum, but it says nothing about the card's own lifetime total, so it can't raise the cap.</param>
    public sealed record FeedRow(string Pid, string? Name, bool Hidden, Stats Confirmed, Stats? Reported, bool NoSnapshot = false);

    /// <summary>One server's rows for one board. <see cref="Server"/> is only used to drop a server that lists a player twice.</summary>
    public sealed record ServerFeed(string Server, IReadOnlyList<FeedRow> Rows);

    public sealed record Row(int Rank, string? Name, bool Hidden, uint ClassId, uint Grade, float Rate, uint Wins, uint Losses,
        uint Matches, double WinRate, uint TopSuitId);

    public sealed record Page(string Board, int MinMatches, int Ranked, IReadOnlyList<Row> Rows, int ProvisionalCount, IReadOnlyList<Row> Provisional);

    public static bool IsClassBoard(string board) => board is "class-solo" or "class-team";

    public static Page Merge(string board, IEnumerable<ServerFeed> feeds, int minMatches = 5, int limit = 200)
    {
        var isClass = IsClassBoard(board);
        // 1) group by player id; one row per (server, player)
        var byPid = new Dictionary<string, List<FeedRow>>(StringComparer.Ordinal);
        foreach (var feed in feeds)
        {
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);   // pid -> index in byPid[pid]
            foreach (var r in feed.Rows.Take(MaxRowsPerServer))
            {
                // [2026-12-08 board names] a row with no numbers but a name (or the hidden flag) is kept: it names the card when
                // another server confirmed its matches on this board. It adds nothing to any total, and a card with no confirmed
                // match anywhere is still dropped below (wins + losses == 0).
                if (!ValidPid(r.Pid) || r.Confirmed.Matches == 0 && (r.Reported?.Matches ?? 0) == 0
                    && string.IsNullOrWhiteSpace(r.Name) && !r.Hidden) continue;
                if (!byPid.TryGetValue(r.Pid, out var list)) byPid[r.Pid] = list = new List<FeedRow>();
                if (seen.TryGetValue(r.Pid, out var at))
                {
                    // [2026-12-08 board names] the same server lists the player twice: keep the first row's numbers (a server can't
                    // add to its own sum by repeating a player) and take a name or the hidden flag from the repeat
                    var first = list[at];
                    // [2026-12-13 show names] keep whichever copy has a name; hidden only when neither has one
                    var nm = string.IsNullOrWhiteSpace(first.Name) ? r.Name : first.Name;
                    list[at] = first with { Hidden = string.IsNullOrWhiteSpace(nm), Name = string.IsNullOrWhiteSpace(nm) ? null : nm };
                    continue;
                }
                seen[r.Pid] = list.Count;
                list.Add(r);
            }
        }
        // 2) one merged player each
        var merged = new List<(string Pid, Row Row)>();
        foreach (var (pid, rows) in byPid)
        {
            var conf = rows.Select(r => Clamp(r.Confirmed)).ToList();
            var rep = rows.Select((r, i) => r.Reported is null ? conf[i] : Clamp(r.Reported)).ToList();
            // the cap is the largest lifetime total a server that holds the card's snapshot reports; with none (every row is a
            // server that only confirmed matches) the confirmed matches are all there is, so they just add up
            // a name-only row (no snapshot numbers on this board, nothing confirmed) says nothing about the card's total either
            var held = Enumerable.Range(0, rows.Count).Where(i => !rows[i].NoSnapshot
                && !(rows[i].Confirmed.Matches == 0 && (rows[i].Reported?.Matches ?? 0) == 0)).ToList();
            var winsCap = held.Count > 0 ? held.Max(i => rep[i].Wins) : MaxCount;
            var lossesCap = held.Count > 0 ? held.Max(i => rep[i].Losses) : MaxCount;
            var wins = Math.Min(Sum(conf.Select(c => c.Wins)), winsCap);
            var losses = Math.Min(Sum(conf.Select(c => c.Losses)), lossesCap);
            if (wins + losses == 0) continue;

            var matchesTotal = wins + losses;
            // [2026-12-08 board-feed fix] a card's snapshot and its confirmed matches can be on different servers, so the server that
            // knows the class may have confirmed none of the matches. Its reported class counts too, limited the same way a single
            // server limits a card (MaxClassStepsPerMatch / MaxRatePerMatch per merged confirmed match from a new card's start).
            var rank = Enumerable.Range(0, rows.Count).Select(i => (conf[i].ClassId, conf[i].Grade, conf[i].Rate, Matches: conf[i].Matches)).ToList();
            if (isClass)
                for (var i = 0; i < rows.Count; i++)
                    if (rows[i].Reported is not null && rep[i].ClassId != 0)
                        { var l = LimitedRank(rep[i], matchesTotal); rank.Add((l.ClassId, l.Grade, l.Rate, conf[i].Matches)); }
            var bestRank = rank.OrderByDescending(x => x.ClassId).ThenByDescending(x => x.Rate).ThenByDescending(x => x.Matches).First();
            var bestSuit = Enumerable.Range(0, rows.Count).Where(i => conf[i].TopSuitId != 0)
                .OrderByDescending(i => conf[i].Matches).ThenBy(i => conf[i].TopSuitId).Cast<int?>().FirstOrDefault();
            // [2026-12-13 show names] a name any server sent is shown, even if a server marked the player hidden
            var bestName = Enumerable.Range(0, rows.Count).Where(i => !string.IsNullOrWhiteSpace(rows[i].Name))
                .OrderByDescending(i => conf[i].Matches).ThenBy(i => rows[i].Name, StringComparer.Ordinal).Cast<int?>().FirstOrDefault();
            var name = bestName is null ? null : CleanName(rows[bestName.Value].Name);
            var hidden = string.IsNullOrWhiteSpace(name);   // hidden only when no server sent a name
            var matches = wins + losses;
            merged.Add((pid, new Row(0, name, hidden || name is null,
                isClass ? bestRank.ClassId : 0, isClass ? bestRank.Grade : 0, isClass ? MathF.Round(bestRank.Rate, 1) : 0,
                wins, losses, matches, Math.Round(100.0 * wins / matches, 1), bestSuit is { } s ? conf[s].TopSuitId : 0)));
        }
        // 3) rank like a single matchmaker's board does (class, rate, Wilson, matches; mix by Wilson, wins, matches)
        var min = Math.Max(1, minMatches);
        var ranked = Order(merged.Where(m => m.Row.Matches >= min), isClass).ToList();
        var under = Order(merged.Where(m => m.Row.Matches < min), isClass).ToList();
        return new Page(board, min, ranked.Count,
            ranked.Take(limit).Select((m, i) => m.Row with { Rank = i + 1 }).ToList(),
            under.Count, under.Take(limit).Select((m, i) => m.Row with { Rank = i + 1 }).ToList());
    }

    /// <summary>The most a server can have a card climb per confirmed match (the matchmaker's own limits, its defaults).</summary>
    public const int MaxClassStepsPerMatch = 5;
    public const float MaxRatePerMatch = 100, StartRate = 1500;

    /// <summary>Linear class step: class 1 grade 10 = 1 ... class 4 grade 1 = 40 (grade 0 = bottom of its class); the matchmaker's LevelOf.</summary>
    public static int LevelOf(uint classId, uint grade)
    {
        if (classId == 0) return 0;
        var g = grade is >= 1 and <= 10 ? (int)grade : 10;
        return ((int)Math.Min(classId, 4u) - 1) * 10 + (11 - g);
    }

    public static (uint ClassId, uint Grade) FromLevel(int level, uint rawGrade)
    {
        if (level <= 0) return (0, 0);
        var c = (uint)((level - 1) / 10 + 1);
        var g = (uint)(11 - ((level - 1) % 10 + 1));
        return (c, rawGrade == 0 && g == 10 ? 0u : g);
    }

    /// <summary>A card's own reported class, grade and rate cut back to what <paramref name="matches"/> confirmed matches allow
    /// from a new card's start (class 1 grade 10, rate 1500): a server can't report a jump no number of matches would earn.</summary>
    internal static (uint ClassId, uint Grade, float Rate) LimitedRank(Stats reported, uint matches)
    {
        var steps = (long)Math.Min(matches, 100_000u);
        var level = Math.Min(LevelOf(reported.ClassId, reported.Grade), (int)Math.Min(1 + steps * MaxClassStepsPerMatch, 40));
        var (cls, grade) = level == LevelOf(reported.ClassId, reported.Grade) ? (reported.ClassId, reported.Grade) : FromLevel(level, reported.Grade);
        var rate = Math.Min(reported.Rate, StartRate + steps * MaxRatePerMatch);
        return (cls, grade, rate);
    }

    private static IEnumerable<(string Pid, Row Row)> Order(IEnumerable<(string Pid, Row Row)> rows, bool isClass)
    {
        IOrderedEnumerable<(string Pid, Row Row)> o = isClass
            ? rows.OrderByDescending(x => x.Row.ClassId).ThenByDescending(x => x.Row.Rate)
                .ThenByDescending(x => Wilson(x.Row.Wins, x.Row.Matches)).ThenByDescending(x => x.Row.Matches)
            : rows.OrderByDescending(x => Wilson(x.Row.Wins, x.Row.Matches)).ThenByDescending(x => x.Row.Wins).ThenByDescending(x => x.Row.Matches);
        return o.ThenBy(x => x.Row.Name ?? "", StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Pid, StringComparer.Ordinal);
    }

    /// <summary>Lower bound of the 95% Wilson score interval (the same ranking a matchmaker's own board uses).</summary>
    public static double Wilson(uint wins, uint matches)
    {
        if (matches == 0) return 0;
        const double z = 1.96;
        double n = matches, p = wins / n;
        return (p + z * z / (2 * n) - z * Math.Sqrt((p * (1 - p) + z * z / (4 * n)) / n)) / (1 + z * z / n);
    }

    private static bool ValidPid(string? pid)
    {
        if (pid is not { Length: 27 } || !pid.StartsWith("p1-", StringComparison.Ordinal)) return false;
        for (var i = 3; i < pid.Length; i++) if (!(pid[i] is >= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }

    private static uint Sum(IEnumerable<uint> v) => (uint)Math.Min(v.Aggregate(0UL, (a, x) => a + x), MaxCount);

    private static Stats Clamp(Stats s) => new(Math.Min(s.Wins, MaxCount), Math.Min(s.Losses, MaxCount),
        s.ClassId <= 4 ? s.ClassId : 0, s.Grade <= 10 ? s.Grade : 0,
        float.IsFinite(s.Rate) ? Math.Clamp(s.Rate, 0f, 100_000f) : 0f, s.TopSuitId <= 100_000_000 ? s.TopSuitId : 0);

    private static string? CleanName(string? n)
    {
        var t = new string((n ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (t.Length > MaxNameChars) t = t[..MaxNameChars];
        return t.Length == 0 ? null : t;
    }
}
