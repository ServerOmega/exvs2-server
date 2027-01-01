using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Server.Tests;

// The matchmaker never reads the hook's second-send setting (MicroDupSendMs). A Client that reports
// that setting as 0, or that adds extra presence fields for it, is treated like any other cab:
// netcodeCheck stays ok when the existing checks pass, and a reported false still refuses.
public class MicroDupSendPresenceTests
{
    private const string Key = "aabbccddeeff00112233445566778899aabbccddeeff00112233445566778899";
    private const string Profile = "n1-aaf61b1ad1ca268f";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static PresenceController Ctl(PlayerPresenceStore store, Matchmaker? mm = null) =>
        new(store, null, mm) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    private static JsonElement Json(IActionResult r) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(r).Value, Web);

    [Fact]
    public void ExtraSecondSendFieldsAreIgnoredAndTheCardStaysOk()
    {
        var body = "{\"pilotId\":7,\"netcodeProfile\":\"" + Profile + "\",\"exeKey\":\"" + Key +
                   "\",\"exeOk\":true,\"netActive\":true,\"hookOk\":true,\"readerOk\":true," +
                   "\"microDupSendMs\":0,\"MicroDupSendMs\":0,\"microDupOnLossMs\":0}";
        var report = JsonSerializer.Deserialize<PresenceReport>(body, Web)!;
        Assert.Equal(Profile, report.NetcodeProfile);
        Assert.True(report.NetActive);
        Assert.True(report.ExeOk);

        var store = new PlayerPresenceStore();
        var reply = Json(Ctl(store).Post(report));
        Assert.Equal("ok", reply.GetProperty("netcodeCheck").GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, reply.GetProperty("netcodeCheck").GetProperty("reason").ValueKind);
        Assert.Equal(Profile, store.LastNetcodeOf(7));
        Assert.Equal(new NetcodeStatus(Key, true, true, true, true), store.LastNetStatusOf(7));
    }

    [Fact]
    public void TurningSecondSendOffDoesNotChangeTheReportedFingerprint()
    {
        var store = new PlayerPresenceStore();
        Ctl(store).Post(new PresenceReport
        {
            PilotId = 7, NetcodeProfile = Profile, ExeKey = Key, ExeOk = true, NetActive = true, HookOk = true, ReaderOk = true,
        });
        Assert.Equal(Profile, store.LastNetcodeOf(7));
        var again = JsonSerializer.Deserialize<PresenceReport>(
            "{\"pilotId\":7,\"netcodeProfile\":\"" + Profile + "\",\"exeOk\":true,\"netActive\":true,\"microDupSendMs\":0}", Web)!;
        Ctl(store).Post(again);
        Assert.Equal(Profile, store.LastNetcodeOf(7));
    }

    [Theory]
    [InlineData(false, true, true, true, "exe_not_original")]
    [InlineData(true, false, true, true, "netcode_off")]
    [InlineData(true, true, false, true, "hook_not_approved")]
    [InlineData(true, true, true, false, "reader_not_supported")]
    public void OtherReportedFailuresStillRefuseWhenSecondSendIsOff(bool exe, bool net, bool hook, bool reader, string code)
    {
        var body = "{\"pilotId\":7,\"exeKey\":\"" + Key + "\",\"exeOk\":" + (exe ? "true" : "false") +
                   ",\"netActive\":" + (net ? "true" : "false") +
                   ",\"hookOk\":" + (hook ? "true" : "false") +
                   ",\"readerOk\":" + (reader ? "true" : "false") +
                   ",\"microDupSendMs\":0}";
        var report = JsonSerializer.Deserialize<PresenceReport>(body, Web)!;
        var j = Json(Ctl(new PlayerPresenceStore()).Post(report)).GetProperty("netcodeCheck");
        Assert.Equal("refused", j.GetProperty("state").GetString());
        Assert.Equal(code, j.GetProperty("reason").GetString());
    }

    [Fact]
    public void StrictModeStillRequiresTheExistingChecksWhenSecondSendIsOff()
    {
        var mm = new Matchmaker { RequireNetcodeActive = true, RequireFileChecks = true };
        var missing = JsonSerializer.Deserialize<PresenceReport>("{\"pilotId\":7,\"microDupSendMs\":0}", Web)!;
        var refused = Json(Ctl(new PlayerPresenceStore(), mm).Post(missing)).GetProperty("netcodeCheck");
        Assert.Equal("refused", refused.GetProperty("state").GetString());
        Assert.Equal("not_reported", refused.GetProperty("reason").GetString());

        var good = JsonSerializer.Deserialize<PresenceReport>(
            "{\"pilotId\":8,\"exeKey\":\"" + Key + "\",\"exeOk\":true,\"netActive\":true,\"hookOk\":true,\"readerOk\":true,\"microDupSendMs\":0}", Web)!;
        Assert.Equal("ok", Json(Ctl(new PlayerPresenceStore(), mm).Post(good)).GetProperty("netcodeCheck").GetProperty("state").GetString());
    }
}
