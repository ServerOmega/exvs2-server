using Microsoft.Extensions.Configuration;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using Xunit;

namespace Server.Tests;

// [exvs2-lobbies 2026-11-29] ConnectionFilter.PingAware* keys: defaults off, binding, operator validation.
public class PingAwareConfigTests
{
    [Fact]
    public void DefaultsAreOffAndMild()
    {
        var o = new ConnectionFilterConfigurations();
        Assert.False(o.PingAwarePairing);
        Assert.Equal(80, o.PingAwareStartMs);
        Assert.Equal(4, o.PingAwareRelaxMsPerSecond);
        Assert.Equal(0, o.PingAwareMaxMs);
        Assert.Equal(45, o.PingAwareMaxWaitSeconds);
        Assert.Equal(1800, o.PingAwarePeerTtlSeconds);
        var v = new OperatorConnFilterSettings();
        Assert.False(v.PingAwarePairing);
        Assert.Equal((80.0, 4.0, 0.0, 45.0), (v.PingAwareStartMs, v.PingAwareRelaxMsPerSecond, v.PingAwareMaxMs, v.PingAwareMaxWaitSeconds));
    }

    [Fact]
    public void ServerJsonBindsTheKeys()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionFilter:PingAwarePairing"] = "true",
            ["ConnectionFilter:PingAwareStartMs"] = "100",
            ["ConnectionFilter:PingAwareRelaxMsPerSecond"] = "5",
            ["ConnectionFilter:PingAwareMaxMs"] = "240",
            ["ConnectionFilter:PingAwareMaxWaitSeconds"] = "60",
            ["ConnectionFilter:PingAwarePeerTtlSeconds"] = "600",
        }).Build();
        var c = new CardServerConfig();
        ConfigurationBinder.Bind(cfg, c);
        Assert.True(c.ConnectionFilter.PingAwarePairing);
        Assert.Equal(100, c.ConnectionFilter.PingAwareStartMs);
        Assert.Equal(5, c.ConnectionFilter.PingAwareRelaxMsPerSecond);
        Assert.Equal(240, c.ConnectionFilter.PingAwareMaxMs);
        Assert.Equal(60, c.ConnectionFilter.PingAwareMaxWaitSeconds);
        Assert.Equal(600, c.ConnectionFilter.PingAwarePeerTtlSeconds);
    }

    [Theory]
    [InlineData(80, 4, 0, 45, true)]
    [InlineData(1, 0, 0, 0, true)]
    [InlineData(0, 4, 0, 45, false)]
    [InlineData(1001, 4, 0, 45, false)]
    [InlineData(80, -1, 0, 45, false)]
    [InlineData(80, 101, 0, 45, false)]
    [InlineData(80, 4, -1, 45, false)]
    [InlineData(80, 4, 2001, 45, false)]
    [InlineData(80, 4, 0, -1, false)]
    [InlineData(80, 4, 0, 3601, false)]
    public void OperatorValidation(double start, double relax, double maxMs, double maxWait, bool ok) =>
        Assert.Equal(ok, OperatorSettingsService.ConnFilterProblem(new OperatorConnFilterSettings
        {
            PingTiebreakBucketMs = 20, PingTiebreakMaxWaitSeconds = 30,
            PingAwareStartMs = start, PingAwareRelaxMsPerSecond = relax, PingAwareMaxMs = maxMs, PingAwareMaxWaitSeconds = maxWait,
        }) is null);
}
