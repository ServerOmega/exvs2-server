using Microsoft.Extensions.Configuration;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using Xunit;

namespace Server.Tests;

public class QualityFallbackConfigTests
{
    [Fact]
    public void DefaultsAreOnAndShort()
    {
        var o = new ConnectionFilterConfigurations();
        Assert.True(o.QualityFallback);
        Assert.Equal(30, o.QualityFallbackSeconds);
        var v = new OperatorConnFilterSettings();
        Assert.True(v.QualityFallback);
        Assert.Equal(30, v.QualityFallbackSeconds);
    }

    [Fact]
    public void ServerJsonBindsTheKeys()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionFilter:QualityFallback"] = "false",
            ["ConnectionFilter:QualityFallbackSeconds"] = "20",
        }).Build();
        var c = new CardServerConfig();
        ConfigurationBinder.Bind(cfg, c);
        Assert.False(c.ConnectionFilter.QualityFallback);
        Assert.Equal(20, c.ConnectionFilter.QualityFallbackSeconds);
    }

    [Theory]
    [InlineData(30, true)]
    [InlineData(0, true)]
    [InlineData(120, true)]
    [InlineData(-1, false)]
    [InlineData(121, false)]
    public void OperatorValidation(double seconds, bool ok) =>
        Assert.Equal(ok, OperatorSettingsService.ConnFilterProblem(new OperatorConnFilterSettings
        {
            PingTiebreakBucketMs = 20, PingTiebreakMaxWaitSeconds = 30,
            PingAwareStartMs = 80, PingAwareRelaxMsPerSecond = 4, PingAwareMaxWaitSeconds = 45,
            QualityFallbackSeconds = seconds,
        }) is null);
}
