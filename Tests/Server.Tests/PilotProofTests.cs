using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ServerInfinite.Matchmaking;
using ServerInfinite.Middlewares;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-11-24 security audit H1/M3] Card proof on /tag, server-id-0 prefix rule, claim and key caps.</summary>
public class PilotProofTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pilotproof-" + Guid.NewGuid().ToString("N"));
    private readonly TagKeyStore _store;
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    public PilotProofTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new TagKeyStore(Path.Combine(_dir, "tag_keys.json"));
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static CardServerConfig Cfg(string proof = "bind", bool zeroIdRule = true)
    {
        var c = new CardServerConfig();
        c.OnlineTag.TagAccess = "open";
        c.OnlineTag.PilotProof = proof;
        c.OnlineTag.ZeroIdKeysStayOutOfServerPrefixes = zeroIdRule;
        return c;
    }

    private TagKeyScopeFilter Filter(string proof = "bind", bool zeroIdRule = true) =>
        new(_store, Options.Create(Cfg(proof, zeroIdRule)), new NonceCache()) { Now = () => T0 };

    private sealed class PresenceBody { public uint PilotId { get; set; } public string? Text { get; set; } }

    private static string Nonce() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', '-').Replace('/', '_');

    private static ActionExecutingContext Exec(TagCaller caller, uint pilot, ECDsa? card = null, string path = "/tag/presence", string method = "POST",
        byte[]? body = null, string? signedPath = null, long? ts = null, string? nonce = null, string? signedBodyHash = null, uint? signedPilot = null)
    {
        var http = new DefaultHttpContext();
        http.Items[TagCaller.ItemKey] = caller;
        http.Request.Method = method;
        http.Request.Path = path;
        body ??= Encoding.UTF8.GetBytes("{\"pilotId\":" + pilot + "}");
        var hash = PilotProof.BodyHash(body);
        http.Items[PilotProof.BodyHashItem] = hash;
        if (card is not null)
            http.Request.Headers[PilotProof.Header] = PilotProof.Make(card, signedPilot ?? pilot, method, signedPath ?? path, ts ?? T0.ToUnixTimeSeconds(), nonce ?? Nonce(), signedBodyHash ?? hash);
        var ac = new ActionContext(http, new RouteData(), new ActionDescriptor());
        return new ActionExecutingContext(ac, new List<IFilterMetadata>(), new Dictionary<string, object?> { ["body"] = new PresenceBody { PilotId = pilot } }!, controller: new object());
    }

    private static (int Status, string? Error) Run(TagKeyScopeFilter f, ActionExecutingContext e)
    {
        f.OnActionExecuting(e);
        if (e.Result is null) return (200, null);
        var o = Assert.IsType<ObjectResult>(e.Result);
        var err = o.Value?.GetType().GetProperty("error")?.GetValue(o.Value) as string;
        return (o.StatusCode ?? 0, err);
    }

    private TagCaller Key(string label, int serverId = 0) => new(_store.Register(TagAccessMode.Open, serverId, label, null).Record!);

    private const uint ClientPilot = 2_012_345_678;

    [Fact]
    public void FirstProofBindsThePilot_ThenOnlyThatCardActsForIt_ThroughAnyKey()
    {
        var f = Filter();
        var a = Key("A"); var b = Key("B");
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var thief = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        Assert.Equal((200, null), Run(f, Exec(a, ClientPilot, card)));
        Assert.NotNull(_store.BindingOf(ClientPilot));
        // no proof any more: refused, even through the key that bound it
        Assert.Equal((403, "pilot-proof-required"), Run(f, Exec(a, ClientPilot)));
        // another card: refused
        Assert.Equal((403, "pilot-proof-mismatch"), Run(f, Exec(b, ClientPilot, thief)));
        // the same card through another Client's key: allowed, and the claim follows the card
        Assert.Equal((200, null), Run(f, Exec(b, ClientPilot, card)));
        Assert.Equal(1, _store.PilotClaimCount(b.Key!.Id));
        Assert.Equal(0, _store.PilotClaimCount(a.Key!.Id));
    }

    [Fact]
    public void AProofCannotTakeAPilotAnOlderClientIsUsing()
    {
        var f = Filter();
        var old = Key("old"); var attacker = Key("attacker");
        Assert.Equal((200, null), Run(f, Exec(old, ClientPilot)));   // older Client: no proof, claims by first use
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal((403, "pilot-claimed"), Run(f, Exec(attacker, ClientPilot, card)));
        Assert.Null(_store.BindingOf(ClientPilot));
        Assert.Equal((200, null), Run(f, Exec(old, ClientPilot)));   // the older Client keeps working
    }

    [Fact]
    public void OlderClients_AreUnchangedInBindMode_AndRefusedOnlyInRequireMode()
    {
        var c = Key("C");
        Assert.Equal((200, null), Run(Filter("bind"), Exec(c, ClientPilot)));
        Assert.Equal((403, "pilot-proof-required"), Run(Filter("require"), Exec(c, ClientPilot + 1)));
        // the shared secret and trusted keys are not affected by require
        Assert.Equal((200, null), Run(Filter("require"), Exec(new TagCaller(null), 4242)));
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal((200, null), Run(Filter("require"), Exec(c, ClientPilot + 2, card)));
    }

    [Fact]
    public void OffMode_IgnoresProofsAndBindings()
    {
        var a = Key("A"); var b = Key("B");
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Run(Filter("bind"), Exec(a, ClientPilot, card));
        Assert.NotNull(_store.BindingOf(ClientPilot));
        var bad = Exec(a, ClientPilot); bad.HttpContext.Request.Headers[PilotProof.Header] = "garbage";
        Assert.Equal((200, null), Run(Filter("off"), bad));
        Assert.Equal((403, "pilot-claimed"), Run(Filter("off"), Exec(b, ClientPilot)));   // old first-use rule only
    }

    [Fact]
    public void BadProofs_AreRefused_NeverTreatedAsNoProof()
    {
        var a = Key("A");
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var f = Filter();
        Assert.Equal((403, "pilot-proof-invalid"), Run(f, Exec(a, ClientPilot, card, signedPath: "/tag/other")));
        Assert.Equal((403, "pilot-proof-invalid"), Run(f, Exec(a, ClientPilot, card, signedBodyHash: PilotProof.BodyHash(new byte[] { 1 }))));
        Assert.Equal((403, "pilot-proof-invalid"), Run(f, Exec(a, ClientPilot, card, ts: T0.ToUnixTimeSeconds() - 3600)));
        Assert.Equal((403, "pilot-proof-invalid"), Run(f, Exec(a, ClientPilot, card, method: "PUT", path: "/tag/presence") is var e && Tamper(e) ? e : e));
        var n = Nonce();
        Assert.Equal((200, null), Run(f, Exec(a, ClientPilot, card, nonce: n)));
        Assert.Equal((403, "pilot-proof-invalid"), Run(f, Exec(a, ClientPilot, card, nonce: n)));   // replay
        Assert.Equal((403, "pilot-proof-invalid"), Run(f, Exec(a, ClientPilot, card, ts: T0.ToUnixTimeSeconds(), nonce: "short")));
    }

    private static bool Tamper(ActionExecutingContext e) { e.HttpContext.Request.Method = "DELETE"; return true; }

    [Fact]
    public void AProofForAnotherPilot_DoesNotCountForThisOne()
    {
        var a = Key("A"); var b = Key("B");
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var f = Filter();
        Run(f, Exec(a, ClientPilot, card));
        // proof is for pilot X+5 but the request acts for the bound pilot: still "no proof" for it
        Assert.Equal((403, "pilot-proof-required"), Run(f, Exec(b, ClientPilot, card, signedPilot: ClientPilot + 5)));
    }

    [Fact]
    public void CardBindingsAreCapped()
    {
        _store.MaxPilotsPerCard = 2;
        var a = Key("A");
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var f = Filter();
        for (uint i = 0; i < 3; i++) Assert.Equal((200, null), Run(f, Exec(a, ClientPilot + i, card)));
        Assert.Equal(2, _store.BindingCount);
    }

    [Fact]
    public void ReleaseUnbindsToo()
    {
        var a = Key("A");
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Run(Filter(), Exec(a, ClientPilot, card));
        Assert.True(_store.ReleasePilot(ClientPilot));
        Assert.Null(_store.BindingOf(ClientPilot));
        Assert.Equal((200, null), Run(Filter(), Exec(a, ClientPilot)));
    }

    [Fact]
    public void BindingsSurviveARestart()
    {
        var a = Key("A");
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Run(Filter(), Exec(a, ClientPilot, card));
        _store.Flush();
        var again = new TagKeyStore(Path.Combine(_dir, "tag_keys.json"));
        Assert.Equal(_store.BindingOf(ClientPilot), again.BindingOf(ClientPilot));
    }

    [Fact]
    public void ZeroIdKeys_StayOutOfPrefixesOtherCardServersUse()
    {
        var seven = Key("seven", 7);
        var client = Key("client");
        _store.NoteLegacyServerId(12);
        var f = Filter();
        Assert.Equal((403, "pilot-not-yours"), Run(f, Exec(client, 7_000_033)));
        Assert.Equal((403, "pilot-not-yours"), Run(f, Exec(client, 12_000_001)));
        Assert.Equal((200, null), Run(f, Exec(client, ClientPilot)));
        Assert.Equal((200, null), Run(f, Exec(seven, 7_000_033)));
        // the old rule when switched off
        Assert.Equal((200, null), Run(Filter(zeroIdRule: false), Exec(client, 12_000_002)));
    }

    [Fact]
    public void ClaimsPerKeyAreCapped_ForKeysWithoutAServerId()
    {
        _store.MaxClaimsPerKey = 3;
        var c = Key("C"); var s = Key("S", 5);
        var f = Filter();
        for (uint i = 0; i < 3; i++) Assert.Equal((200, null), Run(f, Exec(c, ClientPilot + i)));
        Assert.Equal((403, "pilot-limit"), Run(f, Exec(c, ClientPilot + 3)));
        Assert.Equal((200, null), Run(f, Exec(c, ClientPilot)));   // its own pilots still work
        for (uint i = 1; i <= 5; i++) Assert.Equal((200, null), Run(f, Exec(s, 5_000_000 + i)));   // a server id: prefix-bound, no cap
    }

    [Fact]
    public void TotalClaimsAreCapped_IdleOnesGoFirst()
    {
        var now = new DateTime(2026, 11, 24, 0, 0, 0, DateTimeKind.Utc);
        _store.UtcNow = () => now;
        _store.MaxPilotClaims = 2;
        _store.PilotClaimIdle = TimeSpan.FromDays(30);
        var c = Key("C");
        var f = Filter();
        Assert.Equal((200, null), Run(f, Exec(c, 100)));
        Assert.Equal((200, null), Run(f, Exec(c, 101)));
        Assert.Equal((503, "pilot-store-full"), Run(f, Exec(c, 102)));
        now = now.AddDays(31);
        Assert.Equal((200, null), Run(f, Exec(c, 102)));   // the idle ones were dropped
    }

    [Fact]
    public void KeysPerSourceAreCapped_RotationAndSharedSecretAreNot()
    {
        _store.MaxKeysPerSource = 2;
        var r1 = _store.Register(TagAccessMode.Open, 0, "a", null, sourceKey: "198.51.100.7");
        var r2 = _store.Register(TagAccessMode.Open, 0, "b", null, sourceKey: "198.51.100.7");
        Assert.Equal(TagRegisterStatus.Ok, r2.Status);
        Assert.Equal(TagRegisterStatus.SourceFull, _store.Register(TagAccessMode.Open, 0, "c", null, sourceKey: "198.51.100.7").Status);
        Assert.Equal(TagRegisterStatus.Ok, _store.Register(TagAccessMode.Open, 0, "d", null, sourceKey: "198.51.100.8").Status);
        Assert.Equal(TagRegisterStatus.Ok, _store.Register(TagAccessMode.Open, 0, "a", null, presentedKey: r1.Key, sourceKey: "198.51.100.7").Status);
        Assert.Equal(TagRegisterStatus.Ok, _store.Register(TagAccessMode.Open, 0, "e", null, presentedLegacy: true, sourceKey: "198.51.100.7").Status);
        Assert.DoesNotContain(_store.Keys(), k => (k.SourceHash ?? "").Contains("198.51"));   // never the address itself
    }

    [Fact]
    public void WhenFull_UnusedKeysAreForgotten_UsedOnesAreKept()
    {
        var now = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        _store.UtcNow = () => now;
        _store.MaxKeys = 2;
        var unused = _store.Register(TagAccessMode.Open, 0, "unused", null).Record!;
        var used = _store.Register(TagAccessMode.Open, 0, "used", null).Record!;
        Run(Filter(), Exec(new TagCaller(used), ClientPilot));
        Assert.Equal(TagRegisterStatus.Full, _store.Register(TagAccessMode.Open, 0, "new", null).Status);
        now = now.AddDays(15);
        Assert.Equal(TagRegisterStatus.Ok, _store.Register(TagAccessMode.Open, 0, "new", null).Status);
        Assert.DoesNotContain(_store.Keys(), k => k.Id == unused.Id);
        Assert.Contains(_store.Keys(), k => k.Id == used.Id);
    }

    [Fact]
    public async Task Middleware_HashesTheBodyForAProof_AndLeavesItReadable()
    {
        var cfg = Cfg();
        cfg.Security.AccessMode = "PublicMatchmaker";
        var r = _store.Register(TagAccessMode.Open, 0, "C", null);
        string? hash = null; string? bodySeen = null;
        var mw = new SecurityGuardMiddleware(async ctx =>
        {
            hash = ctx.Items[PilotProof.BodyHashItem] as string;
            bodySeen = await new StreamReader(ctx.Request.Body).ReadToEndAsync();
        }, Options.Create(cfg), NullLogger<SecurityGuardMiddleware>.Instance, _store);
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = "/tag/presence";
        ctx.Request.Method = "POST";
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.20");
        ctx.Request.Headers["X-Tag-Secret"] = r.Key;
        ctx.Request.Headers[PilotProof.Header] = "v1.x";
        var body = Encoding.UTF8.GetBytes("{\"pilotId\":5}");
        ctx.Request.Body = new MemoryStream(body);
        await mw.InvokeAsync(ctx);
        Assert.Equal(PilotProof.BodyHash(body), hash);
        Assert.Equal("{\"pilotId\":5}", bodySeen);
    }

    [Theory]
    [InlineData(null, PilotProofMode.Bind)]
    [InlineData("", PilotProofMode.Bind)]
    [InlineData("off", PilotProofMode.Off)]
    [InlineData("require", PilotProofMode.Require)]
    [InlineData("BIND", PilotProofMode.Bind)]
    public void ModeParsing(string? s, PilotProofMode m) => Assert.Equal(m, PilotProof.ParseMode(s));
}
