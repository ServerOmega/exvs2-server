using System.Net;
using Microsoft.Extensions.Options;
using ServerInfinite.Lobbies;
using NetworkAccess = ServerInfinite.Lobbies.NetworkAccess;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Middlewares;

/// <summary>
/// exvs2-lobbies security hardening (2026-11-15). Runs before static files, the WebUI and every controller:
/// <list type="number">
/// <item>Source filter (Security.AccessMode): LanOnly / PublicMatchmaker / Open. Refused requests get 403 with no body.</item>
/// <item>/tag shared secret (OnlineTag.TagSecret, header X-Tag-Secret): 401 without it. No secret configured = LAN-only /tag.
/// The current <c>TagSecret</c> is read from the live config on each request, so an operator rotation takes effect without a restart.</item>
/// <item>[2026-11-22 tag keys] Or a per-card-server key (OnlineTag.TagAccess open / invite, docs/TAG-KEYS.md) in the
/// same header. /tag/keys (registration) needs neither and has its own per-IP bucket.</item>
/// <item>Per source IP token buckets for /match + /mms, /tag, and POST /moderation/v1/check: 429 when exceeded.</item>
/// </list>
/// The connection's remote address is used as is; X-Forwarded-For is never trusted.
/// </summary>
public sealed class SecurityGuardMiddleware
{
    private static readonly double TickFreq = System.Diagnostics.Stopwatch.Frequency;
    private readonly RequestDelegate _next;
    private readonly ILogger<SecurityGuardMiddleware> _log;
    private readonly AccessMode _mode;
    private readonly IReadOnlyList<IPNetwork> _extra;
    private readonly IOptions<CardServerConfig> _options;
    private readonly bool _exemptLoopback;
    private readonly IpRateLimiter _matchLimiter;
    private readonly IpRateLimiter _tagLimiter;
    private readonly IpRateLimiter _leaderboardLimiter;
    private readonly bool _publicLeaderboard;
    private readonly IpRateLimiter _statusLimiter;
    private readonly bool _publicStatus;
    private readonly IpRateLimiter _playersLimiter;
    private readonly bool _publicPlayerList;
    private readonly bool _publicFederation;
    private readonly bool _publicBoardFeed;
    private readonly IpRateLimiter _fedLimiter;
    private readonly bool _publicHubPass;
    private readonly IpRateLimiter _hubPassLimiter;
    private readonly IpRateLimiter _moderationCheckLimiter;
    private readonly ServerInfinite.Matchmaking.TagKeyStore? _keys;
    private readonly ServerInfinite.Matchmaking.TagAccessMode _tagAccess;
    private readonly IpRateLimiter _registerLimiter;
    private readonly IpRateLimiter _warnLimiter = new(6, 3);   // at most a few "refused" lines per source per minute

    public SecurityGuardMiddleware(RequestDelegate next, IOptions<CardServerConfig> options, ILogger<SecurityGuardMiddleware> log,
        ServerInfinite.Matchmaking.TagKeyStore? keys = null)
    {
        _keys = keys;
        _tagAccess = ServerInfinite.Matchmaking.TagAccess.Parse(options.Value.OnlineTag.TagAccess);
        _registerLimiter = IpRateLimiter.PerHour(options.Value.OnlineTag.RegisterPerHour, Math.Max(1, options.Value.OnlineTag.RegisterBurst));
        _next = next;
        _log = log;
        _options = options;
        var cfg = options.Value;
        _mode = NetworkAccess.ParseMode(cfg.Security.AccessMode);
        _extra = NetworkAccess.ParseCidrs(cfg.Security.ExtraAllowedCidrs);
        _exemptLoopback = cfg.Security.ExemptLoopbackFromRateLimit;
        _matchLimiter = new IpRateLimiter(cfg.Security.MatchRequestsPerMinute, cfg.Security.MatchBurst);
        _tagLimiter = new IpRateLimiter(cfg.Security.TagRequestsPerMinute, cfg.Security.TagBurst);
        // exvs2-lobbies 2026-11-16: public read-only leaderboard page (Leaderboard.PublicPage) and its own bucket
        _publicLeaderboard = cfg.Leaderboard.Enabled && cfg.Leaderboard.PublicPage;
        _leaderboardLimiter = new IpRateLimiter(cfg.Leaderboard.PublicRequestsPerMinute, cfg.Leaderboard.PublicBurst);
        // exvs2-lobbies 2026-11-16: public read-only GET /status (totals only) and its own bucket
        _publicStatus = cfg.Status.PublicStatus;
        _statusLimiter = new IpRateLimiter(cfg.Status.RequestsPerMinute, cfg.Status.Burst);
        _publicPlayerList = cfg.PlayerList.PublicPlayerList;
        _playersLimiter = new IpRateLimiter(cfg.PlayerList.RequestsPerMinute, cfg.PlayerList.Burst);
        // [2026-11-20 federation] signed peer API; per-source cap on top of the per-peer bucket in FederationNode
        _publicFederation = cfg.Federation.Enabled;
        // [2026-12-06 combined board] signed GET /fed/v1/board for a master this server publishes to
        _publicBoardFeed = cfg.Leaderboard.Enabled && cfg.Leaderboard.ShareWithMasters && cfg.MasterServer.Enabled;
        _fedLimiter = new IpRateLimiter(Math.Max(60, cfg.Federation.RequestsPerSecondPerPeer * 60 * 2), Math.Max(20, cfg.Federation.RequestsPerSecondPerPeer * 2));
        // [2026-11-20 card sign-in] public POST /hub/pass and GET /hub/pass-key, own bucket
        _publicHubPass = cfg.HubPass.Enabled;
        _hubPassLimiter = new IpRateLimiter(Math.Max(1, cfg.HubPass.RequestsPerMinute), Math.Max(1, cfg.HubPass.Burst));
        // Ban banner: POST /moderation/v1/check, own bucket so a guessing loop cannot hide behind /match
        _moderationCheckLimiter = new IpRateLimiter(cfg.Security.ModerationCheckRequestsPerMinute, cfg.Security.ModerationCheckBurst);
    }

