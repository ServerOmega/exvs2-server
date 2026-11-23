using Microsoft.Extensions.Configuration;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using Xunit;

namespace Server.Tests;

// [exvs2-lobbies 2026-11-23] ConnectionFilter.PingTiebreak* keys: defaults, binding, operator validation.
public class PingTiebreakConfigTests
{
    [Fact]
    public void DefaultsAreOn20Ms30S()
    {
        var o = new ConnectionFilterConfigurations();
        Assert.True(o.PingTiebreak);
        Assert.Equal(20, o.PingTiebreakBucketMs);
        Assert.Equal(30, o.PingTiebreakMaxWaitSeconds);
        var v = new OperatorConnFilterSettings();
        Assert.Equal((true, 20.0, 30.0), (v.PingTiebreak, v.PingTiebreakBucketMs, v.PingTiebreakMaxWaitSeconds));
    }

    [Fact]
    public void ServerJsonBindsTheKeys()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionFilter:PingTiebreak"] = "false",
            ["ConnectionFilter:PingTiebreakBucketMs"] = "40",
            ["ConnectionFilter:PingTiebreakMaxWaitSeconds"] = "0",
        }).Build();
        var c = new CardServerConfig();
        ConfigurationBinder.Bind(cfg, c);
        Assert.False(c.ConnectionFilter.PingTiebreak);
        Assert.Equal(40, c.ConnectionFilter.PingTiebreakBucketMs);
        Assert.Equal(0, c.ConnectionFilter.PingTiebreakMaxWaitSeconds);
    }

    [Theory]
    [InlineData(20, 30, true)]
    [InlineData(1, 0, true)]
    [InlineData(0, 30, false)]
    [InlineData(501, 30, false)]
    [InlineData(20, -1, false)]
    [InlineData(20, 3601, false)]
    public void OperatorValidation(double bucket, double maxWait, bool ok) =>
        Assert.Equal(ok, OperatorSettingsService.ConnFilterProblem(new OperatorConnFilterSettings
        {
            PingTiebreakBucketMs = bucket, PingTiebreakMaxWaitSeconds = maxWait,
        }) is null);
}
