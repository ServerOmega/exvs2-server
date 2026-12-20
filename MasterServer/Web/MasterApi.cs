using System.Net;
using System.Text.Json;
using Exvs2.Master.Auth;
using Exvs2.Master.Boards;
using Exvs2.Master.Protocol;
using Exvs2.Master.Registry;
using Microsoft.Extensions.Options;

namespace Exvs2.Master.Web;

/// <summary>Rate limiters shared by the endpoints (rebuilt only at startup).</summary>
public sealed class MasterLimiters
{
    public MasterLimiters(IOptions<MasterOptions> opt, IClock clock)
    {
        var o = opt.Value;
        Func<DateTime> now = () => clock.UtcNow;
        List = new TokenBucketLimiter(o.ListRequestsPerMinute, o.ListBurst, now);
        SignedPerIp = new TokenBucketLimiter(o.SignedRequestsPerMinutePerIp, o.SignedBurstPerIp, now);
        PerServer = new TokenBucketLimiter(o.HeartbeatsPerMinutePerServer, o.HeartbeatBurstPerServer, now);
        AuthFailures = new TokenBucketLimiter(o.AuthFailuresPerMinutePerIp, o.AuthFailuresPerMinutePerIp, now);
        Login = new TokenBucketLimiter(5, 5, now);
    }

    public TokenBucketLimiter List { get; }
    public TokenBucketLimiter SignedPerIp { get; }
    public TokenBucketLimiter PerServer { get; }
    public TokenBucketLimiter AuthFailures { get; }
    public TokenBucketLimiter Login { get; }
}

/// <summary>Short-lived cache of public list replies keyed by the normalized query.</summary>
public sealed class ListCache
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (DateTime At, ServerListReply Reply)> _c = new(StringComparer.Ordinal);

    public ServerListReply Get(string key, DateTime now, int seconds, Func<ServerListReply> build)
    {
        lock (_gate)
        {
            if (seconds > 0 && _c.TryGetValue(key, out var hit) && (now - hit.At).TotalSeconds < seconds) return hit.Reply;
            if (_c.Count > 256) _c.Clear();
            var r = build();
            _c[key] = (now, r);
            return r;
        }
    }

    public void Clear() { lock (_gate) _c.Clear(); }
}

