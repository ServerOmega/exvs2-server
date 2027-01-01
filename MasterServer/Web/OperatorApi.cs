using System.Globalization;
using System.Text.Json;
using Exvs2.Master.Auth;
using Exvs2.Master.Protocol;
using Exvs2.Master.Registry;
using Microsoft.Extensions.Options;

namespace Exvs2.Master.Web;

/// <summary>Operator page API (/api/operator/*): issue, disable, rename and remove server keys; see every
/// registration (also unlisted and stale ones); forget a registration. POSTs need the X-Master-Operator header (CSRF).</summary>
public static class OperatorApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record LoginBody(string? Password);
    private sealed record LabelBody(string? Label);
    private sealed record BanBody(string? Kind, string? Subject, string? Reason, int Minutes);
    private sealed record BanRemoveBody(string? Issuer, string? Id);
    private sealed record SharedConfigUpdateBody(Dictionary<string, JsonElement>? Values);

    private static bool Csrf(HttpContext h) => h.Request.Headers[OperatorAuth.CsrfHeader] == "1";

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/operator");

        g.MapGet("/me", (HttpContext h, OperatorAuth auth) =>
            Results.Json(new { @operator = auth.SignedIn(h), loopback = auth.IsLoopback(h), passwordSet = auth.PasswordSet }, Json));

        g.MapPost("/login", async (HttpContext h, OperatorAuth auth, MasterLimiters lim, IOptionsMonitor<MasterOptions> opt) =>
        {
            if (!Csrf(h)) return Results.StatusCode(403);
            if (!lim.Login.TryTake(MasterApi.ClientAddress(h, opt.CurrentValue))) return Results.StatusCode(429);
            const int maxLogin = 4096;
            if (h.Request.ContentLength is { } n && n > maxLogin) return Results.StatusCode(413);
            LoginBody? b;
            try
            {
                using var ms = new MemoryStream();
                var buf = new byte[1024];
                int read;
                while ((read = await h.Request.Body.ReadAsync(buf, h.RequestAborted)) > 0)
                {
                    if (ms.Length + read > maxLogin) return Results.StatusCode(413);
                    ms.Write(buf, 0, read);
                }
                b = JsonSerializer.Deserialize<LoginBody>(ms.ToArray(), Json);
            }
            catch (JsonException) { b = null; }
            var tok = auth.Login(b?.Password);
            if (tok is null) return Results.Json(new { ok = false, error = auth.PasswordSet ? "Wrong password." : "No operator password is set (run: set-password)." }, Json, statusCode: 401);
            h.Response.Cookies.Append(OperatorAuth.Cookie, tok, new CookieOptions
            {
                HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = h.Request.IsHttps, Path = "/",
                MaxAge = TimeSpan.FromHours(Math.Clamp(opt.CurrentValue.SessionHours, 1, 168)),
            });
            return Results.Json(new { ok = true }, Json);
        });

        g.MapPost("/logout", (HttpContext h, OperatorAuth auth) =>
        {
            if (!Csrf(h)) return Results.StatusCode(403);
            auth.Logout(h.Request.Cookies[OperatorAuth.Cookie]);
            h.Response.Cookies.Delete(OperatorAuth.Cookie);
            return Results.Json(new { ok = true }, Json);
        });

        g.MapGet("/state", (HttpContext h, OperatorAuth auth, KeyStore keys, ServerRegistry reg, IOptionsMonitor<MasterOptions> opt, IClock clock) =>
        {
            if (!auth.SignedIn(h)) return Results.StatusCode(403);
            var o = opt.CurrentValue;
            var now = clock.UtcNow;
            var entries = reg.All();
            var keyList = keys.List();
            return Results.Json(new
            {
                now,
                settings = new
                {
                    o.HeartbeatSeconds, o.StaleAfterSeconds, o.ForgetAfterSeconds, o.AllowPrivateEndpoints, o.VerifyEndpoints, o.RequireVerified,
                    o.MaxServers, o.ListRequestsPerMinute, o.HeartbeatsPerMinutePerServer, o.LatestServerVersion, o.LatestGameDataVersion,
                },
                keys = keyList.Select(k => new
                {
                    k.Id, k.Label, k.Enabled, k.CreatedAt,
                    lastSeen = entries.FirstOrDefault(e => e.Id == k.Id)?.LastSeen,
                }),
                servers = entries.OrderBy(e => e.Data.Name, StringComparer.OrdinalIgnoreCase).Select(e => new
                {
                    e.Id, label = keyList.FirstOrDefault(k => k.Id == e.Id)?.Label ?? "(removed key)",
                    keyEnabled = keyList.FirstOrDefault(k => k.Id == e.Id)?.Enabled == true,
                    e.Data.Name, e.Data.Region, e.Data.Description, e.Endpoint, e.Data.Version, e.Data.GameVersion,
                    e.Data.Online, e.Data.Searching, e.Data.InMatch, e.Data.Matches, lms = e.Data.Lms, e.Data.Listed, e.Data.SharedQueues,
                    e.FirstSeen, e.LastSeen, ageSeconds = (int)(now - e.LastSeen).TotalSeconds, stale = reg.IsStale(e),
                    e.Heartbeats, e.Verified, e.VerifyError, remote = e.RemoteAddress,
                }),
            }, Json);
        });

        g.MapPost("/keys", async (HttpContext h, OperatorAuth auth, KeyStore keys) =>
        {
            if (!auth.SignedIn(h) || !Csrf(h)) return Results.StatusCode(403);
            LabelBody? b;
            try { b = await JsonSerializer.DeserializeAsync<LabelBody>(h.Request.Body, Json); } catch (JsonException) { b = null; }
            var issued = keys.Add(b?.Label);
            // The credential is shown once and never again.
            return Results.Json(new { ok = true, issued.Id, issued.Label, credential = issued.Credential }, Json);
        });

        g.MapPost("/keys/{id}/{action}", async (HttpContext h, string id, string action, OperatorAuth auth, KeyStore keys, ServerRegistry reg, ListCache cache) =>
        {
            if (!auth.SignedIn(h) || !Csrf(h)) return Results.StatusCode(403);
            bool ok;
            switch (action)
            {
                case "enable": ok = keys.SetEnabled(id, true); break;
                case "disable": ok = keys.SetEnabled(id, false); break;
                case "remove": ok = keys.Remove(id); reg.Remove(id); break;
                case "rename":
                    LabelBody? b;
                    try { b = await JsonSerializer.DeserializeAsync<LabelBody>(h.Request.Body, Json); } catch (JsonException) { b = null; }
                    ok = keys.Rename(id, b?.Label);
                    break;
                default: return Results.NotFound();
            }
            cache.Clear();
            return ok ? Results.Json(new { ok = true }, Json) : Results.NotFound();
        });

        g.MapPost("/servers/{id}/forget", (HttpContext h, string id, OperatorAuth auth, ServerRegistry reg, ListCache cache) =>
        {
            if (!auth.SignedIn(h) || !Csrf(h)) return Results.StatusCode(403);
            cache.Clear();
            return reg.Remove(id) ? Results.Json(new { ok = true }, Json) : Results.NotFound();
        });

        g.MapGet("/bans", (HttpContext h, OperatorAuth auth, BanLog bans) =>
        {
            if (!auth.SignedIn(h)) return Results.StatusCode(403);
            var now = DateTimeOffset.UtcNow;
            var rows = bans.Snapshot().Where(r => r.Kind != BanLog.KindLift && !r.Revoked && (r.Until is null || r.Until > now)).OrderByDescending(r => r.Updated).Select(r => new
            {
                r.Id, r.Issuer, r.Scope, r.Kind, r.Subject, r.Reason,
                until = r.Until?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                ended = r.Revoked || (r.Until is { } end && end <= now),
                own = r.Issuer == bans.Issuer,
                where = r.Issuer == bans.Issuer ? "This master" : "Another server",
            });
            return Results.Json(new { rows }, Json);
        });

        g.MapPost("/bans", async (HttpContext h, OperatorAuth auth, BanLog bans) =>
        {
            if (!auth.SignedIn(h) || !Csrf(h)) return Results.StatusCode(403);
            BanBody? b;
            try { b = await JsonSerializer.DeserializeAsync<BanBody>(h.Request.Body, Json); } catch (JsonException) { b = null; }
            DateTimeOffset? until = b?.Kind == BanLog.KindCardTimeout ? DateTimeOffset.UtcNow.AddMinutes(Math.Clamp(b.Minutes, 0, 525600)) : null;
            var (ok, error, _) = bans.Add(BanLog.ScopeMaster, b?.Kind ?? "", b?.Subject ?? "", b?.Reason ?? "", until);
            return ok ? Results.Json(new { ok = true }, Json) : Results.Json(new { ok = false, error }, Json, statusCode: 400);
        });


        g.MapGet("/shared-config", (HttpContext h, OperatorAuth auth, SharedConfigStore sharedCfg) =>
        {
            if (!auth.SignedIn(h)) return Results.StatusCode(403);
            return Results.Json(new
            {
                snapshot = sharedCfg.Snapshot(),
                allowlist = SharedConfigCatalog.All.Select(s => new
                {
                    key = s.Key, section = s.Section, kind = s.Kind.ToString(),
                    min = s.Min, max = s.Max, allowedValues = s.AllowedValues, maxLength = s.MaxLength, maxArrayLength = s.MaxArrayLength,
                }),
            }, Json);
        });

        g.MapPost("/shared-config", async (HttpContext h, OperatorAuth auth, SharedConfigStore sharedCfg) =>
        {
            if (!auth.SignedIn(h) || !Csrf(h)) return Results.StatusCode(403);
            SharedConfigUpdateBody? b;
            try { b = await JsonSerializer.DeserializeAsync<SharedConfigUpdateBody>(h.Request.Body, Json); } catch (JsonException) { return Results.Json(new { ok = false, errors = new[] { "Invalid JSON body." } }, Json, statusCode: 400); }
            var (ok, errors, snap) = sharedCfg.Replace(b?.Values);
            return ok ? Results.Json(new { ok = true, snapshot = snap }, Json) : Results.Json(new { ok = false, errors }, Json, statusCode: 400);
        });

        g.MapPost("/bans/remove", async (HttpContext h, OperatorAuth auth, BanLog bans) =>
        {
            if (!auth.SignedIn(h) || !Csrf(h)) return Results.StatusCode(403);
            BanRemoveBody? b;
            try { b = await JsonSerializer.DeserializeAsync<BanRemoveBody>(h.Request.Body, Json); } catch (JsonException) { b = null; }
            var (ok, error, _) = bans.Remove(b?.Issuer ?? "", b?.Id ?? "");
            return ok ? Results.Json(new { ok = true }, Json) : Results.Json(new { ok = false, error }, Json, statusCode: 400);
        });
    }
}
