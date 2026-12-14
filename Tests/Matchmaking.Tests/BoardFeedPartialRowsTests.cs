using System.Text.Json;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// 2026-12-08: a card's snapshot is stored on the matchmaker its Client is set to, but its matches are confirmed on the
/// matchmaker that hosted the room. The feed to the master used to list only cards with a snapshot AND a confirmed match on
/// the same matchmaker, so the busiest players of a server were missing from the "All servers" board.
/// </summary>
public sealed class BoardFeedPartialRowsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "feedrows-tests-" + Guid.NewGuid().ToString("n"));
    private readonly DateTime _now = new(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc);
    private const uint Srv = 2078;
    private const string B = LeaderboardBoards.ClassSolo;
    private static string Key(int i) => i.ToString("x").PadLeft(32, '0');
    private uint _room = 1;

    public BoardFeedPartialRowsTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private ConfirmedLeaderboard Ledger(string name = "ledger.json")
    {
        // local rooms not gated, like the servers: a card server's own claim counts at once
        var l = new ConfirmedLeaderboard(Path.Combine(_root, name),
            new ConfirmedLeaderboard.Options { RequireCross = true, RequireLocal = false }, () => new DateTimeOffset(_now));
        l.Activate(Array.Empty<(uint, string, string, LeaderboardStats)>());
        return l;
    }

    private LeaderboardStore Store(ConfirmedLeaderboard? gate) => new() { UtcNow = () => _now, MinMatches = 5, Gate = gate };
    private long NowMs => new DateTimeOffset(_now).ToUnixTimeMilliseconds();

    private void Claim(ConfirmedLeaderboard l, int card, string outcome, string board = B) =>
        l.NoteClaim(_room++, $"home/{Srv}000001", outcome, new LeaderboardRowRef(Srv, Key(card), board));

    private static LeaderboardEntryIn Solo(int i, string name, uint w, uint l, bool hidden = false) => new()
    {
        Key = Key(i), Name = hidden ? "" : name, Hidden = hidden,
        ClassSolo = new LeaderboardStats { Wins = w, Losses = l, ClassId = 2, Grade = 4, Rate = 1650, TopSuitId = 7 },
    };

    [Fact]
    public void A_card_with_confirmed_matches_here_but_no_snapshot_here_is_still_listed()
    {
        var ledger = Ledger();
        var s = Store(ledger);   // no snapshot for card 1 on this matchmaker
        for (var i = 0; i < 8; i++) Claim(ledger, 1, "win");
        for (var i = 0; i < 4; i++) Claim(ledger, 1, "loss");
        var row = Assert.Single(s.AggregatorRows(B));
        Assert.Equal(BoardPid.Of(Key(1)), row.Pid);
        Assert.Equal((8u, 4u), (row.Confirmed.Wins, row.Confirmed.Losses));
        Assert.Null(row.Reported);   // no snapshot here: it says nothing about the card's own total
        Assert.Null(row.Name);                      // no name known here
        Assert.True(row.Hidden);                    // [2026-12-13 show names] hidden only means "no name": the master shows it as unnamed
        Assert.DoesNotContain(Key(1), JsonSerializer.Serialize(row));
        // this matchmaker's own public board is unchanged: it only ever lists cards it holds a snapshot for
        Assert.Empty(s.Board(B, minMatches: 1).Rows);
    }

    [Fact]
    public void A_snapshot_with_no_confirmed_match_here_is_listed_with_its_name_and_total_but_zero_confirmed()
    {
        var ledger = Ledger();
        var s = Store(ledger);
        Assert.True(s.Submit(new LeaderboardSubmission { ServerId = Srv, GeneratedUnixMs = NowMs, Entries = { Solo(2, "BIG", 39, 88), Solo(3, "", 5, 5, hidden: true) } }).Ok);
        var rows = s.AggregatorRows(B);
        Assert.Equal(2, rows.Count);
        var big = rows.Single(r => r.Name == "BIG");
        Assert.Equal(0u, big.Confirmed.Matches);
        Assert.Equal(127u, big.Reported!.Matches);
        Assert.Equal(7u, big.Confirmed.TopSuitId);
        // the confirmed gate is not loosened: a card with no confirmed match shows no class, rate or match on a board
        Assert.Equal((0u, 0u, 0f), (big.Confirmed.ClassId, big.Confirmed.Grade, big.Confirmed.Rate));
        Assert.Empty(s.Board(B, minMatches: 1).Rows);
        var hidden = rows.Single(r => r.Hidden);
        Assert.Null(hidden.Name);
    }

    [Fact]
    public void A_card_with_a_snapshot_and_confirmed_matches_here_is_one_row_as_before()
    {
        var ledger = Ledger();
        var s = Store(ledger);
        s.Submit(new LeaderboardSubmission { ServerId = Srv, GeneratedUnixMs = NowMs, Entries = { Solo(4, "ACE", 30, 10) } });
        for (var i = 0; i < 6; i++) Claim(ledger, 4, "win");
        var row = Assert.Single(s.AggregatorRows(B));
        Assert.Equal("ACE", row.Name);
        Assert.Equal(6u, row.Confirmed.Matches);
        Assert.Equal(40u, row.Reported!.Matches);
    }

    [Fact]
    public void Without_the_confirmed_gate_nothing_changes()
    {
        var s = Store(null);
        s.Submit(new LeaderboardSubmission { ServerId = Srv, GeneratedUnixMs = NowMs, Entries = { Solo(5, "RAW", 20, 5) } });
        var row = Assert.Single(s.AggregatorRows(B));
        Assert.Equal(25u, row.Confirmed.Matches);
        Assert.Empty(Store(null).AggregatorRows(B));
    }

    [Fact]
    public void The_same_player_never_appears_twice_in_one_feed()
    {
        var ledger = Ledger();
        var s = Store(ledger);
        s.Submit(new LeaderboardSubmission { ServerId = Srv, GeneratedUnixMs = NowMs, Entries = { Solo(6, "TWICE", 10, 10) } });
        // confirmed under the card server id the snapshot came from AND under another id (a re-registered Client)
        for (var i = 0; i < 3; i++) Claim(ledger, 6, "win");
        ledger.NoteClaim(_room++, "home/2099000001", "win", new LeaderboardRowRef(2099, Key(6), B));
        Assert.Single(s.AggregatorRows(B));
    }

    [Fact]
    public void Two_accounts_of_one_card_and_no_snapshot_are_one_row_with_both_added_up()
    {
        var l = Ledger("two.json");
        for (var i = 0; i < 2; i++) l.NoteClaim(_room++, "home/2001000001", "win", new LeaderboardRowRef(2001, Key(7), B));
        for (var i = 0; i < 3; i++) l.NoteClaim(_room++, "home/2002000001", "loss", new LeaderboardRowRef(2002, Key(7), B));
        var row = Assert.Single(Store(l).AggregatorRows(B));
        Assert.Equal(BoardPid.Of(Key(7)), row.Pid);
        Assert.Equal((2u, 3u), (row.Confirmed.Wins, row.Confirmed.Losses));
    }

    [Fact]
    public void Other_boards_are_kept_apart()
    {
        var ledger = Ledger();
        var s = Store(ledger);
        for (var i = 0; i < 3; i++) Claim(ledger, 8, "win", LeaderboardBoards.Mix);
        Assert.Empty(s.AggregatorRows(LeaderboardBoards.ClassSolo));
        Assert.Single(s.AggregatorRows(LeaderboardBoards.Mix));
    }

    // ---- 2026-12-08 board names: the name belongs to the card, not to one board ----

    private static LeaderboardEntryIn MixOnly(int i, string name, uint w, uint l, bool hidden = false) => new()
    {
        Key = Key(i), Name = hidden ? "" : name, Hidden = hidden,
        Mix = new LeaderboardStats { Wins = w, Losses = l },
    };

    [Fact]
    public void A_snapshot_here_with_no_numbers_on_this_board_still_names_the_cards_confirmed_matches_here()
    {
        var ledger = Ledger();
        var s = Store(ledger);
        // the snapshot stored here only has class solo numbers; the card's Mix matches were confirmed here
        s.Submit(new LeaderboardSubmission { ServerId = Srv, GeneratedUnixMs = NowMs, Entries = { Solo(9, "TUM", 1, 0) } });
        for (var i = 0; i < 10; i++) Claim(ledger, 9, "win", LeaderboardBoards.Mix);
        for (var i = 0; i < 10; i++) Claim(ledger, 9, "loss", LeaderboardBoards.Mix);
        var row = Assert.Single(s.AggregatorRows(LeaderboardBoards.Mix));
        Assert.Equal("TUM", row.Name);
        Assert.False(row.Hidden);
        Assert.Equal((10u, 10u), (row.Confirmed.Wins, row.Confirmed.Losses));
        Assert.Null(row.Reported);   // no Mix total in the snapshot here: the master doesn't cap the sum with it
    }

    [Fact]
    public void A_snapshot_here_names_the_card_on_a_board_where_this_server_has_nothing_else_for_it()
    {
        var ledger = Ledger();
        var s = Store(ledger);
        s.Submit(new LeaderboardSubmission { ServerId = Srv, GeneratedUnixMs = NowMs, Entries = { Solo(10, "HOME", 30, 10), MixOnly(11, "", 2, 0, hidden: true) } });
        var mix = s.AggregatorRows(LeaderboardBoards.Mix);
        Assert.Equal(2, mix.Count);
        var home = mix.Single(r => r.Pid == BoardPid.Of(Key(10)));
        Assert.Equal("HOME", home.Name);
        Assert.Equal(0u, home.Confirmed.Matches);
        Assert.Null(home.Reported);
        var hidden = mix.Single(r => r.Pid == BoardPid.Of(Key(11)));
        Assert.True(hidden.Hidden);
        Assert.Null(hidden.Name);
    }

    [Fact]
    public void A_card_hidden_in_its_snapshot_is_not_named_by_its_confirmed_matches_on_another_board()
    {
        var ledger = Ledger();
        var s = Store(ledger);
        s.Submit(new LeaderboardSubmission { ServerId = Srv, GeneratedUnixMs = NowMs, Entries = { Solo(12, "", 3, 3, hidden: true) } });
        for (var i = 0; i < 6; i++) Claim(ledger, 12, "win", LeaderboardBoards.Mix);
        var row = Assert.Single(s.AggregatorRows(LeaderboardBoards.Mix));
        Assert.True(row.Hidden);
        Assert.Null(row.Name);
        Assert.Equal(6u, row.Confirmed.Wins);
    }
}
