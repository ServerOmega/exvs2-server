using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ServerInfinite.Controllers;
using ServerInfinite.Controllers.UI;
using ServerInfinite.Matchmaking;
using ServerInfinite.Middlewares;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using Xunit;

namespace Server.Tests;

// [2026-11-22 tag keys] SecurityGuardMiddleware + /tag/keys + TagKeyScopeFilter + operator API + CLI (docs/TAG-KEYS.md)
public class TagKeysTests : IDisposable
{
    private const string Shared = "unit-test-shared-secret-not-real-123";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tagkeys-srv-" + Guid.NewGuid().ToString("N"));
    private readonly TagKeyStore _store;

    public TagKeysTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new TagKeyStore(Path.Combine(_dir, "tag_keys.json"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static CardServerConfig Cfg(string access, string secret = Shared, int perHour = 10, int burst = 3)
    {
        var c = new CardServerConfig();
        c.Security.AccessMode = "PublicMatchmaker";
        c.OnlineTag.TagAccess = access;
        c.OnlineTag.TagSecret = secret;
        c.OnlineTag.RegisterPerHour = perHour;
        c.OnlineTag.RegisterBurst = burst;
        return c;
    }

    private sealed record Hit(int Status, bool Reached, TagCaller? Caller, string? KeyHeader);

    private async Task<Hit> Send(CardServerConfig cfg, string path, string? header = null, string method = "GET", string ip = "198.51.100.20")
    {
        var reached = false;
        TagCaller? caller = null;
        var mw = new SecurityGuardMiddleware(ctx =>
        {
            reached = true;
            caller = ctx.Items[TagCaller.ItemKey] as TagCaller;
            return Task.CompletedTask;
        }, Options.Create(cfg), NullLogger<SecurityGuardMiddleware>.Instance, _store);
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = path;
        ctx.Request.Method = method;
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        if (header is not null) ctx.Request.Headers["X-Tag-Secret"] = header;
        await mw.InvokeAsync(ctx);
        return new Hit(ctx.Response.StatusCode, reached, caller, ctx.Response.Headers["X-Tag-Key"].FirstOrDefault());
    }

    // ---- middleware ----

    [Fact]
    public async Task RotatedSharedSecretIsAcceptedWithoutRebuildingMiddleware()
    {
        var cfg = Cfg("open", secret: "old-shared-secret-value-123456");
        var reached = 0;
        var mw = new SecurityGuardMiddleware(_ => { reached++; return Task.CompletedTask; }, Options.Create(cfg),
            NullLogger<SecurityGuardMiddleware>.Instance, _store);

        async Task<(int Status, bool Reached)> Hit(string? secret)
        {
            var before = reached;
            var ctx = new DefaultHttpContext();
            ctx.Request.Path = "/tag/friends/1";
            ctx.Request.Method = "GET";
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.20");
            if (secret is not null) ctx.Request.Headers["X-Tag-Secret"] = secret;
            await mw.InvokeAsync(ctx);
            return (ctx.Response.StatusCode, reached > before);
        }

        var oldOk = await Hit("old-shared-secret-value-123456");
        Assert.True(oldOk.Reached);
        Assert.Equal(200, oldOk.Status);

        cfg.OnlineTag.TagSecret = "new-shared-secret-value-654321";
        var oldAfter = await Hit("old-shared-secret-value-123456");
        Assert.False(oldAfter.Reached);
        Assert.Equal(401, oldAfter.Status);

        var neu = await Hit("new-shared-secret-value-654321");
        Assert.True(neu.Reached);
        Assert.Equal(200, neu.Status);
    }

    [Fact]
    public async Task SharedSecretKeepsWorkingInEveryMode()
    {
        foreach (var mode in new[] { "legacy-only", "open", "invite" })
        {
            var h = await Send(Cfg(mode), "/tag/friends/1", Shared);
            Assert.True(h.Reached, mode);
            Assert.NotNull(h.Caller);
            Assert.Null(h.Caller!.Key);
            Assert.False((await Send(Cfg(mode), "/tag/friends/1", "wrong")).Reached);
        }
    }

    [Fact]
    public async Task OwnKeyIsAcceptedOnTag_UnknownAndRevokedAreRefusedWithAReason()
    {
        var r = _store.Register(TagAccessMode.Open, 0, "Shop", null);
        var ok = await Send(Cfg("open"), "/tag/presence", r.Key, "POST");
        Assert.True(ok.Reached);
        Assert.Equal(r.Record!.Id, ok.Caller!.Key!.Id);
        Assert.True(ok.Caller.Restricted);

        var bogus = await Send(Cfg("open"), "/tag/presence", "tk1.abcdef012345.nope", "POST");
        Assert.Equal(401, bogus.Status);
        Assert.Equal("unknown", bogus.KeyHeader);

        _store.Revoke(r.Record.Id);
        var rev = await Send(Cfg("open"), "/tag/presence", r.Key, "POST");
        Assert.Equal(401, rev.Status);
        Assert.Equal("revoked", rev.KeyHeader);

        var none = await Send(Cfg("open"), "/tag/presence", null, "POST");
        Assert.Equal(401, none.Status);
        Assert.Equal("missing", none.KeyHeader);
    }

    [Fact]
    public async Task KeysDoNotWorkInLegacyOnlyMode()
    {
        var r = _store.Register(TagAccessMode.Open, 0, "Shop", null);
        var h = await Send(Cfg("legacy-only"), "/tag/presence", r.Key, "POST");
        Assert.Equal(401, h.Status);
        Assert.Null(h.KeyHeader);   // legacy-only says nothing about keys
    }

    [Fact]
    public async Task KeysWorkWithoutASharedSecretConfigured_AndLanWithoutSecretStillWorks()
    {
        var r = _store.Register(TagAccessMode.Open, 0, "Shop", null);
        Assert.True((await Send(Cfg("open", secret: ""), "/tag/presence", r.Key, "POST")).Reached);
        Assert.True((await Send(Cfg("open", secret: ""), "/tag/presence", null, "POST", ip: "192.168.1.5")).Reached);
        Assert.False((await Send(Cfg("open", secret: ""), "/tag/presence", null, "POST")).Reached);
    }

    [Fact]
    public async Task RegistrationNeedsNoSecretAndIsRateLimitedPerIp()
    {
        var cfg = Cfg("open", perHour: 1, burst: 2);
        var mwHits = new List<int>();
        for (int i = 0; i < 3; i++)
            mwHits.Add((await Send(cfg, "/tag/keys/register", null, "POST")).Status);
        // middleware instances are per Send here, so a fresh limiter each time: check one shared instance instead
        var reached = 0;
        var mw = new SecurityGuardMiddleware(_ => { reached++; return Task.CompletedTask; }, Options.Create(cfg),
            NullLogger<SecurityGuardMiddleware>.Instance, _store);
        int last = 0;
        for (int i = 0; i < 3; i++)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Path = "/tag/keys/register";
            ctx.Request.Method = "POST";
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.20");
            await mw.InvokeAsync(ctx);
            last = ctx.Response.StatusCode;
        }
        Assert.Equal(2, reached);
        Assert.Equal(429, last);
        // another IP is not affected; GET info isn't counted as a registration
        var other = new DefaultHttpContext();
        other.Request.Path = "/tag/keys/register"; other.Request.Method = "POST";
        other.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.9");
        await mw.InvokeAsync(other);
        Assert.Equal(3, reached);
        for (int i = 0; i < 5; i++)
        {
            var g = new DefaultHttpContext();
            g.Request.Path = "/tag/keys/info"; g.Request.Method = "GET";
            g.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.20");
            await mw.InvokeAsync(g);
        }
        Assert.Equal(8, reached);
        Assert.All(mwHits, s => Assert.Equal(200, s));
    }

    // ---- registration endpoint ----

    private TagKeysController Ctl(CardServerConfig cfg, string? header = null, string ip = "198.51.100.20")
    {
        var c = new TagKeysController(_store, Options.Create(cfg), NullLogger<TagKeysController>.Instance);
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        if (header is not null) ctx.Request.Headers["X-Tag-Secret"] = header;
        c.ControllerContext = new ControllerContext { HttpContext = ctx };
        return c;
    }

    private static (int Status, JsonElement Body) Res(IActionResult r)
    {
        var o = Assert.IsAssignableFrom<ObjectResult>(r);
        return (o.StatusCode ?? 200, JsonSerializer.SerializeToElement(o.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public void InfoTellsTheMode()
    {
        Assert.Equal("open", Res(Ctl(Cfg("open")).Info()).Body.GetProperty("mode").GetString());
        Assert.Equal("invite", Res(Ctl(Cfg("invite")).Info()).Body.GetProperty("mode").GetString());
        Assert.Equal("legacy-only", Res(Ctl(Cfg("")).Info()).Body.GetProperty("mode").GetString());
    }

    [Fact]
    public void RegisterOpen_InviteRequired_InviteOk_Closed()
    {
        var (s, b) = Res(Ctl(Cfg("open")).Register(new TagKeysController.RegisterBody { Label = "Shop" }));
        Assert.Equal(200, s);
        Assert.StartsWith("tk1.", b.GetProperty("key").GetString());

        (s, b) = Res(Ctl(Cfg("invite")).Register(new TagKeysController.RegisterBody { Label = "Shop" }));
        Assert.Equal(403, s);
        Assert.Equal("invite-required", b.GetProperty("error").GetString());

        var (_, code) = _store.CreateInvite();
        (s, b) = Res(Ctl(Cfg("invite")).Register(new TagKeysController.RegisterBody { Label = "Shop", Invite = code }));
        Assert.Equal(200, s);

        (s, b) = Res(Ctl(Cfg("legacy-only")).Register(new TagKeysController.RegisterBody { Label = "Shop" }));
        Assert.Equal(403, s);
        Assert.Equal("registration-closed", b.GetProperty("error").GetString());
    }

    [Fact]
    public void RegisterWithTheSharedSecretGivesATrustedKeyWithoutInvite()
    {
        var (s, b) = Res(Ctl(Cfg("invite"), Shared).Register(new TagKeysController.RegisterBody { Label = "Own shop", ServerId = 12 }));
        Assert.Equal(200, s);
        Assert.True(_store.Keys().Single().Trusted);
        Assert.Equal(12, b.GetProperty("serverId").GetInt32());
    }

    [Fact]
    public void CheckSaysValidRevokedUnknownOrShared_WithoutEchoingTheKey()
    {
        var r = _store.Register(TagAccessMode.Open, 0, "Shop", null);
        string State(string? h, string mode = "open")
        {
            var (_, b) = Res(Ctl(Cfg(mode), h).Check());
            Assert.DoesNotContain(r.Key!, b.GetRawText());
            return b.GetProperty("state").GetString()!;
        }
        Assert.Equal("valid", State(r.Key));
        Assert.Equal("shared", State(Shared));
        Assert.Equal("unknown", State("tk1.000000000000.nope"));
        Assert.Equal("unknown", State(null));
        Assert.Equal("unknown", State(r.Key, "legacy-only"));
        _store.Revoke(r.Record!.Id);
        Assert.Equal("revoked", State(r.Key));
    }

    // ---- pilot scope filter ----

    private static ActionExecutingContext Exec(TagCaller? caller, Dictionary<string, object?> args)
    {
        var http = new DefaultHttpContext();
        if (caller is not null) http.Items[TagCaller.ItemKey] = caller;
        var ac = new ActionContext(http, new RouteData(), new ActionDescriptor());
        return new ActionExecutingContext(ac, new List<IFilterMetadata>(), args!, controller: new object());
    }

    private sealed class FriendBody { public uint FromPilotId { get; set; } public uint ToPilotId { get; set; } }

    [Fact]
    public void FilterStopsAKeyActingForAnotherCardServersPlayer()
    {
        var filter = new TagKeyScopeFilter(_store);
        var a = _store.Register(TagAccessMode.Open, 0, "A", null).Record!;
        var b = _store.Register(TagAccessMode.Open, 0, "B", null).Record!;
        var e1 = Exec(new TagCaller(a), new() { ["body"] = new FriendBody { FromPilotId = 500, ToPilotId = 600 } });
        filter.OnActionExecuting(e1);
        Assert.Null(e1.Result);
        // B may send a request TO 500 (a target), but not act AS 500
        var e2 = Exec(new TagCaller(b), new() { ["body"] = new FriendBody { FromPilotId = 600, ToPilotId = 500 } });
        filter.OnActionExecuting(e2);
        Assert.Null(e2.Result);
        var e3 = Exec(new TagCaller(b), new() { ["pilotId"] = 500u });
        filter.OnActionExecuting(e3);
        var refused = Assert.IsType<ObjectResult>(e3.Result);
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("pilot-claimed", e3.HttpContext.Response.Headers["X-Tag-Key"].ToString());   // not "secret rejected"
    }

    /// <summary>[2026-11-23 fed-lab ADV-P (e)] A key for server id 9 must not squat server 7's pilots (never used yet) and
    /// so lock card server 7 out of its own player; its own block and unprefixed ids still work.</summary>
    [Fact]
    public void FilterStopsAKeySquattingAnotherServerIdsPilotBlock()
    {
        var filter = new TagKeyScopeFilter(_store);
        var nine = _store.Register(TagAccessMode.Open, 9, "nine", null).Record!;
        var seven = _store.Register(TagAccessMode.Open, 7, "seven", null).Record!;
        var squat = Exec(new TagCaller(nine), new() { ["pilotId"] = 7_000_033u });
        filter.OnActionExecuting(squat);
        var refused = Assert.IsType<ObjectResult>(squat.Result);
        Assert.Equal(403, refused.StatusCode);
        var own = Exec(new TagCaller(seven), new() { ["pilotId"] = 7_000_033u });
        filter.OnActionExecuting(own);
        Assert.Null(own.Result);   // still free for its real card server
        var nineOwn = Exec(new TagCaller(nine), new() { ["pilotId"] = 9_000_001u });
        filter.OnActionExecuting(nineOwn);
        Assert.Null(nineOwn.Result);
        var unprefixed = Exec(new TagCaller(nine), new() { ["pilotId"] = 4_242u });
        filter.OnActionExecuting(unprefixed);
        Assert.Null(unprefixed.Result);
    }

    [Fact]
    public void FilterLetsSharedSecretAndTrustedKeysThrough_AndSharedSecretPilotsAreProtected()
    {
        var filter = new TagKeyScopeFilter(_store);
        var legacy = Exec(new TagCaller(null), new() { ["pilotId"] = 777u });
        filter.OnActionExecuting(legacy);
        Assert.Null(legacy.Result);

        var trusted = _store.Register(TagAccessMode.Open, 0, "T", null, presentedLegacy: true).Record!;
        var t = Exec(new TagCaller(trusted), new() { ["pilotId"] = 777u });
        filter.OnActionExecuting(t);
        Assert.Null(t.Result);

        var stranger = _store.Register(TagAccessMode.Open, 0, "S", null).Record!;
        var s = Exec(new TagCaller(stranger), new() { ["pilotId"] = 777u });
        filter.OnActionExecuting(s);
        Assert.NotNull(s.Result);

        // not a /tag call: untouched
        var plain = Exec(null, new() { ["pilotId"] = 777u });
        filter.OnActionExecuting(plain);
        Assert.Null(plain.Result);
    }

    // ---- [2026-11-23 fed-release] the shared secret vs card servers with their own key ----

    private TagKeyScopeFilter SharedFilter(bool oldRule = false)
    {
        var cfg = new CardServerConfig();
        cfg.OnlineTag.SharedSecretActsForKeyedCardServers = oldRule;
        return new TagKeyScopeFilter(_store, Options.Create(cfg));
    }

    private static int? Status(ActionExecutingContext e) => (e.Result as ObjectResult)?.StatusCode;

    [Fact]
    public void SharedSecret_CannotActForAKeyedCardServersPilots_ButKeepsWorkingForEveryoneElse()
    {
        var filter = SharedFilter();
        _store.Register(TagAccessMode.Open, 7, "seven", null);
        var keyed = Exec(new TagCaller(null), new() { ["pilotId"] = 7_000_001u });
        filter.OnActionExecuting(keyed);
        Assert.Equal(403, Status(keyed));
        Assert.Equal("pilot-claimed", keyed.HttpContext.Response.Headers["X-Tag-Key"].ToString());   // card servers drop it, no retry storm
        // a shared-secret card server's own (unkeyed) server id and unprefixed pilots: exactly as before
        foreach (var p in new[] { 8_000_001u, 4_242u })
        {
            var e = Exec(new TagCaller(null), new() { ["pilotId"] = p });
            filter.OnActionExecuting(e);
            Assert.Null(e.Result);
        }
        // the old rule, for an operator who needs it
        var old = Exec(new TagCaller(null), new() { ["pilotId"] = 7_000_001u });
        SharedFilter(oldRule: true).OnActionExecuting(old);
        Assert.Null(old.Result);
    }

    [Fact]
    public void SharedSecret_CannotActForAPrefixedPilotALiveKeyIsUsing()
    {
        var filter = SharedFilter();
        var zero = _store.Register(TagAccessMode.Open, 0, "server-0 key", null).Record!;
        var k = Exec(new TagCaller(zero), new() { ["pilotId"] = 5_000_009u });   // server 5 has no key: first use
        filter.OnActionExecuting(k);
        Assert.Null(k.Result);
        var shared = Exec(new TagCaller(null), new() { ["pilotId"] = 5_000_009u });
        filter.OnActionExecuting(shared);
        Assert.Equal(403, Status(shared));
        _store.Revoke(zero.Id);
        var after = Exec(new TagCaller(null), new() { ["pilotId"] = 5_000_009u });
        filter.OnActionExecuting(after);
        Assert.Null(after.Result);   // a revoked key holds nothing
    }

    [Fact]
    public void ACardServerThatMovesFromTheSharedSecretToItsOwnKey_KeepsItsPlayers()
    {
        // lab PF: the shared secret marked server 7's pilot "legacy"; when server 7 then registered its own key it was
        // locked out of its own player for 30 days
        var filter = SharedFilter();
        var before = Exec(new TagCaller(null), new() { ["pilotId"] = 7_000_005u });
        filter.OnActionExecuting(before);
        Assert.Null(before.Result);
        var seven = _store.Register(TagAccessMode.Open, 7, "seven", null, presentedLegacy: false).Record;
        Assert.NotNull(seven);   // (server id 7 was only seen on pilot calls, not as a snapshot server id)
        var own = Exec(new TagCaller(seven), new() { ["pilotId"] = 7_000_005u });
        filter.OnActionExecuting(own);
        Assert.Null(own.Result);
        // a different (server 0) key still can't take a legacy pilot, and an unprefixed legacy pilot stays legacy
        var other = _store.Register(TagAccessMode.Open, 0, "other", null).Record!;
        var legacy0 = Exec(new TagCaller(null), new() { ["pilotId"] = 4_243u });
        filter.OnActionExecuting(legacy0);
        var steal = Exec(new TagCaller(other), new() { ["pilotId"] = 4_243u });
        filter.OnActionExecuting(steal);
        Assert.Equal(403, Status(steal));
        // and the shared secret can no longer take the keyed server's pilot back
        var back = Exec(new TagCaller(null), new() { ["pilotId"] = 7_000_005u });
        filter.OnActionExecuting(back);
        Assert.Equal(403, Status(back));
    }

    // ---- leaderboard snapshot server id ----

    private async Task<int> Submit(TagCaller caller, uint serverId)
    {
        var cfg = new CardServerConfig();
        cfg.Leaderboard.Enabled = true;
        cfg.Leaderboard.AcceptSubmissions = true;
        var store = new LeaderboardStore();
        var c = new LeaderboardTagController(store, Options.Create(cfg));
        var http = new DefaultHttpContext();
        http.Items[TagCaller.ItemKey] = caller;
        http.RequestServices = new ServiceCollection().AddSingleton(_store).BuildServiceProvider();
        var json = JsonSerializer.Serialize(new { version = 1, serverId, generatedUnixMs = 1, full = true, entries = Array.Empty<object>() });
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        http.Request.ContentLength = json.Length;
        c.ControllerContext = new ControllerContext { HttpContext = http };
        var r = await c.Submit(CancellationToken.None);
        return (r as ObjectResult)?.StatusCode ?? (r as StatusCodeResult)?.StatusCode ?? 200;
    }

    [Fact]
    public async Task SharedSecretSnapshot_ForAServerIdWithItsOwnKey_IsRefused()
    {
        // [2026-11-23 fed-release] a full snapshot replaces that server's rows: the shared secret can't do it for a keyed id
        _store.Register(TagAccessMode.Open, 31, "A", null);
        Assert.Equal(403, await Submit(new TagCaller(null), 31));
        Assert.NotEqual(403, await Submit(new TagCaller(null), 32));
    }

    [Fact]
    public async Task LeaderboardSnapshotMustBeForTheKeysOwnServerId()
    {
        var k = _store.Register(TagAccessMode.Open, 21, "A", null).Record!;
        // [result-fixes] a registered key may omit or mistype serverId; the matchmaker stamps the key's id (never another server's)
        Assert.NotEqual(403, await Submit(new TagCaller(k), 22));
        Assert.NotEqual(403, await Submit(new TagCaller(k), 21));
        // [2026-11-24 leaderboard-fix] a key without a server id (exvs2-client) is no longer refused outright: its
        // cards go under their pilot ids' prefixes (see ClientKeySnapshot_* below)
        var noId = _store.Register(TagAccessMode.Open, 0, "B", null).Record!;
        Assert.Equal(200, await Submit(new TagCaller(noId), 0));
        Assert.NotEqual(403, await Submit(new TagCaller(null), 30));
        // a shared-secret server id can't be taken by open registration afterwards
        Assert.Equal(TagRegisterStatus.ServerIdTaken, _store.Register(TagAccessMode.Open, 30, "squat", null).Status);
    }

    private async Task<(int Status, LeaderboardSubmitResult? Body, LeaderboardStore Store)> SubmitEntries(TagCaller caller, LeaderboardStore? store,
        long generated, params object[] entries)
    {
        var cfg = new CardServerConfig();
        cfg.Leaderboard.Enabled = true;
        cfg.Leaderboard.AcceptSubmissions = true;
        store ??= new LeaderboardStore { MinMatches = 1, MinSubmitInterval = TimeSpan.Zero };
        var c = new LeaderboardTagController(store, Options.Create(cfg));
        var http = new DefaultHttpContext();
        http.Items[TagCaller.ItemKey] = caller;
        http.RequestServices = new ServiceCollection().AddSingleton(_store).BuildServiceProvider();
        var json = JsonSerializer.Serialize(new { version = 1, serverId = 0, generatedUnixMs = generated, full = true, entries });
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        http.Request.ContentLength = json.Length;
        c.ControllerContext = new ControllerContext { HttpContext = http };
        var r = await c.Submit(CancellationToken.None);
        var o = r as ObjectResult;
        return (o?.StatusCode ?? 200, o?.Value as LeaderboardSubmitResult, store);
    }

    private static object Entry(string key, uint pilot, string name, uint wins, uint losses) =>
        new { key, pilotId = pilot, name, hidden = false, classSolo = new { wins, losses, classId = 1, grade = 0, rate = 1500f, topSuitId = 0 } };

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    [Fact]
    public async Task ClientKeySnapshot_IsStoredUnderEachPilotsPrefix()
    {
        // live LA 2026-11-24: every snapshot from the Client's own key (server id 0) got 403 server-id-mismatch, so the
        // community boards stayed empty while the confirm ledger had 20 published results for the same cards
        var client = _store.Register(TagAccessMode.Open, 0, "EXVS2 Client", null).Record!;
        var (status, body, store) = await SubmitEntries(new TagCaller(client), null, NowMs(),
            Entry(new string('a', 32), 2_133_680_843u, "server", 9, 0),
            Entry(new string('b', 32), 2_131_559_272u, "Amuro", 3, 6));
        Assert.Equal(200, status);
        Assert.Equal(2, body!.Accepted);
        var raw = store.RawRows();
        Assert.Contains(raw, r => r.ServerId == 2133 && r.Key == new string('a', 32) && r.Board == LeaderboardBoards.ClassSolo);
        Assert.Contains(raw, r => r.ServerId == 2131 && r.Key == new string('b', 32));
        // the same (server, key) a result claim resolves to by pilot id, so the confirm gate counts these rows
        Assert.Equal((2133u, new string('a', 32)), store.RowOfPilot(2_133_680_843u));
        var page = store.Board(LeaderboardBoards.ClassSolo);
        Assert.Equal(2, page.Rows.Count);
    }

    [Fact]
    public async Task ClientKeySnapshot_NeverRemovesOtherRowsUnderTheSamePrefix()
    {
        var a = _store.Register(TagAccessMode.Open, 0, "Client A", null).Record!;
        var b = _store.Register(TagAccessMode.Open, 0, "Client B", null).Record!;
        var (_, _, store) = await SubmitEntries(new TagCaller(a), null, NowMs() - 5000, Entry(new string('a', 32), 2_131_000_001u, "A", 5, 0));
        var (status, _, _) = await SubmitEntries(new TagCaller(b), store, NowMs(), Entry(new string('b', 32), 2_131_000_002u, "B", 5, 0));
        Assert.Equal(200, status);
        Assert.Equal(2, store.Count);   // B's snapshot (no A card in it) did not wipe A's row with the same prefix
    }

    [Fact]
    public async Task ClientKeySnapshot_SkipsUnprefixedPilotsAndKeyedServersAndOthersPilots()
    {
        _store.Register(TagAccessMode.Open, 2145, "real card server", null);
        var holder = _store.Register(TagAccessMode.Open, 0, "holder", null).Record!;
        Assert.Equal(TagPilotCheck.Allowed, _store.CheckPilot(holder.Id, 2_140_000_007u));
        var client = _store.Register(TagAccessMode.Open, 0, "EXVS2 Client", null).Record!;
        var caller = new TagCaller(client);
        Assert.True(caller.Restricted);
        var (status, body, store) = await SubmitEntries(caller, null, NowMs(),
            Entry(new string('c', 32), 4_243u, "unprefixed", 5, 0),
            Entry(new string('d', 32), 2_145_000_001u, "keyed server's pilot", 5, 0),
            Entry(new string('e', 32), 2_140_000_007u, "another key's pilot", 5, 0),
            Entry(new string('f', 32), 2_141_000_001u, "mine", 5, 0));
        Assert.Equal(200, status);
        Assert.Equal(1, body!.Accepted);
        Assert.Equal(3, body.Rejected);
        Assert.Equal(1, store.Count);
    }

    // ---- operator API ----

    private TagKeysOperatorController Op(bool signedIn)
    {
        var cfg = Cfg("invite");
        cfg.WebSetup.OperatorPasswordHash = OperatorPassword.Hash("operator-pass", 20_000);
        var access = new OperatorAccess(Options.Create(cfg));
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        if (signedIn)
        {
            access.Login(IPAddress.Loopback, "operator-pass", out var session);
            http.Request.Headers[OperatorAccess.SessionHeader] = session;
        }
        var c = new TagKeysOperatorController(access, _store, Options.Create(cfg),
            NullLogger<TagKeysOperatorController>.Instance);
        c.ControllerContext = new ControllerContext { HttpContext = http };
        return c;
    }

    [Fact]
    public void OperatorApiIsOperatorOnlyAndNeverReturnsKeysOrHashes()
    {
        Assert.Equal(403, Res(Op(false).Get()).Status);
        Assert.Equal(403, Res(Op(false).CreateInvite(null)).Status);
        var r = _store.Register(TagAccessMode.Open, 0, "Shop", null);
        var (s, inv) = Res(Op(true).CreateInvite(new TagKeysOperatorController.InviteBody { Uses = 3, Days = 2, Note = "n" }));
        Assert.Equal(200, s);
        var code = inv.GetProperty("code").GetString()!;
        var (_, view) = Res(Op(true).Get());
        var text = view.GetRawText();
        Assert.DoesNotContain(r.Key!, text);
        Assert.DoesNotContain(code, text);
        Assert.DoesNotContain(TagKeyStore.Sha256Hex(r.Key!), text);
        Assert.DoesNotContain("hash", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("invite", view.GetProperty("mode").GetString());
        Assert.Equal(1, view.GetProperty("keys").GetArrayLength());
        Assert.Equal(3, view.GetProperty("invites")[0].GetProperty("maxUses").GetInt32());

        Assert.IsType<OkObjectResult>(Op(true).Revoke(r.Record!.Id));
        Assert.Null(_store.Validate(r.Key));
        Assert.IsType<OkObjectResult>(Op(true).Reset(r.Record.Id));
        Assert.IsType<NotFoundObjectResult>(Op(true).Reset(r.Record.Id));
        Assert.IsType<OkObjectResult>(Op(true).RevokeInvite(inv.GetProperty("id").GetString()!));
    }

    // ---- CLI ----

    private (int Code, string Out) Cli(params string[] args)
    {
        var w = new StringWriter();
        var cfg = Cfg("invite");
        cfg.OnlineTag.TagKeyStateFile = _store.Path!;
        var code = TagKeysCli.Run(args, w, () => cfg);
        return (code, w.ToString());
    }

    [Fact]
    public void CliListsRevokesAndMakesInvites_TheRunningStoreSeesIt()
    {
        var r = _store.Register(TagAccessMode.Open, 9, "Shop CLI", null);
        var (c, o) = Cli("list");
        Assert.Equal(0, c);
        Assert.Contains("Shop CLI", o);
        Assert.Contains(r.Record!.Id, o);
        Assert.DoesNotContain(r.Key!, o);

        (c, o) = Cli("invite", "create", "--uses", "2", "--days", "3", "--note", "Paris shop");
        Assert.Equal(0, c);
        Assert.Contains("INV-", o);
        (c, o) = Cli("invite", "list");
        Assert.Contains("Paris shop", o);
        Assert.DoesNotContain("INV-", o);   // the code is shown once only

        Assert.Equal(0, Cli("revoke", r.Record.Id).Code);
        Assert.Equal(1, Cli("revoke", "nope").Code);
        var fresh = new TagKeyStore(_store.Path);
        Assert.Null(fresh.Validate(r.Key));
        Assert.Equal(2, Cli("bogus").Code);
        Assert.Contains("TagAccess = invite", Cli("mode").Out);
        Assert.DoesNotContain(Shared, Cli("mode").Out);
    }
}
