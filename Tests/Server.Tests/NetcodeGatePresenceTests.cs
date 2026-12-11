using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

// [2026-12-06 netcode active] POST /tag/presence stores exeKey / exeOk / netActive beside netcodeProfile and answers with
// netcodeCheck { state, reason, message }. The config key RequireNetcodeActive defaults to off.
public class NetcodeGatePresenceTests
{
    private const string Key = "aabbccddeeff00112233445566778899aabbccddeeff00112233445566778899";

    private static PresenceController Ctl(PlayerPresenceStore store, Matchmaker? mm = null) =>
        new(store, null, mm) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    private static JsonElement Json(IActionResult r) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static JsonElement Reply(IActionResult r) => Json(r).GetProperty("netcodeCheck");

    [Fact]
    public void TheBodyFieldsAreReadByName()
    {
        // the exact JSON a Client sends (camelCase), read through the web defaults ASP.NET uses
        var body = "{\"pilotId\":7,\"netcodeProfile\":\"n1-aaf61b1ad1ca268f\",\"exeKey\":\"" + Key + "\",\"exeOk\":true,\"netActive\":false}";
        var r = JsonSerializer.Deserialize<PresenceReport>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(Key, r.ExeKey); Assert.True(r.ExeOk); Assert.False(r.NetActive);
        var none = JsonSerializer.Deserialize<PresenceReport>("{\"pilotId\":7,\"exeKey\":null,\"exeOk\":true,\"netActive\":null}", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Null(none.NetActive); Assert.Null(none.ExeKey);
    }

    [Fact]
    public void PresenceStoresThemBesideTheFingerprint()
    {
        var store = new PlayerPresenceStore();
        Ctl(store).Post(new PresenceReport { PilotId = 7, NetcodeProfile = "n1-aaf61b1ad1ca268f", ExeKey = Key, ExeOk = true, NetActive = true });
        Assert.Equal("n1-aaf61b1ad1ca268f", store.LastNetcodeOf(7));
        Assert.Equal(new NetcodeStatus(Key, true, true), store.LastNetStatusOf(7));
    }

    [Fact]
    public void GoodAndNotReportedAnswerOk()
    {
        var store = new PlayerPresenceStore();
        var good = Reply(Ctl(store).Post(new PresenceReport { PilotId = 7, ExeKey = Key, ExeOk = true, NetActive = true }));
        Assert.Equal("ok", good.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, good.GetProperty("reason").ValueKind);
        var older = Reply(Ctl(store).Post(new PresenceReport { PilotId = 8 }));
        Assert.Equal("ok", older.GetProperty("state").GetString());
    }

    [Theory]
    [InlineData(false, true, "exe_not_original")]
    [InlineData(true, false, "netcode_off")]
    public void AReportedFalseAnswersRefusedWithAReasonCodeAndOneLine(bool exe, bool net, string code)
    {
        var j = Reply(Ctl(new PlayerPresenceStore()).Post(new PresenceReport { PilotId = 7, ExeKey = Key, ExeOk = exe, NetActive = net }));
        Assert.Equal("refused", j.GetProperty("state").GetString());
        Assert.Equal(code, j.GetProperty("reason").GetString());
        var msg = j.GetProperty("message").GetString()!;
        Assert.NotEmpty(msg);
        Assert.DoesNotContain("\n", msg);
    }

    // [2026-12-10 file checks] hookOk / readerOk: a reported false is refused like a modified exe; older Clients that omit them are fine
    [Theory]
    [InlineData(false, true, "hook_not_approved")]
    [InlineData(true, false, "reader_not_supported")]
    public void AReportedFalseFileCheckAnswersRefusedWithItsOwnCode(bool hook, bool reader, string code)
    {
        var store = new PlayerPresenceStore();
        var j = Reply(Ctl(store).Post(new PresenceReport { PilotId = 7, ExeKey = Key, ExeOk = true, NetActive = true, HookOk = hook, ReaderOk = reader }));
        Assert.Equal("refused", j.GetProperty("state").GetString());
        Assert.Equal(code, j.GetProperty("reason").GetString());
        Assert.NotEmpty(j.GetProperty("message").GetString()!);
        Assert.Equal(new NetcodeStatus(Key, true, true, hook, reader), store.LastNetStatusOf(7));
    }

    [Fact]
    public void FileChecksAreReadByNameAndAnOlderClientStillAnswersOk()
    {
        var r = JsonSerializer.Deserialize<PresenceReport>("{\"pilotId\":7,\"hookOk\":false,\"readerOk\":true}", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.False(r.HookOk); Assert.True(r.ReaderOk);
        var store = new PlayerPresenceStore();
        Assert.Equal("ok", Reply(Ctl(store).Post(new PresenceReport { PilotId = 8, ExeKey = Key, ExeOk = true, NetActive = true })).GetProperty("state").GetString());
    }

    [Fact]
    public void RequireFileChecksIsOffByDefaultAndMakesAnOmittedValueRefused()
    {
        Assert.False(new CardServerConfig().NetcodeCheck.RequireFileChecks);
        Assert.True(JsonSerializer.Deserialize<CardServerConfig>("{\"NetcodeCheck\":{\"RequireFileChecks\":true}}")!.NetcodeCheck.RequireFileChecks);
        var mm = new Matchmaker { RequireFileChecks = true };
        var older = Reply(Ctl(new PlayerPresenceStore(), mm).Post(new PresenceReport { PilotId = 7, ExeKey = Key, ExeOk = true, NetActive = true }));
        Assert.Equal("not_reported", older.GetProperty("reason").GetString());
        var newer = Reply(Ctl(new PlayerPresenceStore(), mm).Post(new PresenceReport { PilotId = 7, ExeKey = Key, ExeOk = true, NetActive = true, HookOk = true, ReaderOk = true }));
        Assert.Equal("ok", newer.GetProperty("state").GetString());
    }

    [Fact]
    public void StrictRefusesNotReportedAndTheReplyHasNoIds()
    {
        var mm = new Matchmaker { RequireNetcodeActive = true };
        var store = new PlayerPresenceStore();
        var reply = Json(Ctl(store, mm).Post(new PresenceReport { PilotId = 4321 }));
        var j = reply.GetProperty("netcodeCheck");
        Assert.Equal("refused", j.GetProperty("state").GetString());
        Assert.Equal("not_reported", j.GetProperty("reason").GetString());
        Assert.DoesNotContain("4321", reply.GetRawText());
        Assert.Equal("ok", Reply(Ctl(store, mm).Post(new PresenceReport { PilotId = 4321, ExeKey = Key, ExeOk = true, NetActive = true })).GetProperty("state").GetString());
    }

    [Fact]
    public void TheReplyAlsoCarriesItWithTheConnectionFilterOn()
    {
        var store = new PlayerPresenceStore();
        var svc = new ConnectionFilterService(store, new ConnectionFilterConfigurations { Enabled = true });
        var j = Json(new PresenceController(store, svc) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } }
            .Post(new PresenceReport { PilotId = 4, ExeOk = false }));
        Assert.Equal("refused", j.GetProperty("netcodeCheck").GetProperty("state").GetString());
        Assert.True(j.TryGetProperty("connFilter", out _));
    }

    [Fact]
    public void TheConfigKeyIsOffByDefaultAndReadsFromJson()
    {
        Assert.False(new CardServerConfig().NetcodeCheck.RequireNetcodeActive);
        var c = JsonSerializer.Deserialize<CardServerConfig>("{\"NetcodeCheck\":{\"RequireNetcodeActive\":true}}")!;
        Assert.True(c.NetcodeCheck.RequireNetcodeActive);
        Assert.False(JsonSerializer.Deserialize<CardServerConfig>("{}")!.NetcodeCheck.RequireNetcodeActive);
    }
}
