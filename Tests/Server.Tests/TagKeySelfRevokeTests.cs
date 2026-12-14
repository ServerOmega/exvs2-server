using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using ServerInfinite.Middlewares;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

// Self-service keys: GET /tag/keys/mine and POST /tag/keys/revoke (docs/TAG-KEYS.md, ONLINE_MATCHMAKING.md)
public class TagKeySelfRevokeTests : IDisposable
{
    private const string Shared = "unit-test-shared-secret-not-real-123";
    private const string HomeA = "198.51.100.20";
    private const string HomeB = "198.51.100.21";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tagkeys-self-" + Guid.NewGuid().ToString("N"));
    private readonly TagKeyStore _store;
    private DateTime _now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    public TagKeySelfRevokeTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new TagKeyStore(Path.Combine(_dir, "tag_keys.json")) { UtcNow = () => _now };
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class ListLog : ILogger<TagKeysController>
    {
        public readonly List<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }

    private static CardServerConfig Cfg(string access = "open", int perHour = 10, int burst = 3)
    {
        var c = new CardServerConfig();
        c.Security.AccessMode = "PublicMatchmaker";
        c.OnlineTag.TagAccess = access;
        c.OnlineTag.TagSecret = Shared;
        c.OnlineTag.RegisterPerHour = perHour;
        c.OnlineTag.RegisterBurst = burst;
        return c;
    }

    private TagKeysController Ctl(string ip, string? key = null, string access = "open", ILogger<TagKeysController>? log = null)
    {
        var c = new TagKeysController(_store, Options.Create(Cfg(access)), log ?? NullLogger<TagKeysController>.Instance);
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        if (key is not null) ctx.Request.Headers["X-Tag-Secret"] = key;
        c.ControllerContext = new ControllerContext { HttpContext = ctx };
        return c;
    }

