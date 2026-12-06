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
///  • Class, grade and rate (class boards): one row's values, the one with the highest class then rate (rate can't be added;
///    every server only lets a rank climb by a limited step per confirmed match, so the highest is the most advanced
///    and is still bounded). Ties go to the row with more matches.
///  • Favorite suit: that of the row with the most matches that names one.
///  • Name: hidden when any server says the player is hidden; otherwise the name of the row with the most matches.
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

    public sealed record FeedRow(string Pid, string? Name, bool Hidden, Stats Confirmed, Stats? Reported);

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
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in feed.Rows.Take(MaxRowsPerServer))
            {
                if (!ValidPid(r.Pid) || r.Confirmed.Matches == 0 && (r.Reported?.Matches ?? 0) == 0) continue;
                if (!seen.Add(r.Pid)) continue;
                if (!byPid.TryGetValue(r.Pid, out var list)) byPid[r.Pid] = list = new List<FeedRow>();
                list.Add(r);
            }
        }
        // 2) one merged player each
        var merged = new List<(string Pid, Row Row)>();
        foreach (var (pid, rows) in byPid)
        {
            var conf = rows.Select(r => Clamp(r.Confirmed)).ToList();
            var rep = rows.Select((r, i) => r.Reported is null ? conf[i] : Clamp(r.Reported)).ToList();
            var wins = Math.Min(Sum(conf.Select(c => c.Wins)), rep.Max(x => x.Wins));
            var losses = Math.Min(Sum(conf.Select(c => c.Losses)), rep.Max(x => x.Losses));
            if (wins + losses == 0) continue;

            var bestRank = Enumerable.Range(0, rows.Count)
                .OrderByDescending(i => conf[i].ClassId).ThenByDescending(i => conf[i].Rate).ThenByDescending(i => conf[i].Matches).First();
            var bestSuit = Enumerable.Range(0, rows.Count).Where(i => conf[i].TopSuitId != 0)
                .OrderByDescending(i => conf[i].Matches).ThenBy(i => conf[i].TopSuitId).Cast<int?>().FirstOrDefault();
            var hidden = rows.Any(r => r.Hidden);
            var bestName = Enumerable.Range(0, rows.Count).Where(i => !string.IsNullOrWhiteSpace(rows[i].Name))
                .OrderByDescending(i => conf[i].Matches).ThenBy(i => rows[i].Name, StringComparer.Ordinal).Cast<int?>().FirstOrDefault();
            var name = hidden || bestName is null ? null : CleanName(rows[bestName.Value].Name);
            var matches = wins + losses;
            merged.Add((pid, new Row(0, name, hidden || name is null,
                isClass ? conf[bestRank].ClassId : 0, isClass ? conf[bestRank].Grade : 0, isClass ? MathF.Round(conf[bestRank].Rate, 1) : 0,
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
