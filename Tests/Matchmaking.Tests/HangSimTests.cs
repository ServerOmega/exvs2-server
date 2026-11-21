using nue.protocol.exvs;
using ServerInfinite.Lobbies;
using Xunit;

namespace Matchmaking.Tests;

// results-hang simulation drafts (analysis/results-hang-sim.md section 5): PostMatchWatchdog + LogMask. No server, no DB.
public class HangSimTests
{
    private static Request Q(MethodType t) => new() { Type = t, RequestId = "r1", PcbSerial = "P", LocId = "L", Token = "" };

    [Fact]
    public void WatchdogOffByDefaultAndClamped()
    {
        Assert.False(PostMatchWatchdog.Applies(0, MethodType.MthdSaveVsmOnResult));
        Assert.Equal(0, PostMatchWatchdog.Clamp(-5));
        Assert.Equal(500, PostMatchWatchdog.Clamp(1));
        Assert.Equal(9000, PostMatchWatchdog.Clamp(60000));   // always below the game's 10 s HTTP timeout
        Assert.True(PostMatchWatchdog.Applies(8000, MethodType.MthdSaveVsmOnResult));
        Assert.False(PostMatchWatchdog.Applies(8000, MethodType.MthdLoadCard));   // never on loads / card reads
        Assert.False(PostMatchWatchdog.Applies(8000, MethodType.MthdPreLoadCard));
    }

    [Theory]
    [InlineData(MethodType.MthdSaveVsmResult)]
    [InlineData(MethodType.MthdSaveVsmOnResult)]
    [InlineData(MethodType.MthdSaveVscResult)]
    [InlineData(MethodType.MthdSaveVstResult)]
    [InlineData(MethodType.MthdSaveStageResult)]
    [InlineData(MethodType.MthdSaveBattleLog)]
    [InlineData(MethodType.MthdSaveBattleLogOn)]
    [InlineData(MethodType.MthdSaveUserPlayResearchData)]
    [InlineData(MethodType.MthdSaveResultCapture)]
    public void TimeoutReplyIsSuccessWithTypedBodyAndRoundTrips(MethodType t)
    {
        var r = PostMatchWatchdog.TimeoutReply(Q(t));
        Assert.Equal(Error.Success, r.Error);
        Assert.Equal(t, r.Type);
        Assert.Equal("r1", r.RequestId);
        using var ms = new MemoryStream();
        ProtoBuf.Serializer.Serialize(ms, r);
        ms.Position = 0;
        var back = ProtoBuf.Serializer.Deserialize<Response>(ms);
        Assert.Equal(Error.Success, back.Error);
        if (t == MethodType.MthdSaveResultCapture) Assert.Empty(back.save_result_capture.Urls);   // no upload URL
    }

    [Fact]
    public async Task FastHandlerIsReturnedAsIs()
    {
        var q = Q(MethodType.MthdSaveVsmOnResult);
        var (r, late) = await PostMatchWatchdog.RunAsync(q, 2000,
            () => Task.FromResult(new Response { Type = q.Type, RequestId = q.RequestId, Error = Error.ErrServer, ErrorMsg = "x" }));
        Assert.False(late);
        Assert.Equal("x", r.ErrorMsg);
    }

    [Fact]
    public async Task SlowBlockingHandlerGetsEarlySuccessAndStillFinishes()
    {
        var q = Q(MethodType.MthdSaveVsmOnResult);
        var finished = new TaskCompletionSource<bool>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (r, late) = await PostMatchWatchdog.RunAsync(q, 500, () =>
        {
            Thread.Sleep(1500);   // upstream handlers block synchronously (SQLite busy wait)
            return Task.FromResult(new Response { Type = q.Type, Error = Error.Success });
        }, t => finished.TrySetResult(t.IsCompletedSuccessfully));
        Assert.True(late);
        Assert.Equal(Error.Success, r.Error);
        Assert.NotNull(r.save_vsm_on_result);
        Assert.InRange(sw.ElapsedMilliseconds, 400, 1400);
        Assert.True(await finished.Task.WaitAsync(TimeSpan.FromSeconds(5)));   // background save completed
    }

    [Fact]
    public void LogMaskHidesCardValuesOnly()
    {
        const string dump = "Request is (Stringified)   : $id = 1\n  Type            : 100\n  PcbSerial       : TAGPCB0001\n" +
                            "  Token           : \n  pre_load_card   : $id = 2\n    IsCard          : True\n" +
                            "    AccessCode      : FAKE2586900000001\n    ChipId          : FAKECHIP58690001\n" +
                            "    SessionId       : abcdef0123456789\n  load_card       : (null)\n";
        var m = LogMask.Mask(dump);
        Assert.DoesNotContain("FAKE2586900000001", m);
        Assert.DoesNotContain("FAKECHIP58690001", m);
        Assert.DoesNotContain("abcdef0123456789", m);
        Assert.Contains("AccessCode      : <masked:17>", m);
        Assert.Contains("PcbSerial       : TAGPCB0001", m);   // non-secret fields unchanged
        Assert.Contains("load_card       : (null)", m);
        Assert.Contains("Token           : \n", m);
        Assert.Equal("Card not exist for ChipId = <masked:16>, Now creating...",
            LogMask.Mask("Card not exist for ChipId = FAKECHIP58690001, Now creating..."));
        Assert.Equal(m, LogMask.Mask(m));   // idempotent
    }
}