    private static (int Status, JsonElement Body) Res(IActionResult r)
    {
        var o = Assert.IsAssignableFrom<ObjectResult>(r);
        return (o.StatusCode ?? 200, JsonSerializer.SerializeToElement(o.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private (string Key, string Id) Reg(string ip, string label = "EXVS2 Client", string? presented = null)
    {
        var (s, b) = Res(Ctl(ip, presented).Register(new TagKeysController.RegisterBody { Label = label }));
        Assert.Equal(200, s);
        return (b.GetProperty("key").GetString()!, b.GetProperty("keyId").GetString()!);
    }

    private static string[] Ids(JsonElement body) => body.GetProperty("keys").EnumerateArray().Select(k => k.GetProperty("id").GetString()!).ToArray();

    [Fact]
    public void ListShowsOnlyKeysFromTheCallersAddress_AndNeverSecretsOrAddresses()
    {
        var a1 = Reg(HomeA); var a2 = Reg(HomeA); var b1 = Reg(HomeB);
        var (s, body) = Res(Ctl(HomeA).Mine());
        Assert.Equal(200, s);
        Assert.Equal(new[] { a1.Id, a2.Id }.OrderBy(x => x), Ids(body).OrderBy(x => x));
        Assert.DoesNotContain(b1.Id, body.GetRawText());
        var raw = body.GetRawText();
        Assert.DoesNotContain(a1.Key, raw);
        Assert.DoesNotContain("198.51", raw);
        Assert.DoesNotContain("hash", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tk1.", raw);
        var first = body.GetProperty("keys").EnumerateArray().First();
        Assert.Equal("EXVS2 Client", first.GetProperty("name").GetString());
        Assert.False(first.GetProperty("current").GetBoolean());
        // another address sees none of them
        Assert.Empty(Ids(Res(Ctl("203.0.113.9").Mine()).Body));
    }

    [Fact]
    public void ACallerCannotRevokeAnotherAddressesKeys()
    {
        var a = Reg(HomeA); var b = Reg(HomeB);
        var (s, body) = Res(Ctl(HomeA).Revoke(new TagKeysController.RevokeBody { Ids = new() { b.Id, a.Id } }));
        Assert.Equal(200, s);
        Assert.Equal(1, body.GetProperty("revoked").GetInt32());
        Assert.Equal(1, body.GetProperty("notFound").GetInt32());
        Assert.Equal(TagKeyState.Valid, _store.StateOf(b.Key));
        Assert.Equal(TagKeyState.Unknown, _store.StateOf(a.Key));
        // someone holding no key and from a third address gets nothing
        var (_, none) = Res(Ctl("203.0.113.9").Revoke(new TagKeysController.RevokeBody { Ids = new() { b.Id } }));
        Assert.Equal(0, none.GetProperty("revoked").GetInt32());
        Assert.Equal(TagKeyState.Valid, _store.StateOf(b.Key));
    }

    [Fact]
    public void RevokingFreesRoom_SoRegisterSucceedsAgain_WithoutHoldingAKey()
    {
        _store.MaxKeysPerSource = 3;
        var ids = new[] { Reg(HomeA).Id, Reg(HomeA).Id, Reg(HomeA).Id };
        var (s, b) = Res(Ctl(HomeA).Register(new TagKeysController.RegisterBody { Label = "EXVS2 Client" }));
        Assert.Equal(429, s);
        Assert.Equal("source-full", b.GetProperty("error").GetString());

        var log = new ListLog();
        var (rs, rb) = Res(Ctl(HomeA, log: log).Revoke(new TagKeysController.RevokeBody { Ids = ids.Take(2).ToList() }));
        Assert.Equal(200, rs);
        Assert.Equal(2, rb.GetProperty("revoked").GetInt32());
        Assert.Equal(1, rb.GetProperty("remaining").GetInt32());
        Assert.Contains(log.Lines, l => l.Contains("TAG-KEY self-revoke n=2"));
        Assert.DoesNotContain(log.Lines, l => l.Contains("198.51.100.20"));

        Assert.Equal(200, Res(Ctl(HomeA).Register(new TagKeysController.RegisterBody { Label = "EXVS2 Client" })).Status);
    }

    [Fact]
    public void TheCurrentKeyIsMarked_NeverRevokedByItself_AndFollowsTheKeysOwnSourceWhenTheAddressChanged()
    {
        var old = Reg(HomeA); var cur = Reg(HomeA);
        // the Client now connects from another address but presents its key: it still manages its own source's keys
        var (_, list) = Res(Ctl(HomeB, cur.Key).Mine());
        Assert.Equal(new[] { old.Id, cur.Id }.OrderBy(x => x), Ids(list).OrderBy(x => x));
        var curRow = list.GetProperty("keys").EnumerateArray().Single(k => k.GetProperty("id").GetString() == cur.Id);
        Assert.True(curRow.GetProperty("current").GetBoolean());

        var (_, rb) = Res(Ctl(HomeB, cur.Key).Revoke(new TagKeysController.RevokeBody { Ids = new() { cur.Id, old.Id }, IncludeInUse = true }));
        Assert.Equal(1, rb.GetProperty("revoked").GetInt32());
        Assert.Equal(1, rb.GetProperty("skippedCurrent").GetInt32());
        Assert.Equal(TagKeyState.Valid, _store.StateOf(cur.Key));
        Assert.Equal(TagKeyState.Unknown, _store.StateOf(old.Key));

        // a key presented that is not valid grants nothing beyond the address
        var (_, bogus) = Res(Ctl("203.0.113.9", "tk1.000000000000.nope").Mine());
        Assert.Empty(Ids(bogus));
    }

    [Fact]
    public void KeysSeenJustNowAreSkippedUnlessThePlayerInsists()
    {
        var idle = Reg(HomeA); var busy = Reg(HomeA);
        _now = _now.AddMinutes(30);
        Assert.NotNull(_store.Validate(busy.Key));   // acts: last seen now
        var (_, list) = Res(Ctl(HomeA).Mine());
        Assert.True(list.GetProperty("keys").EnumerateArray().Single(k => k.GetProperty("id").GetString() == busy.Id).GetProperty("inUse").GetBoolean());
        Assert.False(list.GetProperty("keys").EnumerateArray().Single(k => k.GetProperty("id").GetString() == idle.Id).GetProperty("inUse").GetBoolean());

        var (_, r1) = Res(Ctl(HomeA).Revoke(new TagKeysController.RevokeBody { Ids = new() { idle.Id, busy.Id } }));
        Assert.Equal(1, r1.GetProperty("revoked").GetInt32());
        Assert.Equal(1, r1.GetProperty("skippedInUse").GetInt32());
        Assert.Equal(TagKeyState.Valid, _store.StateOf(busy.Key));

        var (_, r2) = Res(Ctl(HomeA).Revoke(new TagKeysController.RevokeBody { Ids = new() { busy.Id }, IncludeInUse = true }));
        Assert.Equal(1, r2.GetProperty("revoked").GetInt32());
        Assert.Equal(TagKeyState.Unknown, _store.StateOf(busy.Key));
    }

    [Fact]
    public void OperatorTrustedAndCardServerKeysAreNeverListedOrRemoved()
    {
        var plain = Reg(HomeA);
        var trusted = _store.Register(TagAccessMode.Open, 0, "Operator", null, presentedLegacy: true, source: "198.51.x.x", sourceKey: HomeA).Record!;
        var shop = _store.Register(TagAccessMode.Open, 7, "Card server", null, source: "198.51.x.x", sourceKey: HomeA).Record!;
        Assert.Equal(new[] { plain.Id }, Ids(Res(Ctl(HomeA).Mine()).Body));
        var (_, rb) = Res(Ctl(HomeA).Revoke(new TagKeysController.RevokeBody { Ids = new() { trusted.Id, shop.Id } }));
        Assert.Equal(0, rb.GetProperty("revoked").GetInt32());
        Assert.Equal(2, _store.Keys().Count(k => k.Id == trusted.Id || k.Id == shop.Id));
    }

    [Fact]
    public void RemovedKeyStopsWorking_AndItsPilotClaimsAreReleased()
    {
        var a = Reg(HomeA);
        Assert.Equal(TagPilotCheck.Allowed, _store.CheckPilot(a.Id, 4242));
        Res(Ctl(HomeA).Revoke(new TagKeysController.RevokeBody { Ids = new() { a.Id } }));
        Assert.Equal(0, _store.PilotClaimCount(a.Id));
        Assert.Null(_store.Validate(a.Key));
    }

    [Fact]
    public void BadRequestsAndClosedMatchmaker()
    {
        Assert.Equal(400, Res(Ctl(HomeA).Revoke(null)).Status);
        Assert.Equal(400, Res(Ctl(HomeA).Revoke(new TagKeysController.RevokeBody { Ids = new() })).Status);
        Assert.Equal(400, Res(Ctl(HomeA).Revoke(new TagKeysController.RevokeBody { Ids = Enumerable.Range(0, 101).Select(i => "x" + i).ToList() })).Status);
        Assert.Equal(403, Res(Ctl(HomeA, access: "legacy-only").Mine()).Status);
        Assert.Equal(403, Res(Ctl(HomeA, access: "legacy-only").Revoke(new TagKeysController.RevokeBody { Ids = new() { "a" } })).Status);
    }

    [Fact]
    public async Task ListAndRevokeDoNotCountAgainstTheRegisterBucket()
    {
        var cfg = Cfg(perHour: 1, burst: 1);
        var reached = 0;
        var mw = new SecurityGuardMiddleware(_ => { reached++; return Task.CompletedTask; }, Options.Create(cfg),
            NullLogger<SecurityGuardMiddleware>.Instance, _store);
        async Task<int> Hit(string path, string method)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Path = path; ctx.Request.Method = method;
            ctx.Connection.RemoteIpAddress = IPAddress.Parse(HomeA);
            await mw.InvokeAsync(ctx);
            return ctx.Response.StatusCode;
        }
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(200, await Hit("/tag/keys/mine", "GET"));
            Assert.Equal(200, await Hit("/tag/keys/revoke", "POST"));
        }
        Assert.Equal(200, await Hit("/tag/keys/register", "POST"));   // the one allowed registration is still there
        Assert.Equal(429, await Hit("/tag/keys/register", "POST"));
    }
}
