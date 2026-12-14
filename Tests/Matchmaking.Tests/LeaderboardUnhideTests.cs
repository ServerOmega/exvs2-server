using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// [2026-12-14 unhide] An older Client blanks the name (and favorite suit) of a card whose owner turned off the in-game
/// "Show player level" setting before it sends the leaderboard snapshot. The matchmaker names such a row from the name it
/// already had, or from the name it saw for that pilot elsewhere (presence, friends list, its own cards).
/// </summary>
public class LeaderboardUnhideTests
{
    private DateTime _now = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
    private long NowMs => new DateTimeOffset(_now).ToUnixTimeMilliseconds();
    private const uint Server = 7;
    private static uint Pilot(uint local) => Server * (uint)PilotId.Block + local;
    private static string Key(int i) => i.ToString("x").PadLeft(32, '0');

    private LeaderboardStore Store(string? path = null) => new(path) { UtcNow = () => _now, MinMatches = 1, MinSubmitInterval = TimeSpan.Zero };

    /// <summary>What an older Client sends for a hidden card: hidden = true, no name, no suit.</summary>
    private static LeaderboardEntryIn Blanked(int i, uint local, uint w, uint l) =>
        new() { Key = Key(i), PilotId = Pilot(local), Name = "", Hidden = true, Mix = new LeaderboardStats { Wins = w, Losses = l } };

    private static LeaderboardEntryIn Named(int i, uint local, string name, uint w, uint l, uint suit = 0) =>
        new() { Key = Key(i), PilotId = Pilot(local), Name = name, Mix = new LeaderboardStats { Wins = w, Losses = l, TopSuitId = suit } };

    private LeaderboardSubmission Sub(params LeaderboardEntryIn[] e) => new() { ServerId = Server, GeneratedUnixMs = NowMs, Entries = e.ToList() };

    [Fact]
    public void A_row_blanked_by_an_older_Client_is_named_from_the_pilots_presence_name()
    {
        var s = Store();
        s.RememberPilot(Pilot(1), "HID", 265);
        Assert.True(s.Submit(Sub(Blanked(1, 1, 14, 2), Named(2, 2, "ANN", 3, 1))).Ok);
        var rows = s.Board("mix").Rows;
        var hid = rows.Single(r => r.Wins == 14);
        Assert.Equal("HID", hid.Name);
        Assert.False(hid.Hidden);
        Assert.Equal(265u, hid.TopSuitId);
    }

    [Fact]
    public void A_presence_name_seen_after_the_snapshot_names_the_row_too()
    {
        var s = Store();
        s.Submit(Sub(Blanked(1, 1, 5, 5)));
        Assert.True(s.Board("mix").Rows.Single().Hidden);
        s.RememberPilot(Pilot(1), "LATER");
        Assert.Equal("LATER", s.Board("mix").Rows.Single().Name);
        Assert.False(s.Board("mix").Rows.Single().Hidden);
    }

    [Fact]
    public void An_older_Client_snapshot_does_not_blank_a_name_the_row_already_had()
    {
        var s = Store();
        s.Submit(Sub(Named(1, 1, "KEPT", 5, 5, 12)));
        _now = _now.AddMinutes(1);
        s.Submit(Sub(Blanked(1, 1, 6, 5)));
        var r = s.Board("mix").Rows.Single();
        Assert.Equal("KEPT", r.Name);
        Assert.Equal(12u, r.TopSuitId);
        Assert.Equal(6u, r.Wins);
    }

    [Fact]
    public void A_pilot_nobody_ever_named_stays_without_a_name()
    {
        var s = Store();
        s.Submit(Sub(Blanked(1, 1, 5, 5)));
        var r = s.Board("mix").Rows.Single();
        Assert.Null(r.Name);
        Assert.True(r.Hidden);
    }

    [Fact]
    public void A_new_name_from_the_card_replaces_the_remembered_one()
    {
        var s = Store();
        s.RememberPilot(Pilot(1), "OLD");
        s.Submit(Sub(Named(1, 1, "NEW", 5, 5)));
        _now = _now.AddMinutes(1);
        s.Submit(Sub(Blanked(1, 1, 6, 5)));
        Assert.Equal("NEW", s.Board("mix").Rows.Single().Name);
    }

    [Fact]
    public void Remembered_names_survive_a_restart()
    {
        var path = Path.Combine(Path.GetTempPath(), "lb-unhide-" + Guid.NewGuid().ToString("N") + ".json");
        var s = Store(path);
        s.RememberPilot(Pilot(1), "SAVED", 99);
        s.Submit(Sub(Blanked(1, 1, 5, 5)));
        var again = Store(path);
        var r = again.Board("mix").Rows.Single();
        Assert.Equal("SAVED", r.Name);
        Assert.Equal(99u, r.TopSuitId);
    }

    [Fact]
    public void The_master_feed_rows_carry_the_recovered_name()
    {
        var s = Store();
        s.RememberPilot(Pilot(1), "FED");
        s.Submit(Sub(Blanked(1, 1, 5, 5)));
        Assert.Equal("FED", s.AggregatorRows("mix").Single().Name);
    }
}
