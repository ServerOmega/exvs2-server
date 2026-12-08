using ServerInfinite.Matchmaking;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-12-08 board position] A card's place on the class boards by its board key: the number the board shows.</summary>
public class BoardPositionTests
{
    private static LeaderboardEntryIn E(string key, string name, uint soloClass, float soloRate, uint teamClass, float teamRate, uint w = 6, uint l = 0) => new()
    {
        Key = key,
        Name = name,
        ClassSolo = new LeaderboardStats { Wins = w, Losses = l, ClassId = soloClass, Rate = soloRate },
        ClassTeam = new LeaderboardStats { Wins = w, Losses = l, ClassId = teamClass, Rate = teamRate },
    };

    [Fact]
    public void PositionMatchesTheBoardOrder()
    {
        var store = new LeaderboardStore { MinMatches = 5, MaxRows = 2 };
        var a = "a".PadRight(32, '1');
        var b = "b".PadRight(32, '2');
        var c = "c".PadRight(32, '3');
        var low = "d".PadRight(32, '4');
        var r = store.Submit(new LeaderboardSubmission
        {
            ServerId = 7, GeneratedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Entries = new List<LeaderboardEntryIn>
            {
                E(a, "A", 4, 2100, 3, 1500),
                E(b, "B", 4, 2300, 4, 2200),
                E(c, "C", 4, 2000, 4, 2400),
                E(low, "D", 4, 2500, 4, 2500, w: 1),   // below the minimum: not ranked
            },
        });
        Assert.True(r.Ok);

        var board = store.Board(LeaderboardBoards.ClassSolo, limit: 100);
        var (solo, team) = store.PositionsOf(a);
        Assert.Equal(board.Rows.Single(x => x.Name == "A").Rank, solo.Rank);
        Assert.Equal(2, solo.Rank);
        Assert.Equal(3, solo.Ranked);
        Assert.Equal(4u, solo.ClassId);
        Assert.Equal(3, team.Rank);

        // past the page's row limit (MaxRows 2) the place is still found
        Assert.Equal(3, store.PositionsOf(c).Solo.Rank);
        Assert.Equal(1, store.PositionsOf(c).Team.Rank);

        var (ls, lt) = store.PositionsOf(low);
        Assert.Equal((0, 0), (ls.Rank, lt.Rank));
        Assert.Equal(0, store.PositionsOf("e".PadRight(32, '5')).Solo.Rank);
        Assert.Equal(0, store.PositionsOf("not-hex").Solo.Rank);
    }
}