    public AccessMode Mode => _mode;

    public async Task InvokeAsync(HttpContext context)
    {
        var ip = NetworkAccess.Normalize(context.Connection.RemoteIpAddress);
        var path = context.Request.Path.Value ?? "/";
        var now = System.Diagnostics.Stopwatch.GetTimestamp() / TickFreq;

        if (!NetworkAccess.IsAllowed(_mode, path, ip, _extra, _publicLeaderboard, _publicStatus, _publicPlayerList, _publicFederation, _publicHubPass, _publicBoardFeed, context.Request.Method))
        {
            Refuse(context, StatusCodes.Status403Forbidden, ip, "not allowed from this network", now);
            return;
        }

        var isTag = NetworkAccess.IsTagPath(path);
        if (isTag && NetworkAccess.IsTagKeysPath(path))
        {
            // [2026-11-22 tag keys] registration: no secret needed; registrations (POST) have their own hourly bucket
            if (HttpMethods.IsPost(context.Request.Method) && NetworkAccess.IsTagKeysRegisterPath(path) && !(_exemptLoopback && NetworkAccess.IsLoopback(ip)) &&
                !_registerLimiter.TryAcquire(ip?.ToString() ?? "?", now))
            {
                context.Response.Headers["Retry-After"] = "600";
                Refuse(context, StatusCodes.Status429TooManyRequests, ip, "/tag/keys registration rate limit", now);
                return;
            }
            if (!_tagLimiter.TryAcquire(ip?.ToString() ?? "?", now) && !(_exemptLoopback && NetworkAccess.IsLoopback(ip)))
            {
                context.Response.Headers["Retry-After"] = "5";
                Refuse(context, StatusCodes.Status429TooManyRequests, ip, "/tag rate limit", now);
                return;
            }
            await _next(context);
            return;
        }
        if (isTag)
        {
            var presented = context.Request.Headers[NetworkAccess.TagSecretHeader].ToString();
            if (presented.Length == 0 && context.Request.Headers.ContainsKey(Exvs2.Master.Protocol.FedSigning.HeaderServer) &&
                _options.Value.Friends.Shared.Mode == "authority" && ServerInfinite.Common.Friends.SharedFriends.MasterListTrust(_options.Value) &&
                path.StartsWith("/tag/friends", StringComparison.Ordinal))
            {
                // [2026-12-13 master-list peers] a shared-friends gateway signed with its federation key (no issued key)
                var gw = await VerifyFedGateway(context);
                if (gw is null)
                {
                    Refuse(context, StatusCodes.Status401Unauthorized, ip, "/tag/friends with a federation signature that is not a master-list peer's", now);
                    return;
                }
                context.Items[ServerInfinite.Matchmaking.TagCaller.ItemKey] = new ServerInfinite.Matchmaking.TagCaller(new ServerInfinite.Matchmaking.TagKeyRecord
                {
                    Id = ServerInfinite.Common.Friends.SharedFriends.FedGatewayKeyPrefix + gw, ServerId = 0, Trusted = false, Label = "master-list gateway",
                });
                if (context.Request.Headers.ContainsKey(ServerInfinite.Matchmaking.PilotProof.Header))
                    await HashBodyForProof(context);
            }
            else if (_keys is not null && _tagAccess != ServerInfinite.Matchmaking.TagAccessMode.LegacyOnly &&
                ServerInfinite.Matchmaking.TagKeyStore.LooksLikeKey(presented))
            {
                var rec = _keys.Validate(presented);
                if (rec is null)
                {
                    // tells the card server whether to register again (unknown) or that it is blocked (revoked); never echoes the key
                    context.Response.Headers["X-Tag-Key"] = _keys.StateOf(presented) == ServerInfinite.Matchmaking.TagKeyState.Revoked ? "revoked" : "unknown";
                    Refuse(context, StatusCodes.Status401Unauthorized, ip, "/tag with an unknown or revoked card server key", now);
                    return;
                }
                context.Items[ServerInfinite.Matchmaking.TagCaller.ItemKey] = new ServerInfinite.Matchmaking.TagCaller(rec);
            }
            else if (!NetworkAccess.TagAuthorized(_options.Value.OnlineTag.TagSecret, presented, ip, _extra))
            {
                if (_tagAccess != ServerInfinite.Matchmaking.TagAccessMode.LegacyOnly) context.Response.Headers["X-Tag-Key"] = "missing";
                Refuse(context, StatusCodes.Status401Unauthorized, ip, "/tag without a valid shared secret", now);
                return;
            }
            else
            {
                context.Items[ServerInfinite.Matchmaking.TagCaller.ItemKey] = new ServerInfinite.Matchmaking.TagCaller(null);
            }
            // [2026-11-24 security audit H1] a card proof signs the body: hash it here (small bodies only) and rewind
            if (context.Request.Headers.ContainsKey(ServerInfinite.Matchmaking.PilotProof.Header))
                await HashBodyForProof(context);
        }

        var limiter = isTag ? _tagLimiter : NetworkAccess.IsMatchPath(path) ? _matchLimiter
            : NetworkAccess.IsLeaderboardPath(path) ? _leaderboardLimiter
            : NetworkAccess.IsStatusPath(path) ? _statusLimiter
            : NetworkAccess.IsPlayersPath(path) ? _playersLimiter
            : NetworkAccess.IsFederationPath(path) || NetworkAccess.IsBoardFeedPath(path) ? _fedLimiter
            : NetworkAccess.IsHubPassPath(path) ? _hubPassLimiter
            : NetworkAccess.IsModerationCheckPath(path) ? _moderationCheckLimiter : null;
        if (limiter != null && !(_exemptLoopback && NetworkAccess.IsLoopback(ip)) &&
            !limiter.TryAcquire(ip?.ToString() ?? "?", now))
        {
            context.Response.Headers["Retry-After"] = "5";
            Refuse(context, StatusCodes.Status429TooManyRequests, ip,
                isTag ? "/tag rate limit" : NetworkAccess.IsLeaderboardPath(path) ? "/leaderboard rate limit"
                    : NetworkAccess.IsStatusPath(path) ? "/status rate limit"
                    : NetworkAccess.IsPlayersPath(path) ? "/players rate limit"
                    : NetworkAccess.IsHubPassPath(path) ? "/hub/pass rate limit"
                    : NetworkAccess.IsModerationCheckPath(path) ? "/moderation/v1/check rate limit" : "/match rate limit", now);
            return;
        }

        await _next(context);
    }

