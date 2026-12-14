using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using ServerInfinite.Common.Friends;
using ServerInfinite.Controllers;
using ServerInfinite.Lobbies;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Middlewares;

/// <summary>Runs after the existing key/ownership filter. Only the friends API is routed; rooms and tag keys stay local.</summary>
public sealed class SharedFriendsFilter(IOptions<CardServerConfig> options, IHttpClientFactory clients,
    ILogger<SharedFriendsFilter> log) : IAsyncActionFilter, IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var cfg = options.Value;
        if (SharedFriends.Active(cfg) && context.HttpContext.Request.Path.StartsWithSegments("/tag/friends"))
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            context.HttpContext.Response.Headers.Pragma = "no-cache";
        }
        if (cfg.Friends.Shared.Mode == "gateway" && cfg.Friends.Shared.Enrollment.Enabled &&
            context.HttpContext.Request.Path.StartsWithSegments("/tag/friends") &&
            (!context.ActionDescriptor.RouteValues.TryGetValue("action", out var resourceAction) ||
                resourceAction != nameof(FriendsController.Capabilities)))
        {
            try
            {
                context.HttpContext.Items[FriendEnrollment.EligibilityItem] =
                    FriendEligibilityLedger.Read(cfg.Friends.Shared.Enrollment.EligibilityFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                log.LogWarning("Friends enrollment ledger unavailable ({Failure}); no enrollment approval issued.", ex.GetType().Name);
                context.Result = new ObjectResult(new { ok = false, error = "friends-authority-auth",
                    message = "The gateway's operator approval ledger is unavailable. Ask its operator to check enrollment configuration." }) { StatusCode = 503 };
                return;
            }
        }
        if (cfg.Friends.Shared.Mode == "authority" && context.HttpContext.Request.Path.StartsWithSegments("/tag/friends") &&
            (context.HttpContext.Items[TagCaller.ItemKey] is not TagCaller { Key: { Trusted: false, ServerId: 0 } key } ||
                !(cfg.Friends.Shared.GatewayKeyIds.Contains(key.Id, StringComparer.Ordinal) || MasterListGateway(context.HttpContext, cfg, key.Id))))
        {
            // Refuse before the pilot filter can bind/claim an ID for an unapproved gateway.
            context.Result = new ObjectResult(new { ok = false, error = "friends-restricted-key-required",
                message = "Use an explicitly allowed restricted server-id-0 gateway key on this authority." }) { StatusCode = 403 };
            return;
        }
        var executed = await next();
        if (cfg.Friends.Shared.Mode == "gateway" && executed.Result is ObjectResult { StatusCode: 401 or 403 or 409 or 429 })
            context.HttpContext.RequestServices.GetRequiredService<SharedFriendReadCache>().Invalidate();
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var cfg = options.Value;
        if (context.Controller is not FriendsController || !SharedFriends.Active(cfg))
        {
            await next();
            return;
        }
        var http = context.HttpContext;
        var cache = http.RequestServices.GetRequiredService<SharedFriendReadCache>();
        if (!HttpMethods.IsGet(http.Request.Method)) cache.Invalidate();
        if (context.ActionDescriptor.RouteValues.TryGetValue("action", out var action) && action == nameof(FriendsController.Capabilities))
        {
            await next();
            return;
        }
        var pilots = TagKeyScope.ActingPilots(context.ActionArguments);
        if (pilots.Count != 1 || http.Items[PilotProof.VerifiedItem] is not Dictionary<uint, string> proofs ||
            !proofs.ContainsKey(pilots[0]) || http.Request.Headers[PilotProof.Header].ToString().Contains(','))
        {
            cache.Invalidate();
            Refuse(context, 403, "friends-proof-required", "Shared friends requires a valid card proof for the acting pilot. Unsigned native calls are not supported.");
            return;
        }
        if (context.ActionArguments.Values.OfType<FriendsController.BulkBody>().Any(b => b.DeleteTagTeams))
        {
            Refuse(context, 409, "friends-tags-local", "Tag teams remain regional. Manage tag teams separately; retry without deleteTagTeams.");
            return;
        }
        if (cfg.Friends.Shared.Mode == "authority")
        {
            if (cfg.Friends.Shared.RequireSeededIdentities)
            {
                var authority = http.RequestServices.GetRequiredService<SharedFriendAuthority>();
                var targets = context.ActionArguments.Values.SelectMany(value => value switch
                {
                    FriendsController.RequestBody request => new[] { request.ToPilotId },
                    FriendsController.BulkBody bulk => bulk.Others ?? Array.Empty<uint>(),
                    _ => Array.Empty<uint>(),
                });
                if (targets.Any(pilot => pilot != 0 && !authority.IsSeeded(pilot)))
                {
                    Refuse(context, 403, "friends-identity-unseeded", "A target pilot is not enrolled. Ask the operators to review an offline identity import.");
                    return;
                }
            }
            await next();
            return;
        }
        if (http.Request.Headers.ContainsKey(SharedFriends.ForwardedHeader))
        {
            Refuse(context, 508, "friends-forwarding-loop", "The configured friends destination is another gateway, not an authority.");
            return;
        }

        var isRead = HttpMethods.IsGet(http.Request.Method);
        var generation = cache.Generation;
        var key = cache.Key(proofs[pilots[0]],
            (http.Items[TagCaller.ItemKey] as TagCaller)?.Key?.Id ?? "legacy",
            http.Request.Path + http.Request.QueryString);
        CachedFriendsQuery? query = null;
        if (isRead && action == nameof(FriendsController.List))
        {
            string Text(string name, string fallback = "") =>
                context.ActionArguments.TryGetValue(name, out var value) ? value as string ?? fallback : fallback;
            int Number(string name, int fallback) =>
                context.ActionArguments.TryGetValue(name, out var value) && value is int n ? n : fallback;
            query = new(pilots[0], Text("tab", "friends"), Number("page", 1),
                Number("pageSize", 25), Text("q"), Text("sort"), Text("dir"));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        timeout.CancelAfter(cfg.Friends.Shared.TimeoutMs);
        try
        {
            using var request = new HttpRequestMessage(new HttpMethod(http.Request.Method),
                cfg.Friends.Shared.AuthorityUrl.TrimEnd('/') + http.Request.Path + http.Request.QueryString);
            var fedSigned = SharedFriends.GatewaySignsWithFederation(cfg);
            if (!fedSigned) request.Headers.Add(NetworkAccess.TagSecretHeader, cfg.Friends.Shared.AuthorityKey);
            request.Headers.Add(PilotProof.Header, http.Request.Headers[PilotProof.Header].ToString());
            request.Headers.Add(SharedFriends.ForwardedHeader, "1");
            await FriendEnrollment.PrepareIssuedAsync(http, cfg, pilots[0], proofs[pilots[0]]);
            var enrollment = FriendEnrollment.Create(http, cfg, pilots[0], proofs[pilots[0]]);
            if (enrollment is not null) request.Headers.Add(FriendEnrollment.Header, enrollment);
            var signedBody = Array.Empty<byte>();
            if (HttpMethods.IsPost(http.Request.Method))
            {
                if (!http.Request.Body.CanSeek)
                    throw new InvalidDataException("A verified signed body must be buffered.");
                http.Request.Body.Position = 0;
                var body = await ReadBounded(http.Request.Body, PilotProof.MaxBodyBytes, timeout.Token);
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new("application/json");
                signedBody = body;
            }
            if (fedSigned)
            {
                // [2026-12-13 master-list peers] no issued authority key: sign with this server's federation key; the
                // authority accepts it only while this server is on its trusted master list
                var node = http.RequestServices.GetService<ServerInfinite.Federation.FederationNode>();
                var audience = cfg.Friends.Shared.AuthorityServerId is { Length: > 0 } aid ? aid
                    : node?.MasterListPeerByHost(new Uri(cfg.Friends.Shared.AuthorityUrl).Host);
                if (node is null || audience is null)
                {
                    Refuse(context, 503, "friends-authority-auth", "The shared friends authority isn't on this server's trusted master list yet. Ask its operator to check the master list settings.");
                    return;
                }
                foreach (var kv in node.SignFriendsRequest(audience, http.Request.Method, http.Request.Path.ToUriComponent() + http.Request.QueryString.ToUriComponent(), signedBody))
                    request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
            var client = clients.CreateClient("shared-friends");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) cache.Invalidate();
            var media = response.Content.Headers.ContentType?.MediaType;
            if ((int)response.StatusCode is 401 or 403 && media != "application/json")
            {
                Refuse(context, 503, "friends-authority-auth", "The shared authority rejected this gateway's credentials or network permissions. Ask its operator to review the explicit authority key and access policy.");
                return;
            }
            if ((int)response.StatusCode == 429)
            {
                if (response.Headers.TryGetValues("Retry-After", out var retry))
                    http.Response.Headers["Retry-After"] = retry.ToArray();
                Refuse(context, 429, "friends-authority-busy", "The shared friends authority is rate limiting this gateway. Refresh later before choosing another action.");
                return;
            }
            if (media != "application/json" || (int)response.StatusCode is >= 300 and < 400)
                throw new InvalidDataException("The friends authority returned an unexpected response.");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var bytes = await ReadBounded(stream, SharedFriends.MaxResponseBytes, timeout.Token);
            using var json = JsonDocument.Parse(bytes);
            if (json.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                throw new InvalidDataException("The friends authority returned an empty or invalid result.");
            if (query is not null && response.IsSuccessStatusCode)
            {
                if (json.RootElement.ValueKind != JsonValueKind.Object ||
                    !json.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array ||
                    items.GetArrayLength() > FriendQuery.MaxPageSize ||
                    !json.RootElement.TryGetProperty("counts", out var counts) || counts.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("The friends authority returned an invalid list page.");
                cache.Store(key, generation, query, bytes);
            }
            foreach (var header in new[] { "X-Tag-Key", "Retry-After", "Date" })
                if (response.Headers.TryGetValues(header, out var values))
                    http.Response.Headers[header] = values.ToArray();
            context.Result = new ContentResult
            {
                Content = Encoding.UTF8.GetString(bytes), ContentType = "application/json", StatusCode = (int)response.StatusCode,
            };
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            log.LogWarning("Shared friends authority timed out; no local action or retry was performed.");
            Refuse(context, 504, "friends-authority-timeout", "The shared friends authority timed out. Refresh the list before choosing another action; the outcome may be unknown.",
                query is not null ? cache.Find(key, generation) : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException)
        {
            log.LogWarning("Shared friends authority failed ({Failure}); no local action or retry was performed.", ex.GetType().Name);
            // Only transport failure permits a snapshot: malformed/oversized/protocol responses never do.
            Refuse(context, 502, "friends-authority-unavailable", "The shared friends authority could not be reached or returned an invalid response. Refresh before choosing another action; the outcome may be unknown.",
                query is not null && ex is HttpRequestException failure &&
                    failure.HttpRequestError is HttpRequestError.Unknown or HttpRequestError.ConnectionError or
                        HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded &&
                    failure.InnerException is not System.Security.Authentication.AuthenticationException
                    ? cache.Find(key, generation) : null);
        }
    }

    /// <summary>[2026-12-13 master-list peers] A gateway the guard authenticated by its federation signature, still on the master list.</summary>
    private static bool MasterListGateway(HttpContext http, CardServerConfig cfg, string keyId) =>
        SharedFriends.MasterListTrust(cfg) && keyId.StartsWith(SharedFriends.FedGatewayKeyPrefix, StringComparison.Ordinal) &&
        http.RequestServices.GetService<ServerInfinite.Federation.FederationNode>()?.IsFriendsGateway(keyId[SharedFriends.FedGatewayKeyPrefix.Length..]) == true;

    private static async Task<byte[]> ReadBounded(Stream stream, int limit, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, limit + 1 - (int)buffer.Length)), ct)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > limit) throw new InvalidDataException("Friends payload exceeds the configured protocol bound.");
        }
        return buffer.ToArray();
    }

    private static void Refuse(ActionExecutingContext context, int status, string error, string message, CachedFriendsRead? cached = null)
    {
        context.Result = new ObjectResult(cached is null ? (object)new { ok = false, error, message } :
            new { ok = false, error, message, stale = true, readOnly = true, cached.CachedAtUtc, cached.CacheAgeSeconds,
                cached.CacheMaxAgeSeconds, cached.CachedFor, cached.CachedPage }) { StatusCode = status };
    }
}
