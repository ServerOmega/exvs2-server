using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-16 player list level] A list row with no presence level shows the level from the profile summary the profile viewer reads.
public class PlayerListProfileLevelTests
{
    private const string KeyA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string KeyB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string KeyC = "cccccccccccccccccccccccccccccccc";

    [Fact]
    public void Row_WithoutPresenceLevel_ShowsTheProfileSummaryLevel()
    {
        var profiles = new PlayerProfileStore();
        var store = new PlayerPresenceStore { ProfileLevelOf = profiles.LevelOf };
        // an older Client (before pre.13): no presence level, but a profile summary with the level
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Old", ClassId = 1 }, 1);
        profiles.Apply(1000001, false, true, new ProfileSummaryIn { Key = KeyA, Level = 243 }, 1);
        // a Client that sends level 0 (card's "Show player level" off): the profile still carries the level
        store.Upsert(new PresenceReport { PilotId = 1000002, Name = "Zero", ClassId = 1, Level = 0 }, 1);
        profiles.Apply(1000002, false, true, new ProfileSummaryIn { Key = KeyB, Level = 59 }, 1);
        // a reported level wins over the profile
        store.Upsert(new PresenceReport { PilotId = 1000003, Name = "Shown", ClassId = 1, Level = 25 }, 1);
        profiles.Apply(1000003, false, true, new ProfileSummaryIn { Key = KeyC, Level = 99 }, 1);
        // no profile: still blank
        store.Upsert(new PresenceReport { PilotId = 1000004, Name = "None", ClassId = 1 }, 1);

        var mm = new Matchmaker();
        var idle = store.Build(mm.GetStatusCounts(1), Array.Empty<LiveCabinet>(), 1, 90, 200, "test", 5, DateTime.UtcNow);
        Assert.Equal(243u, idle.Players.Single(p => p.Name == "Old").Level);
        Assert.Equal(59u, idle.Players.Single(p => p.Name == "Zero").Level);
        Assert.Equal(25u, idle.Players.Single(p => p.Name == "Shown").Level);
        Assert.Equal(0u, idle.Players.Single(p => p.Name == "None").Level);

        // the same for a player in a match (live cabinet row)
        var live = new[] { new LiveCabinet(1000001, "in_match", "custom", 0) };
        var inMatch = store.Build(mm.GetStatusCounts(1), live, 1, 90, 200, "test", 5, DateTime.UtcNow);
        Assert.Equal(243u, inMatch.Players.Single(p => p.Name == "Old").Level);
    }

    [Fact]
    public void WithoutProfileLookup_RowsAreUnchanged()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Old", ClassId = 1 }, 1);
        var mm = new Matchmaker();
        Assert.Equal(0u, store.Build(mm.GetStatusCounts(1), Array.Empty<LiveCabinet>(), 1, 90, 200, "test", 5, DateTime.UtcNow).Players.Single().Level);
    }
}