    /// <summary>[2026-12-13 master-list peers] The federation id of the master-list peer that signed this call, else null.</summary>
    private static async Task<string?> VerifyFedGateway(HttpContext context)
    {
        var node = context.RequestServices.GetService<ServerInfinite.Federation.FederationNode>();
        if (node is null) return null;
        var req = context.Request;
        var max = Exvs2.Master.Protocol.FedSigning.MaxBodyBytes;
        if (req.ContentLength is { } cl && cl > max) return null;
        req.EnableBuffering(max);
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        int n;
        while ((n = await req.Body.ReadAsync(buf, context.RequestAborted)) > 0)
        {
            if (ms.Length + n > max) { req.Body.Position = 0; return null; }
            ms.Write(buf, 0, n);
        }
        req.Body.Position = 0;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in req.Headers) headers[h.Key] = h.Value.ToString();
        var who = node.VerifyFriendsGateway(req.Method, req.Path.ToUriComponent() + req.QueryString.ToUriComponent(), headers, ms.ToArray(), out _);
        return who;
    }

    internal static async Task HashBodyForProof(HttpContext context)
    {
        var req = context.Request;
        if (req.ContentLength is { } cl && cl > ServerInfinite.Matchmaking.PilotProof.MaxBodyBytes) return;
        req.EnableBuffering(ServerInfinite.Matchmaking.PilotProof.MaxBodyBytes);
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        int n;
        while ((n = await req.Body.ReadAsync(buf, context.RequestAborted)) > 0)
        {
            if (ms.Length + n > ServerInfinite.Matchmaking.PilotProof.MaxBodyBytes) { req.Body.Position = 0; return; }
            ms.Write(buf, 0, n);
        }
        req.Body.Position = 0;
        context.Items[ServerInfinite.Matchmaking.PilotProof.BodyHashItem] = ServerInfinite.Matchmaking.PilotProof.BodyHash(ms.GetBuffer().AsSpan(0, (int)ms.Length));
    }

    private void Refuse(HttpContext context, int status, IPAddress? ip, string why, double now)
    {
        context.Response.StatusCode = status;
        context.Response.ContentLength = 0;
        var key = ip?.ToString() ?? "?";
        if (_warnLimiter.TryAcquire(key + "|" + status, now))
            _log.LogWarning("SEC-REFUSE {Status} {Method} {Path} from {Source}: {Why}", status, context.Request.Method,
                LogMask.MaskNetwork(context.Request.Path.Value), NetworkAccess.MaskIp(key), why);
    }
}

public static class SecurityGuardExtensions
{
    public static IApplicationBuilder UseSecurityGuard(this IApplicationBuilder builder) =>
        builder.UseMiddleware<SecurityGuardMiddleware>();
}
