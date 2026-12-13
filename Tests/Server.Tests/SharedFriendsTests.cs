using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ServerInfinite.Common.Friends;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using ServerInfinite.Middlewares;
using ServerInfinite.Models.Config;
using ServerInfinite.HubPass;
using Xunit;

namespace Server.Tests;

public sealed partial class SharedFriendsTests : IAsyncLifetime
{
    private const uint A = 2_012_345_678, B = 2_012_345_679;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "shared-friends-" + Guid.NewGuid().ToString("N"));
    private readonly List<Node> _nodes = new();
    private readonly List<Microsoft.Data.Sqlite.SqliteConnection> _cardDbs = new();
    private readonly int _priorServerId = PilotId.ServerId;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class Node(WebApplication app, HttpClient client, CardServerConfig cfg, TagKeyStore keys, FriendStore local)
    {
        public WebApplication App { get; } = app;
        public HttpClient Http { get; } = client;
        public CardServerConfig Cfg { get; } = cfg;
        public TagKeyStore Keys { get; } = keys;
        public FriendStore Local { get; } = local;
    }

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        PilotId.SetServerId(_priorServerId);
        foreach (var db in _cardDbs) db.Dispose();
        foreach (var node in _nodes)
        {
            node.Http.Dispose();
            await node.App.DisposeAsync();
        }
        Directory.Delete(_dir, recursive: true);
    }

    private CardServerConfig Config(string name, string mode)
    {
        var cfg = new CardServerConfig();
        cfg.Security.AccessMode = "LanOnly";
        cfg.OnlineTag.TagAccess = "open";
        cfg.OnlineTag.TagKeyStateFile = Path.Combine(_dir, name + "-keys.json");
        cfg.Friends.StateFile = Path.Combine(_dir, name + "-legacy.json");
        cfg.Friends.Shared.Mode = mode;
        cfg.Friends.Shared.RequireSeededIdentities = false;
        cfg.Friends.Shared.StateFile = Path.Combine(_dir, name + "-shared.json");
        cfg.Friends.Shared.AllowHttpLoopback = true;
        return cfg;
    }

    private async Task<Node> Start(CardServerConfig cfg, TagKeyStore? keys = null, HttpMessageHandler? authorityTransport = null,
        Microsoft.Data.Sqlite.SqliteConnection? cards = null, Action<IServiceCollection>? services = null)
    {
        keys ??= new TagKeyStore(cfg.OnlineTag.TagKeyStateFile);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing",
            ContentRootPath = _dir,
            ApplicationName = typeof(FriendsController).Assembly.FullName,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(Options.Create(cfg));
        builder.Services.AddSingleton(keys);
        builder.Services.AddSingleton<NonceCache>();
        if (cards is not null)
            builder.Services.AddDbContext<ServerInfinite.Persistence.ServerDbContext>(o => o.UseSqlite(cards));
        var local = new FriendStore(cfg.Friends.StateFile) { AutoTagTeam = false };
        builder.Services.AddSingleton(local);
        builder.Services.AddSingleton<SharedFriendAuthority>();
        builder.Services.AddSingleton<SharedFriendReadCache>();
        services?.Invoke(builder.Services);
        builder.Services.AddHttpClient("shared-friends").ConfigurePrimaryHttpMessageHandler(() =>
            authorityTransport ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        builder.Services.AddControllers(o =>
        {
            o.Filters.Add<TagKeyScopeFilter>();
            o.Filters.Add<SharedFriendsFilter>(1);
        }).AddApplicationPart(typeof(FriendsController).Assembly);
        var app = builder.Build();
        app.UseDeveloperExceptionPage();
        app.UseMiddleware<SecurityGuardMiddleware>();
        app.MapControllers();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var node = new Node(app, new HttpClient { BaseAddress = new Uri(address) }, cfg, keys, local);
        _nodes.Add(node);
        return node;
    }

    private static TagRegisterResult Key(TagKeyStore keys, string label) =>
        keys.Register(TagAccessMode.Open, 0, label, null);

    private static (byte[] Body, string Proof) Sign(ECDsa card, uint pilot, string path, object? body = null, string? nonce = null)
    {
        var bytes = body is null ? Array.Empty<byte>() : JsonSerializer.SerializeToUtf8Bytes(body, Json);
        nonce ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(18)).ToLowerInvariant();
        var proof = PilotProof.Make(card, pilot, body is null ? "GET" : "POST", path,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(), nonce, PilotProof.BodyHash(bytes));
        return (bytes, proof);
    }

    private static async Task<HttpResponseMessage> Send(Node node, string key, string path, (byte[] Body, string Proof) signed,
        bool post = true, string? proofOverride = null)
    {
        using var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get, path);
        request.Headers.Add("X-Tag-Secret", key);
        request.Headers.Add(PilotProof.Header, proofOverride ?? signed.Proof);
        if (post)
        {
            request.Content = new ByteArrayContent(signed.Body);
            request.Content.Headers.ContentType = new("application/json");
        }
        return await node.Http.SendAsync(request);
    }

    private static async Task<JsonElement> Ok(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text}");
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static async Task<string> Error(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
    }

    [Fact]
    public async Task SixGatewaysShareConsentListsRemovalsBlocksAndDurableReplayBarriers()
    {
        var cfg = Config("authority", "authority");
        var keys = new TagKeyStore(cfg.OnlineTag.TagKeyStateFile);
        var remoteKeys = Enumerable.Range(0, 6).Select(i => Key(keys, "gateway-" + i)).ToArray();
        cfg.Friends.Shared.GatewayKeyIds = remoteKeys.Select(k => k.Record!.Id).ToList();
        var authority = await Start(cfg, keys);
        var gateways = new List<(Node Node, string LocalKey)>();
        for (var i = 0; i < 6; i++)
        {
            var g = Config("region-" + i, "gateway");
            g.Friends.Shared.AuthorityUrl = authority.Http.BaseAddress!.ToString();
            g.Friends.Shared.AuthorityKey = remoteKeys[i].Key!;
            var node = await Start(g);
            gateways.Add((node, Key(node.Keys, "client").Key!));
            node.Local.Request(10, "legacy-a", 11);
        }
        using var cardA = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cardB = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        async Task<JsonElement> Post(int region, ECDsa card, uint pilot, string action, object body) =>
            await Ok(await Send(gateways[region].Node, gateways[region].LocalKey, "/tag/friends/" + action,
                Sign(card, pilot, "/tag/friends/" + action, body)));
        async Task<JsonElement> List(int region, uint pilot, ECDsa card, string tab = "friends")
        {
            var path = "/tag/friends/" + pilot;
            return await Ok(await Send(gateways[region].Node, gateways[region].LocalKey, path + "?tab=" + tab,
                Sign(card, pilot, path), post: false));
        }

        var request = Sign(cardA, A, "/tag/friends/request", new { fromPilotId = A, fromName = "Synthetic A", toPilotId = B, source = "web" });
        var sent = await Ok(await Send(gateways[0].Node, gateways[0].LocalKey, "/tag/friends/request", request));
        Assert.Equal("Sent", sent.GetProperty("result").GetString());
        Assert.Equal(0, (await List(1, B, cardB)).GetProperty("total").GetInt32());
        Assert.Equal(1, (await List(1, B, cardB, "incoming")).GetProperty("total").GetInt32());
        var ownAccept = await Post(0, cardA, A, "accept", new { pilotId = A, others = new[] { B } });
        Assert.Equal("NotFound", ownAccept.GetProperty("results")[0].GetProperty("result").GetString());
        await Post(1, cardB, B, "accept", new { pilotId = B, name = "Synthetic B", others = new[] { A } });
        for (var i = 0; i < 6; i++)
        {
            var list = await List(i, A, cardA);
            Assert.Equal(1, list.GetProperty("total").GetInt32());
            Assert.Equal(B, list.GetProperty("items")[0].GetProperty("pilotId").GetUInt32());
            Assert.False(list.GetProperty("items")[0].GetProperty("hasTagTeam").GetBoolean());
            Assert.Equal(FriendLinkState.Pending, gateways[i].Node.Local.StateOf(10, 11));
            Assert.Null(gateways[i].Node.Local.StateOf(A, B));
        }
        await Post(2, cardA, A, "remove", new { pilotId = A, others = new[] { B } });
        // A replay of the original request is rejected, even through a different regional key.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await Send(gateways[3].Node, gateways[3].LocalKey, "/tag/friends/request", request)).StatusCode);
        Assert.Equal(0, (await List(3, A, cardA)).GetProperty("total").GetInt32());
        Assert.Equal(0, (await List(3, A, cardA, "requests")).GetProperty("total").GetInt32());
        await Post(2, cardB, B, "request", new { fromPilotId = B, toPilotId = A });
        var block = Sign(cardB, B, "/tag/friends/block", new { pilotId = B, others = new[] { A } });
        await Ok(await Send(gateways[3].Node, gateways[3].LocalKey, "/tag/friends/block", block));
        var blockedRequest = await Post(4, cardA, A, "request", new { fromPilotId = A, toPilotId = B });
        Assert.Equal("RefusedBlocked", blockedRequest.GetProperty("result").GetString());

        await authority.App.StopAsync();
        var restarted = await Start(cfg);
        foreach (var gateway in gateways) gateway.Node.Cfg.Friends.Shared.AuthorityUrl = restarted.Http.BaseAddress!.ToString();
        // A fresh in-memory nonce cache after restart still cannot replay a committed operation.
        var replay = await Send(restarted, remoteKeys[0].Key!, "/tag/friends/request", request);
        Assert.Equal("friends-proof-replayed", await Error(replay, HttpStatusCode.Conflict));
        var blockList = await List(5, B, cardB, "blocked");
        Assert.Equal(A, blockList.GetProperty("items")[0].GetProperty("pilotId").GetUInt32());
        await Post(5, cardB, B, "unblock", new { pilotId = B, others = new[] { A } });
        Assert.Equal("friends-proof-replayed", await Error(
            await Send(gateways[4].Node, gateways[4].LocalKey, "/tag/friends/block", block), HttpStatusCode.Conflict));
        Assert.Equal(0, (await List(4, B, cardB, "blocked")).GetProperty("total").GetInt32());
        Assert.Equal(0, (await List(4, A, cardA, "requests")).GetProperty("total").GetInt32());
        Assert.Equal(0, (await List(4, A, cardA)).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task OwnershipConflictsUnsignedCallsAndUnapprovedGatewaysCannotMutate()
    {
        var cfg = Config("identity", "authority");
        var keys = new TagKeyStore(cfg.OnlineTag.TagKeyStateFile);
        var good = Key(keys, "approved"); var other = Key(keys, "not-approved");
        cfg.Friends.Shared.GatewayKeyIds.Add(good.Record!.Id);
        var authority = await Start(cfg, keys);
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var thief = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var path = "/tag/friends/request";
        var badGateway = await Send(authority, other.Key!, path, Sign(thief, A, path, new { fromPilotId = A, toPilotId = B }));
        Assert.Equal("friends-restricted-key-required", await Error(badGateway, HttpStatusCode.Forbidden));
        Assert.Null(keys.BindingOf(A));
        using var unsigned = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { fromPilotId = A, toPilotId = B }) };
        unsigned.Headers.Add("X-Tag-Secret", good.Key!);
        Assert.Equal("friends-proof-required", await Error(await authority.Http.SendAsync(unsigned), HttpStatusCode.Forbidden));
        await Ok(await Send(authority, good.Key!, path, Sign(card, A, path, new { fromPilotId = A, toPilotId = B })));
        var wrongCard = await Send(authority, good.Key!, path, Sign(thief, A, path, new { fromPilotId = A, toPilotId = B }));
        Assert.Equal("friends-identity-conflict", await Error(wrongCard, HttpStatusCode.Conflict));
        var divergent = await Send(authority, good.Key!, path, Sign(card, A + 10, path, new { fromPilotId = A + 10, toPilotId = B }));
        Assert.Equal("friends-identity-diverged", await Error(divergent, HttpStatusCode.Conflict));
        var body = Sign(card, A, path, new { fromPilotId = A, toPilotId = B });
        var tampered = (Encoding.UTF8.GetBytes("{\"fromPilotId\":" + A + ",\"toPilotId\":99}"), body.Proof);
        Assert.Equal("pilot-proof-invalid", await Error(await Send(authority, good.Key!, path, tampered), HttpStatusCode.Forbidden));
        var delete = "/tag/friends/remove";
        Assert.Equal("friends-tags-local", await Error(await Send(authority, good.Key!, delete,
            Sign(card, A, delete, new { pilotId = A, others = new[] { B }, deleteTagTeams = true })), HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task FailedDurableCommitDoesNotPublishIdentityOrRelationship()
    {
        var cfg = Config("disk", "authority");
        var authority = new SharedFriendAuthority(Options.Create(cfg));
        Directory.CreateDirectory(cfg.Friends.Shared.StateFile + ".tmp");
        Assert.Throws<UnauthorizedAccessException>(() => authority.Execute(A, "synthetic-card", "v1.a.b.c.nonce.sig",
            f => f.Request(A, "A", B)));
        Directory.Delete(cfg.Friends.Shared.StateFile + ".tmp");
        Assert.Equal(0, ((FriendPage)authority.Execute(A, "different-card", "v1.a.b.c.other.sig",
            f => f.List(A, new FriendQuery { Tab = FriendTabs.Requests }))).Total);
        var afterRestart = new SharedFriendAuthority(Options.Create(cfg));
        Assert.Equal(0, ((FriendPage)afterRestart.Execute(A, "different-card", "v1.a.b.c.new.sig",
            f => f.List(A, new FriendQuery { Tab = FriendTabs.Requests }))).Total);
        await Task.CompletedTask;
    }

    [Fact]
    public void AuthorityFailsClosedOnCorruptStateAndBoundsReplayAndIdentityMemory()
    {
        var cfg = Config("bounds", "authority");
        File.WriteAllText(cfg.Friends.Shared.StateFile, "{}");
        Assert.Throws<JsonException>(() => new SharedFriendAuthority(Options.Create(cfg)));
        File.Delete(cfg.Friends.Shared.StateFile);
        cfg.Friends.Shared.MaxLiveProofs = 1;
        var authority = new SharedFriendAuthority(Options.Create(cfg));
        authority.Execute(A, "card", "v1.a.b.c.nonce.signature", f => f.Request(A, "A", B));
        var restart = new SharedFriendAuthority(Options.Create(cfg));
        var replay = Assert.Throws<SharedFriendsException>(() =>
            restart.Execute(A, "card", "v1.a.b.c.nonce.different-signature", f => f.Remove(A, B)));
        Assert.Equal("friends-proof-replayed", replay.Error);
        var busy = Assert.Throws<SharedFriendsException>(() =>
            restart.Execute(A, "card", "v1.a.b.c.new.signature", f => f.Request(A, "A", B)));
        Assert.Equal("friends-proof-limit", busy.Error);
        cfg.Friends.Shared.MaxIdentities = 1;
        var full = Assert.Throws<SharedFriendsException>(() =>
            restart.Execute(B, "other-card", "v1.a.b.c.other.signature", f => f.Accept(B, "B", A)));
        Assert.Equal("friends-identity-limit", full.Error);
    }

    [Fact]
    public async Task GatewayCapabilitiesNeedNoCardProofAndForwardingCyclesAreRejected()
    {
        var cfg = Config("cycle", "gateway");
        cfg.Friends.Shared.AuthorityUrl = "https://friends.example.invalid";
        cfg.Friends.Shared.AuthorityKey = "tk1.synthetic";
        var transport = new FailingTransport();
        var gateway = await Start(cfg, authorityTransport: transport);
        var key = Key(gateway.Keys, "client").Key!;
        using var capabilityRequest = new HttpRequestMessage(HttpMethod.Get, "/tag/friends/capabilities");
        capabilityRequest.Headers.Add("X-Tag-Secret", key);
        var caps = await Ok(await gateway.Http.SendAsync(capabilityRequest));
        Assert.True(caps.GetProperty("sharedAuthority").GetBoolean());
        Assert.True(caps.GetProperty("cardProofRequired").GetBoolean());
        Assert.False(caps.GetProperty("autoCreateTagTeam").GetBoolean());
        Assert.False(caps.GetProperty("deleteTagTeams").GetBoolean());
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var path = "/tag/friends/request";
        var signed = Sign(card, A, path, new { fromPilotId = A, toPilotId = B });
        using var loop = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(signed.Body) };
        loop.Content.Headers.ContentType = new("application/json");
        loop.Headers.Add("X-Tag-Secret", key);
        loop.Headers.Add(PilotProof.Header, signed.Proof);
        loop.Headers.Add(SharedFriends.ForwardedHeader, "1");
        Assert.Equal("friends-forwarding-loop", await Error(await gateway.Http.SendAsync(loop), (HttpStatusCode)508));
        Assert.Equal(0, transport.Calls);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ProofRequiredFriendClient().ListAsync(A, new FriendQuery()));
    }

    private sealed class FailingTransport(bool timeout = false, bool oversized = false) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (timeout) await Task.Delay(Timeout.Infinite, ct);
            if (!oversized) throw new HttpRequestException("synthetic transport outage");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new string(' ', SharedFriends.MaxResponseBytes + 1), Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class RejectedTransport(int status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(Array.Empty<byte>()) };
            response.Headers.Add("X-Tag-Key", "revoked");
            response.Headers.Add("Retry-After", "5");
            return Task.FromResult(response);
        }
    }

    [Theory]
    [InlineData(401, 503, "friends-authority-auth")]
    [InlineData(403, 503, "friends-authority-auth")]
    [InlineData(429, 429, "friends-authority-busy")]
    public async Task GatewayCredentialErrorsDoNotTellClientsToReplaceTheirRegionalKey(int remoteStatus, int status, string error)
    {
        var cfg = Config("auth-failure", "gateway");
        cfg.Friends.Shared.AuthorityUrl = "https://friends.example.invalid";
        cfg.Friends.Shared.AuthorityKey = "tk1.synthetic";
        var gateway = await Start(cfg, authorityTransport: new RejectedTransport(remoteStatus));
        var key = Key(gateway.Keys, "client").Key!;
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var path = "/tag/friends/request";
        var response = await Send(gateway, key, path, Sign(card, A, path, new { fromPilotId = A, toPilotId = B }));
        Assert.Equal(error, await Error(response, (HttpStatusCode)status));
        Assert.False(response.Headers.Contains("X-Tag-Key"));
        if (remoteStatus == 429) Assert.NotNull(response.Headers.RetryAfter);
    }

    [Theory]
    [InlineData(false, false, 502)]
    [InlineData(true, false, 504)]
    [InlineData(false, true, 502)]
    public async Task GatewayFailureIsBoundedExplicitAndNeverFallsBackOrRetries(bool timeout, bool oversized, int status)
    {
        var cfg = Config("failure", "gateway");
        cfg.Friends.Shared.AuthorityUrl = "https://friends.example.invalid";
        cfg.Friends.Shared.AuthorityKey = "tk1.synthetic-only";
        cfg.Friends.Shared.TimeoutMs = 100;
        var transport = new FailingTransport(timeout, oversized);
        var gateway = await Start(cfg, authorityTransport: transport);
        var key = Key(gateway.Keys, "client").Key!;
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var path = "/tag/friends/request";
        var response = await Send(gateway, key, path, Sign(card, A, path, new { fromPilotId = A, toPilotId = B }));
        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        Assert.Equal(1, transport.Calls);
        Assert.Null(gateway.Local.StateOf(A, B));
    }

    [Fact]
    public async Task OffModePreservesLegacyApiAndSharingRejectsInvalidConfiguration()
    {
        var cfg = Config("legacy", "off");
        Assert.True(SharedFriends.Valid(cfg));
        var legacy = await Start(cfg);
        var key = Key(legacy.Keys, "old-client").Key!;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/tag/friends/request")
        {
            Content = JsonContent.Create(new { fromPilotId = A, toPilotId = B }),
        };
        request.Headers.Add("X-Tag-Secret", key);
        Assert.Equal("Sent", (await Ok(await legacy.Http.SendAsync(request))).GetProperty("result").GetString());
        Assert.Equal(FriendLinkState.Pending, legacy.Local.StateOf(A, B));
        cfg.Friends.Shared.Mode = "gateway";
        Assert.False(SharedFriends.Valid(cfg));
        cfg.Friends.Shared.AuthorityUrl = "http://public.example.invalid";
        cfg.Friends.Shared.AuthorityKey = "tk1.synthetic";
        Assert.False(SharedFriends.Valid(cfg));
        cfg.Friends.Shared.AuthorityUrl = "https://friends.example.invalid";
        Assert.True(SharedFriends.Valid(cfg));
        cfg.Friends.Shared.AuthorityUrl += "/tag/friends";
        Assert.False(SharedFriends.Valid(cfg));
        cfg.Friends.Shared.Mode = "authority";
        cfg.Friends.Shared.AuthorityUrl = "";
        cfg.Friends.Shared.AuthorityKey = "";
        Assert.False(SharedFriends.Valid(cfg));
        cfg.Friends.Shared.GatewayKeyIds.Add("synthetic-key-id");
        Assert.True(SharedFriends.Valid(cfg));
        cfg.Friends.Shared.StateFile = cfg.Friends.StateFile;
        Assert.False(SharedFriends.Valid(cfg));
        if (OperatingSystem.IsWindows())
        {
            cfg.Friends.Shared.StateFile = cfg.Friends.StateFile.ToUpperInvariant();
            Assert.False(SharedFriends.Valid(cfg));
        }
    }

    [Fact]
    public async Task SeededOwnershipIsCheckedBeforeFirstClaimAndRepeatedReadsNeverRewriteAuthorityState()
    {
        var cfg = Config("seeded", "authority");
        cfg.Friends.Shared.RequireSeededIdentities = true;
        var keys = new TagKeyStore(cfg.OnlineTag.TagKeyStateFile);
        var gateway = Key(keys, "approved");
        cfg.Friends.Shared.GatewayKeyIds.Add(gateway.Record!.Id);
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var thief = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pass = HubPassCrypto.PassId(card.ExportSubjectPublicKeyInfo());
        SharedFriendAuthority.WriteSeed(cfg.Friends.Shared.StateFile, new FriendStore().ExportState(), new() { [A] = pass });
        var authority = await Start(cfg, keys);
        var path = "/tag/friends/" + A;
        Assert.Equal("friends-identity-conflict", await Error(
            await Send(authority, gateway.Key!, path, Sign(thief, A, path), false), HttpStatusCode.Conflict));
        Assert.Null(keys.BindingOf(A));
        var otherRoute = "/tag/presence";
        var signed = Sign(thief, A, otherRoute, new { pilotId = A });
        var http = new DefaultHttpContext { RequestServices = authority.App.Services };
        http.Items[TagCaller.ItemKey] = new TagCaller(gateway.Record);
        http.Items[PilotProof.BodyHashItem] = PilotProof.BodyHash(signed.Body);
        http.Request.Method = "POST";
        http.Request.Path = otherRoute;
        http.Request.Headers[PilotProof.Header] = signed.Proof;
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var attempt = new ActionExecutingContext(actionContext, new List<IFilterMetadata>(),
            new Dictionary<string, object?> { ["pilotId"] = A }, new object());
        new TagKeyScopeFilter(keys, Options.Create(cfg)).OnActionExecuting(attempt);
        Assert.Equal(409, Assert.IsType<ObjectResult>(attempt.Result).StatusCode);
        Assert.Null(keys.BindingOf(A));
        var unseededProof = Sign(thief, B, otherRoute, new { pilotId = B });
        http.Items[PilotProof.BodyHashItem] = PilotProof.BodyHash(unseededProof.Body);
        http.Request.Headers[PilotProof.Header] = unseededProof.Proof;
        var unknownAttempt = new ActionExecutingContext(actionContext, new List<IFilterMetadata>(),
            new Dictionary<string, object?> { ["pilotId"] = B }, new object());
        new TagKeyScopeFilter(keys, Options.Create(cfg)).OnActionExecuting(unknownAttempt);
        Assert.Equal(403, Assert.IsType<ObjectResult>(unknownAttempt.Result).StatusCode);
        Assert.Null(keys.BindingOf(B));
        var missing = "/tag/friends/" + B;
        Assert.Equal("friends-identity-unseeded", await Error(
            await Send(authority, gateway.Key!, missing, Sign(thief, B, missing), false), HttpStatusCode.Forbidden));
        Assert.Null(keys.BindingOf(B));
        var snapshot = File.ReadAllBytes(cfg.Friends.Shared.StateFile);
        Directory.CreateDirectory(cfg.Friends.Shared.StateFile + ".tmp");
        for (var i = 0; i < 3; i++)
            Assert.Equal(0, (await Ok(await Send(authority, gateway.Key!, path, Sign(card, A, path), false))).GetProperty("total").GetInt32());
        Assert.Equal(snapshot, File.ReadAllBytes(cfg.Friends.Shared.StateFile));
        Assert.Equal(pass, keys.BindingOf(A));
        var mutation = "/tag/friends/request";
        Assert.Equal("friends-identity-unseeded", await Error(
            await Send(authority, gateway.Key!, mutation, Sign(card, A, mutation, new { fromPilotId = A, toPilotId = B })),
            HttpStatusCode.Forbidden));
        Assert.Equal(snapshot, File.ReadAllBytes(cfg.Friends.Shared.StateFile));
    }

    private sealed class ToggleTransport : HttpMessageHandler
    {
        public int Status { get; set; } = 200;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Status == 0) throw new HttpRequestException("synthetic outage");
            if (Status == -1) throw new HttpRequestException("synthetic TLS refusal",
                new System.Security.Authentication.AuthenticationException());
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)Status)
            {
                Content = JsonContent.Create(Status == 200 ? (object)new FriendPage
                {
                    Total = 1,
                    Tab = "incoming",
                    Items = new() { new FriendEntry { PilotId = B, Name = "Synthetic" } },
                } : new { ok = false, error = "friends-identity-conflict", message = "Synthetic refusal" }, options: Json),
            });
        }
    }

    [Fact]
    public async Task CachedPagesAreOutageOnlyReadOnlyBoundToIdentityQueryAndAuthorityAndInvalidatedByMutations()
    {
        var cfg = Config("cache", "gateway");
        cfg.Friends.Shared.AuthorityUrl = "https://friends.example.invalid";
        cfg.Friends.Shared.AuthorityKey = "tk1.synthetic";
        cfg.Friends.Shared.ReadCacheSeconds = 120;
        var transport = new ToggleTransport();
        var gateway = await Start(cfg, authorityTransport: transport);
        var key = Key(gateway.Keys, "client").Key!;
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var path = "/tag/friends/" + A;
        var query = "?tab=incoming&page=3&pageSize=10&q=Synthetic";
        async Task<HttpResponseMessage> List(string suffix = "") =>
            await Send(gateway, key, path + suffix, Sign(card, A, path), false);
        await Ok(await List(query));
        transport.Status = 0;
        var outage = await List(query);
        Assert.Equal(HttpStatusCode.BadGateway, outage.StatusCode);
        Assert.True(outage.Headers.CacheControl!.NoStore);
        var cached = await outage.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(cached.GetProperty("ok").GetBoolean());
        Assert.True(cached.GetProperty("stale").GetBoolean());
        Assert.True(cached.GetProperty("readOnly").GetBoolean());
        Assert.Equal(120, cached.GetProperty("cacheMaxAgeSeconds").GetInt32());
        Assert.Equal(3, cached.GetProperty("cachedFor").GetProperty("page").GetInt32());
        Assert.Equal(A, cached.GetProperty("cachedFor").GetProperty("pilotId").GetUInt32());
        Assert.Equal(B, cached.GetProperty("cachedPage").GetProperty("items")[0].GetProperty("pilotId").GetUInt32());
        var otherKey = Key(gateway.Keys, "second-client").Key!;
        var otherCaller = await Send(gateway, otherKey, path + query, Sign(card, A, path), false);
        Assert.False((await otherCaller.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("cachedPage", out _));
        var otherPilotPath = "/tag/friends/" + B;
        var otherPilot = await Send(gateway, key, otherPilotPath + query, Sign(card, B, otherPilotPath), false);
        Assert.False((await otherPilot.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("cachedPage", out _));
        var differentQuery = await (await List("?tab=friends")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(differentQuery.TryGetProperty("cachedPage", out _));
        cfg.Friends.Shared.AuthorityKey = "tk1.rotated-synthetic";
        Assert.False((await (await List(query)).Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("cachedPage", out _));
        cfg.Friends.Shared.AuthorityKey = "tk1.synthetic";
        transport.Status = -1;
        Assert.False((await (await List(query)).Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("cachedPage", out _));
        transport.Status = 403;
        Assert.False((await (await List(query)).Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("cachedPage", out _));
        transport.Status = 0;
        Assert.False((await (await List(query)).Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("cachedPage", out _));
        transport.Status = 200;
        await Ok(await List(query));
        transport.Status = 0;
        var mutation = "/tag/friends/remove";
        Assert.Equal(HttpStatusCode.BadGateway, (await Send(gateway, key, mutation,
            Sign(card, A, mutation, new { pilotId = A, others = new[] { B } }))).StatusCode);
        Assert.False((await (await List(query)).Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("cachedPage", out _));
        var blockedPath = path + "/blocked";
        var blocked = await Send(gateway, key, blockedPath, Sign(card, A, blockedPath), false);
        Assert.False((await blocked.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("cachedPage", out _));
    }

    private sealed class TestClock : TimeProvider
    {
        public long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Seconds);
    }

    [Fact]
    public void ReadCacheBoundsTtlAndGenerationPreventExpiredOrLatePreMutationRefills()
    {
        var cfg = Config("cache-bounds", "gateway");
        cfg.Friends.Shared.ReadCacheSeconds = 10;
        cfg.Friends.Shared.ReadCacheEntries = 1;
        cfg.Friends.Shared.ReadCacheBytes = 1024;
        var clock = new TestClock();
        var cache = new SharedFriendReadCache(Options.Create(cfg), clock);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new FriendPage(), Json);
        var query = new CachedFriendsQuery(A, "friends", 1, 25, "", "", "");
        var generation = cache.Generation;
        cache.Store("one", generation, query, bytes);
        Assert.NotNull(cache.Find("one", generation));
        clock.Seconds = 11;
        Assert.Null(cache.Find("one", generation));
        cache.Store("one", generation, query, bytes);
        cache.Store("two", generation, query, bytes);
        Assert.Null(cache.Find("one", generation));
        Assert.NotNull(cache.Find("two", generation));
        cache.Invalidate();
        cache.Store("late-old-read", generation, query, bytes);
        Assert.Null(cache.Find("late-old-read", cache.Generation));
        cache.Store("oversized", cache.Generation, query, new byte[1025]);
        Assert.Null(cache.Find("oversized", cache.Generation));
    }

    [Fact]
    public void PerCardReplayCapSurvivesRestartReservesSpaceForOtherCardsAndNeverEvictsLiveBarriers()
    {
        var cfg = Config("fairness", "authority");
        cfg.Friends.Shared.MaxLiveProofsPerCard = 2;
        cfg.Friends.Shared.MaxLiveProofs = 4;
        var authority = new SharedFriendAuthority(Options.Create(cfg));
        const string card = "aaaaaaaaaaaaaaaaaaaaaa", other = "bbbbbbbbbbbbbbbbbbbbbb";
        authority.Execute(A, card, "v1.a.b.c.first.sig", s => s.Request(A, "A", B));
        authority.Execute(A, card, "v1.a.b.c.second.sig", s => s.Block(A, B));
        var saturated = Assert.Throws<SharedFriendsException>(() =>
            authority.Execute(A, card, "v1.a.b.c.third.sig", s => s.Unblock(A, B)));
        Assert.Equal("friends-card-proof-limit", saturated.Error);
        Assert.Equal(503, saturated.Status);
        Assert.Single((IReadOnlyList<uint>)authority.Read(A, card, "", s => s.BlockedIds(A)));
        var restarted = new SharedFriendAuthority(Options.Create(cfg));
        Assert.Equal("friends-card-proof-limit", Assert.Throws<SharedFriendsException>(() =>
            restarted.Execute(A, card, "v1.a.b.c.another.sig", s => s.Unblock(A, B))).Error);
        restarted.Execute(B, other, "v1.a.b.c.other-first.sig", s => s.Request(B, "B", A));
        Assert.Equal("friends-proof-replayed", Assert.Throws<SharedFriendsException>(() =>
            restarted.Execute(A, card, "v1.a.b.c.first.sig", s => s.Request(A, "A", B))).Error);
        restarted.Execute(B, other, "v1.a.b.c.other-second.sig", s => s.Request(B, "B", A));
        Assert.Equal("friends-proof-limit", Assert.Throws<SharedFriendsException>(() =>
            restarted.Execute(B + 1, "cccccccccccccccccccccc", "v1.a.b.c.new-card.sig", s => s.Request(B + 1, "C", A))).Error);
        Assert.Equal("friends-card-proof-limit", Assert.Throws<SharedFriendsException>(() =>
            restarted.Execute(A, card, "v1.a.b.c.still-full.sig", s => s.Unblock(A, B))).Error);

        var snapshot = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(cfg.Friends.Shared.StateFile))!;
        foreach (var key in snapshot["proofs"]!.AsObject().Select(p => p.Key).ToArray())
            snapshot["proofs"]![key] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 1;
        File.WriteAllText(cfg.Friends.Shared.StateFile, snapshot.ToJsonString());
        var expired = new SharedFriendAuthority(Options.Create(cfg));
        expired.Execute(A, card, "v1.a.b.c.new-after-expiry.sig", s => s.Unblock(A, B));
        Assert.Empty((IReadOnlyList<uint>)expired.Read(A, card, "", s => s.BlockedIds(A)));
    }

    [Fact]
    public void SharedModeRequiresCardReplayLimitStrictlyBelowGlobalPool()
    {
        var cfg = Config("cap-validation", "gateway");
        cfg.Friends.Shared.AuthorityUrl = "https://friends.example.invalid";
        cfg.Friends.Shared.AuthorityKey = "tk1.synthetic";
        Assert.True(SharedFriends.Valid(cfg));
        cfg.Friends.Shared.MaxLiveProofsPerCard = cfg.Friends.Shared.MaxLiveProofs;
        Assert.False(SharedFriends.Valid(cfg));
        cfg.Friends.Shared.MaxLiveProofs = 2;
        cfg.Friends.Shared.MaxLiveProofsPerCard = 1;
        Assert.True(SharedFriends.Valid(cfg));
        cfg.Friends.Shared.MaxLiveProofsPerCard = 0;
        Assert.False(SharedFriends.Valid(cfg));
    }
}
