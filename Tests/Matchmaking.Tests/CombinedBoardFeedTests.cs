using System.Text.Json;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>exvs2-lobbies 2026-12-06: the rows a matchmaker gives a master for the combined board.</summary>
public class CombinedBoardFeedTests
{
    private DateTime _now = new(2026, 12, 6, 9, 0, 0, DateTimeKind.Utc);
    private long NowMs => new DateTimeOffset(_now).ToUnixTimeMilliseconds();
    private static string Key(int i) => i.ToString("x").PadLeft(32, '0');

    private LeaderboardStore Store() => new() { UtcNow = () => _now, MinMatches = 5 };

    private static LeaderboardEntryIn Solo(int i, string name, uint w, uint l, bool hidden = false) => new()
    {
        Key = Key(i), Name = hidden ? "" : name, Hidden = hidden,
        ClassSolo = new LeaderboardStats { Wins = w, Losses = l, ClassId = 2, Grade = 4, Rate = 1500 },
    };

    [Fact]
    public void The_id_is_stable_one_way_and_never_the_key()
    {
        var a = BoardPid.Of(Key(1));
        Assert.Equal(a, BoardPid.Of(Key(1)));
        Assert.NotEqual(a, BoardPid.Of(Key(2)));
        Assert.True(BoardPid.IsValid(a));
        Assert.Equal(27, a.Length);
        Assert.DoesNotContain(Key(1), a);
        Assert.False(BoardPid.IsValid(Key(1)));
        Assert.False(BoardPid.IsValid("p1-" + new string('Z', 24)));
        Assert.False(BoardPid.IsValid(null));
    }

    [Fact]
    public void Rows_include_cards_below_the_public_minimum_and_never_the_key_or_the_card_server()
    {
        var s = Store();
        Assert.True(s.Submit(new LeaderboardSubmission { ServerId = 7, GeneratedUnixMs = NowMs, Entries = { Solo(1, "BIG", 40, 10), Solo(2, "NEW", 2, 1), Solo(3, "", 9, 1, hidden: true) } }).Ok);
        var rows = s.AggregatorRows("class-solo");
        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "BIG" }, s.Board("class-solo", minMatches: 5).Rows.Where(r => r.Name == "BIG").Select(r => r.Name));
        Assert.Contains(rows, r => r.Name == "NEW");
        var hidden = rows.Single(r => r.Hidden);
        Assert.Null(hidden.Name);
        var big = rows.Single(r => r.Name == "BIG");
        Assert.Equal(BoardPid.Of(Key(1)), big.Pid);
        Assert.Equal(50u, big.Confirmed.Matches);
        Assert.Equal(50u, big.Reported.Matches);
        var json = JsonSerializer.Serialize(rows);
        Assert.DoesNotContain(Key(1), json);
        Assert.DoesNotContain(Key(2), json);
    }

    [Fact]
    public void A_board_with_nothing_on_it_is_empty()
    {
        var s = Store();
        Assert.Empty(s.AggregatorRows("mix"));
        Assert.Empty(s.AggregatorRows("class-team"));
    }

    [Fact]
    public void With_the_confirmed_gate_on_confirmed_is_what_the_board_shows_and_reported_is_the_card_total()
    {
        var s = Store();
        s.Gate = new CappedGate(10);
        s.Submit(new LeaderboardSubmission { ServerId = 7, GeneratedUnixMs = NowMs, Entries = { Solo(1, "BIG", 40, 10) } });
        var row = Assert.Single(s.AggregatorRows("class-solo"));
        Assert.Equal(10u, row.Confirmed.Matches);
        Assert.Equal(50u, row.Reported.Matches);
    }

    sealed class CappedGate(uint matches) : ILeaderboardGate
    {
        public bool Active => true;
        public LeaderboardStats? Publish(uint serverId, string key, string board, LeaderboardStats raw) =>
            new() { Wins = Math.Min(raw.Wins, matches), Losses = 0, ClassId = raw.ClassId, Grade = raw.Grade, Rate = raw.Rate, TopSuitId = raw.TopSuitId };
    }
}
