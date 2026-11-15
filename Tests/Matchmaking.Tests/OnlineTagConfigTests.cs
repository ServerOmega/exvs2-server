using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

public class OnlineTagConfigTests
{
    [Fact]
    public void DefaultTagStatusIsOneSoTheInGameListIsNotFilteredEmpty()
    {
        // Live 2026-11-15: TagStatus 0 produced LoadCard tag_teams=1 but an empty,
        // unselectable オンラインタッグ panel on both cabinets. partner-invites.md Step A
        // said to try 1 next; that is now the default and stays configurable.
        Assert.Equal(1u, new OnlineTagConfigurations().TagStatus);
        Assert.True(new OnlineTagConfigurations().SendTagTeams);
    }
}