public static class MasterApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string ClientAddress(HttpContext h, MasterOptions o)
    {
        var ip = h.Connection.RemoteIpAddress;
        if (o.TrustForwardedFor && ip is not null && IPAddress.IsLoopback(ip)
            && h.Request.Headers["X-Forwarded-For"].FirstOrDefault() is { Length: > 0 } fwd
            // [exvs2-lobbies 2026-11-20] The proxy on this machine appends the address it saw, so the LAST entry is the one
            // to trust; earlier entries come from the client and can be forged (rate limits per IP would be dodgeable).
            && IPAddress.TryParse(fwd.Split(',')[^1].Trim(), out var real))
            ip = real;
        if (ip is { IsIPv4MappedToIPv6: true }) ip = ip.MapToIPv4();
        return ip?.ToString() ?? "unknown";
    }

    private static IResult Error(int status, string error) => Results.Json(new HeartbeatReply { Ok = false, Error = error }, Json, statusCode: status);

    public static void Map(WebApplication app)
    {
        app.MapGet("/healthz", () => Results.Json(new { service = MasterSigning.ServiceName, ok = true }));

        // ---------- public list ----------
        app.MapGet(MasterSigning.ListPath, (HttpContext h, ServerRegistry reg, KeyStore keys, MasterLimiters lim, ListCache cache,
            IOptionsMonitor<MasterOptions> opt, IClock clock) =>
        {
            var o = opt.CurrentValue;
            h.Response.Headers.AccessControlAllowOrigin = "*";
            if (!lim.List.TryTake(ClientAddress(h, o))) { h.Response.Headers.RetryAfter = "10"; return Results.StatusCode(429); }
            var q = h.Request.Query;
            var f = new ListFilter
            {
                Region = q["region"], RegionCode = q["regionCode"], GameVersion = q["gameVersion"], Version = q["version"], Q = q["q"], Sort = q["sort"],
                MinOnline = int.TryParse(q["minOnline"], out var mo) ? mo : 0,
                HasLms = q["hasLms"] == "1" || string.Equals(q["hasLms"], "true", StringComparison.OrdinalIgnoreCase),
                ConnFilterOnly = q["connFilter"] == "1" || string.Equals(q["connFilter"], "true", StringComparison.OrdinalIgnoreCase),
                VerifiedOnly = q["verified"] == "1" || string.Equals(q["verified"], "true", StringComparison.OrdinalIgnoreCase),
                Limit = int.TryParse(q["limit"], out var li) ? li : 200,
            };
            var key = string.Join("&", q.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value));
            var now = clock.UtcNow;
            var reply = cache.Get(key, now, o.ListCacheSeconds, () =>
            {
                var rows = reg.Query(f, id => keys.Find(id)?.Enabled == true);
                if (!o.ListFederationIds) foreach (var row in rows) row.FedId = null;   // [2026-12-13 master-list peers] opt-in
                return new ServerListReply { UpdatedAt = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc), Count = rows.Count, Servers = rows };
            });
            h.Response.Headers.CacheControl = $"public, max-age={Math.Max(0, o.ListCacheSeconds)}";
            return Results.Json(reply, Json);
        });

        app.MapGet(MasterSigning.ListPath + "/{id}", (HttpContext h, string id, ServerRegistry reg, KeyStore keys, MasterLimiters lim, IOptionsMonitor<MasterOptions> opt) =>
        {
            var o = opt.CurrentValue;
            h.Response.Headers.AccessControlAllowOrigin = "*";
            if (!lim.List.TryTake(ClientAddress(h, o))) return Results.StatusCode(429);
            var e = reg.All().FirstOrDefault(x => x.Id == id);
            ServerListEntry Fed(ServerListEntry row) { if (!o.ListFederationIds) row.FedId = null; return row; }   // [2026-12-13 master-list peers] opt-in
            if (e is null && reg.FindRelayed(id) is { } relayed && (!o.RequireVerified || relayed.Verified)) return Results.Json(Fed(ServerRegistry.ToPublic(relayed)), Json);   // [fed-release]
            if (e is null || !e.Data.Listed || reg.IsStale(e) || keys.Find(id)?.Enabled != true || (o.RequireVerified && !e.Verified)) return Results.NotFound();
            return Results.Json(Fed(reg.ToPublicWithLinks(e, kid => keys.Find(kid)?.Enabled == true)), Json);
        });

        // ---------- [2026-12-06 combined board] the merged "All servers" board: one row per player, no ids ----------
        app.MapGet("/api/v1/leaderboard/{board}", (HttpContext h, string board, BoardAggregator agg, MasterLimiters lim, IOptionsMonitor<MasterOptions> opt) =>
        {
            var o = opt.CurrentValue;
            h.Response.Headers.AccessControlAllowOrigin = "*";
            if (!o.CombinedBoard) return Results.NotFound();
            if (!lim.List.TryTake(ClientAddress(h, o))) { h.Response.Headers.RetryAfter = "10"; return Results.StatusCode(429); }
            if (Array.IndexOf(BoardAggregator.Boards, board) < 0) return Results.NotFound();
            var snap = agg.Current;
            if (snap is null || !snap.Pages.TryGetValue(board, out var page))
                return Results.Json(new { error = "The combined board isn't ready yet." }, Json, statusCode: 503);
            var limit = int.TryParse(h.Request.Query["limit"], out var li) ? Math.Clamp(li, 1, 1000) : 100;
            h.Response.Headers.CacheControl = "public, max-age=30";
            return Results.Json(new
            {
                service = MasterSigning.ServiceName, board = page.Board, minMatches = page.MinMatches, ranked = page.Ranked, updatedUtc = snap.UpdatedUtc,
                rows = page.Rows.Take(limit),
                showProvisional = o.BoardShowProvisional, provisionalCount = page.ProvisionalCount,
                provisional = o.BoardShowProvisional ? page.Provisional.Take(limit) : Array.Empty<CombinedBoard.Row>(),
                servers = new { listed = snap.Servers.Listed, answered = snap.Servers.Answered, skipped = snap.Servers.Skipped },
            }, Json);
        });

        // ---------- [2026-11-20 F3] self-signed server descriptors (own heartbeats + gossip) ----------
        app.MapGet(MasterSigning.DescriptorsPath, (HttpContext h, DescriptorStore ds, MasterLimiters lim, IOptionsMonitor<MasterOptions> opt) =>
        {
            if (!lim.List.TryTake(ClientAddress(h, opt.CurrentValue))) { h.Response.Headers.RetryAfter = "10"; return Results.StatusCode(429); }
            h.Response.Headers.CacheControl = "public, max-age=10";
            var arr = new System.Text.Json.Nodes.JsonArray(ds.All().Select(d => (System.Text.Json.Nodes.JsonNode)d).ToArray());
            return Results.Content(new System.Text.Json.Nodes.JsonObject { ["descriptors"] = arr }.ToJsonString(), "application/json");
        });

        // ---------- signed server calls ----------
        app.MapPost(MasterSigning.HeartbeatPath, async (HttpContext h, ServerRegistry reg, KeyStore keys, SignatureVerifier sig, MasterLimiters lim, ListCache cache,
            IOptionsMonitor<MasterOptions> opt, ILoggerFactory lf, DescriptorStore ds) =>
        {
            var o = opt.CurrentValue;
            var (fail, body, check) = await Authenticate(h, sig, lim, o);
            if (fail is not null) return fail;
            if (!lim.PerServer.TryTake(check!.ServerId!)) { h.Response.Headers.RetryAfter = "10"; return Error(429, "heartbeats too often"); }
            HeartbeatRequest? req;
            try { req = JsonSerializer.Deserialize<HeartbeatRequest>(body, Json); }
            catch (JsonException) { req = null; }
            if (req is null) return Error(400, "bad heartbeat");
            var res = reg.Upsert(check.ServerId!, check.Key!.Label, req, ClientAddress(h, o), id => keys.Find(id)?.Enabled == true);
            if (!res.Ok) return Error(res.Error!.Contains("another", StringComparison.Ordinal) ? 409 : res.Error.Contains("full", StringComparison.Ordinal) ? 503 : 400, res.Error!);
            cache.Clear();
            if (req.Descriptor is not null)
            {
                var d = ds.Offer(req.Descriptor, "heartbeat:" + check.ServerId);
                if (d is not ("stored" or "older")) res.Warnings.Add("descriptor not stored: " + d);
            }
            return Results.Json(new HeartbeatReply
            {
                Ok = true, ServerId = check.ServerId!, Listed = res.Listed, HeartbeatSeconds = Math.Clamp(o.HeartbeatSeconds, 10, 300), Warnings = res.Warnings,
                LatestServerVersion = o.LatestServerVersion is { Length: > 0 } sv ? sv : null,
                LatestGameDataVersion = o.LatestGameDataVersion is { Length: > 0 } gv ? gv : null,
            }, Json);
        });

        app.MapPost(MasterSigning.DeregisterPath, async (HttpContext h, ServerRegistry reg, SignatureVerifier sig, MasterLimiters lim, ListCache cache, IOptionsMonitor<MasterOptions> opt) =>
        {
            var (fail, _, check) = await Authenticate(h, sig, lim, opt.CurrentValue);
            if (fail is not null) return fail;
            reg.Remove(check!.ServerId!);
            cache.Clear();
            return Results.Json(new HeartbeatReply { Ok = true, ServerId = check.ServerId!, Listed = false }, Json);
        });


        // Shared matchmaking/policy config snapshot (allowlisted keys only, ETag-cached)
        app.MapGet(MasterSigning.SharedConfigPath, (HttpContext h, SharedConfigStore sharedCfg, MasterLimiters lim, IOptionsMonitor<MasterOptions> opt) =>
        {
            if (!lim.List.TryTake(ClientAddress(h, opt.CurrentValue))) { h.Response.Headers.RetryAfter = "10"; return Results.StatusCode(429); }
            h.Response.Headers.CacheControl = "no-store";
            var snap = sharedCfg.Snapshot();
            var etag = "\"" + snap.Hash + "\"";
            h.Response.Headers.ETag = etag;
            var inm = h.Request.Headers.IfNoneMatch.FirstOrDefault()?.Trim();
            if (!string.IsNullOrEmpty(inm) && (string.Equals(inm, etag, StringComparison.OrdinalIgnoreCase) || string.Equals(inm.Trim('"'), snap.Hash, StringComparison.OrdinalIgnoreCase)))
                return Results.StatusCode(304);
            return Results.Json(snap, Json);
        });

        // Shared ban list. GET is hashes, reasons and timeout ends (no card code or address). POST is one server's own rows.
        app.MapGet(MasterSigning.BansPath, (HttpContext h, BanLog bans, MasterLimiters lim, IOptionsMonitor<MasterOptions> opt) =>
        {
            if (!lim.List.TryTake(ClientAddress(h, opt.CurrentValue))) { h.Response.Headers.RetryAfter = "10"; return Results.StatusCode(429); }
            h.Response.Headers.CacheControl = "no-store";
            var records = bans.Snapshot().Where(r => r.Scope == BanLog.ScopeMaster).Select(Wire).ToList();
            // issuer + key let a server that pulls this master verify this master's rows when a peer relays them
            return Results.Json(new { issuer = bans.Issuer, key = bans.SigningKey, records }, Json);
        });

        app.MapPost(MasterSigning.BansPath, async (HttpContext h, BanLog bans, ServerRegistry reg, SignatureVerifier sig, MasterLimiters lim, IOptionsMonitor<MasterOptions> opt) =>
        {
            var (fail, body, check) = await Authenticate(h, sig, lim, opt.CurrentValue, 256 * 1024);
            if (fail is not null) return fail;
            BanPost? posted;
            try { posted = JsonSerializer.Deserialize<BanPost>(body, Json); }
            catch (JsonException) { posted = null; }
            if (posted?.Records is null) return Error(400, "bad ban list");
            var fed = reg.All().FirstOrDefault(e => e.Id == check!.ServerId)?.FedId;
            var n = bans.MergeAll(posted.Records.Take(BanLog.MaxRecords)
                .Where(row => row is not null && (row.Issuer == check!.ServerId || (fed is not null && row.Issuer == fed))));
            return Results.Json(new { ok = true, stored = n }, Json);
        });

        OperatorApi.Map(app);
    }

    private static BanRecord Wire(BanRecord r) => new()
    {
        Id = r.Id, Issuer = r.Issuer, Seq = r.Seq, Scope = BanLog.ScopeMaster, Kind = r.Kind,
        Hashes = r.Hashes, Reason = r.Reason, Until = r.Until, Revoked = r.Revoked,
        TargetIssuer = r.TargetIssuer, TargetId = r.TargetId, TargetSeq = r.TargetSeq, Updated = r.Updated, Sig = r.Sig,
    };

    private sealed class BanPost
    {
        public List<BanRecord>? Records { get; set; }
    }

    private static async Task<(IResult? Fail, byte[] Body, SignatureVerifier.Result? Check)> Authenticate(HttpContext h, SignatureVerifier sig, MasterLimiters lim, MasterOptions o, int? maxBody = null)
    {
        var ip = ClientAddress(h, o);
        if (lim.AuthFailures.IsEmpty(ip)) { h.Response.Headers.RetryAfter = "60"; return (Error(429, "too many failed requests"), Array.Empty<byte>(), null); }
        if (!lim.SignedPerIp.TryTake(ip)) { h.Response.Headers.RetryAfter = "10"; return (Error(429, "too many requests"), Array.Empty<byte>(), null); }
        var max = maxBody ?? Math.Clamp(o.MaxBodyBytes, 1024, 1 << 20);
        if (h.Request.ContentLength > max) return (Error(413, "body too large"), Array.Empty<byte>(), null);
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = await h.Request.Body.ReadAsync(buf, h.RequestAborted)) > 0)
        {
            ms.Write(buf, 0, n);
            if (ms.Length > max) return (Error(413, "body too large"), Array.Empty<byte>(), null);
        }
        var body = ms.ToArray();
        var hd = h.Request.Headers;
        var r = sig.Verify(h.Request.Method, h.Request.Path.Value ?? "", hd[MasterSigning.HeaderServer], hd[MasterSigning.HeaderTimestamp],
            hd[MasterSigning.HeaderNonce], hd[MasterSigning.HeaderSignature], body);
        if (r.Ok) return (null, body, r);
        lim.AuthFailures.TryTake(ip);
        return (r.Error switch
        {
            "disabled" => Error(403, "this server key is disabled"),
            "clock" => Error(401, "clock: timestamp too far from the master's time"),
            "replay" => Error(401, "replayed request"),
            _ => Error(401, "unauthorized"),
        }, body, r);
    }
}
