using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

// [2026-12-13] NetcodeCheck.MinClientVersion: the presence reply says "client_outdated" in netcodeCheck and asks the Client to update
// (updateNeeded), so the Client's own "please update" line with its Update button shows. Default off.
public class MinClientVersionPresenceTests
{
    private static PresenceController Ctl(PlayerPresenceStore store, Matchmaker? mm) =>
        new(store, null, mm) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    private static JsonElement Json(IActionResult r) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static Matchmaker Mm(string min) => new(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1) { MinClientVersion = min };

    private static PresenceReport Report(string? version) => new() { PilotId = 7, ClientVersion = version };

    [Fact]
    public void BelowMinimum_IsRefusedAndAsksForAnUpdate()
    {
        var store = new PlayerPresenceStore();
        var j = Json(Ctl(store, Mm("0.1.0-pre.12")).Post(Report("exvs2-client/0.1.0-pre.11")));
        var check = j.GetProperty("netcodeCheck");
        Assert.Equal("refused", check.GetProperty("state").GetString());
        Assert.Equal("client_outdated", check.GetProperty("reason").GetString());
        var msg = check.GetProperty("message").GetString()!;
        Assert.Contains("Update", msg);
        Assert.DoesNotContain("\n", msg);
        Assert.Equal("client_outdated", j.GetProperty("updateNeeded").GetProperty("reason").GetString());
        Assert.Equal(new NetcodeStatus(null, null, null, null, null, "exvs2-client/0.1.0-pre.11"), store.NetStatusOf(7, 0.5));
    }

    [Theory]
    [InlineData("exvs2-client/0.1.0-pre.12")]
    [InlineData("exvs2-client/0.1.0-pre.12+abc")]
    [InlineData("exvs2-client/0.1.0-pre.13")]
    [InlineData("server-infinite/0.7.0+34ff79a")]
    [InlineData(null)]
    public void AtOrAboveMinimum_OrNotJudged_IsOkAndAsksForNothing(string? version)
    {
        var j = Json(Ctl(new PlayerPresenceStore(), Mm("0.1.0-pre.12")).Post(Report(version)));
        Assert.Equal("ok", j.GetProperty("netcodeCheck").GetProperty("state").GetString());
        Assert.False(j.TryGetProperty("updateNeeded", out _));
    }

    [Fact]
    public void NoMinimum_OrNoMatchmaker_AnswersOkForEveryVersion()
    {
        foreach (var mm in new Matchmaker?[] { Mm(""), null })
        {
            var j = Json(Ctl(new PlayerPresenceStore(), mm).Post(Report("exvs2-client/0.0.1")));
            Assert.Equal("ok", j.GetProperty("netcodeCheck").GetProperty("state").GetString());
            Assert.False(j.TryGetProperty("updateNeeded", out _));
        }
    }

    [Fact]
    public void AnUnknownVersion_IsNotStoredAsOne()
    {
        var store = new PlayerPresenceStore();
        Ctl(store, Mm("0.1.0-pre.12")).Post(new PresenceReport { PilotId = 8 });
        Assert.Null(store.NetStatusOf(8, 0.5)?.ClientVersion);
    }

    [Fact]
    public void Config_DefaultsAreOff_AndTheKeysBindByName()
    {
        var d = new NetcodeCheckConfigurations();
        Assert.Equal("", d.MinClientVersion);
        Assert.False(d.RequireRemoteNetcode);
        var c = JsonSerializer.Deserialize<NetcodeCheckConfigurations>("{\"MinClientVersion\":\"0.1.0-pre.12\",\"RequireRemoteNetcode\":true}")!;
        Assert.Equal("0.1.0-pre.12", c.MinClientVersion);
        Assert.True(c.RequireRemoteNetcode);
        var all = JsonSerializer.Deserialize<CardServerConfig>("{\"NetcodeCheck\":{\"MinClientVersion\":\"0.1.0-pre.12\"}}")!;
        Assert.Equal("0.1.0-pre.12", all.NetcodeCheck.MinClientVersion);
    }
}
