using System.Text.Json;
using Exvs2.Master.Protocol;
using ServerInfinite.Models.Config;

namespace ServerInfinite.MasterList;

/// <summary>
/// [2026-11-20 region] Suggests this server's region tag (docs/REGIONS.md). Offline first: the custom-room time zone in
/// server.json, then this PC's time zone. The operator can also ask for a lookup of the server's OWN public address
/// (one HTTPS request to <see cref="CardServerConfig.RegionLookupUrl"/>, only when they click it; nothing is sent but
/// the request itself, and never a player's address). The operator always confirms; nothing is saved automatically.
/// </summary>
public static class RegionSuggest
{
    public const string DefaultLookupUrl = "https://ipinfo.io/country";

    public sealed record Suggestion(string Code, string Source, string? Detail);

    /// <summary>Best offline guess, or ("", "none", null).</summary>
    public static Suggestion Offline(CardServerConfig cfg, string? systemZone)
    {
        var tz = cfg.CustomRooms?.TimeZone?.Trim();
        if (!string.IsNullOrEmpty(tz) && RegionCodes.FromTimeZone(tz) is { Length: > 0 } a) return new(a, "roomTimeZone", tz);
        if (!string.IsNullOrWhiteSpace(systemZone) && RegionCodes.FromTimeZone(systemZone) is { Length: > 0 } b) return new(b, "systemTimeZone", systemZone);
        return new("", "none", null);
    }

    public static string SystemZone()
    {
        try { return TimeZoneInfo.Local.Id; } catch (Exception) { return ""; }
    }

    /// <summary>Reads an ISO-3166 alpha-2 country from a plain-text ("US\n") or JSON ({"country":"US"} /
    /// {"countryCode":"US"} / {"country_code":"US"}) reply.</summary>
    public static string? ParseCountry(string body)
    {
        var t = (body ?? "").Trim();
        if (t.Length == 2 && t.All(char.IsAsciiLetter)) return t.ToUpperInvariant();
        if (!t.StartsWith('{')) return null;
        try
        {
            using var doc = JsonDocument.Parse(t);
            foreach (var name in new[] { "country", "countryCode", "country_code" })
                if (doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    && v.GetString()?.Trim() is { Length: 2 } c && c.All(char.IsAsciiLetter)) return c.ToUpperInvariant();
        }
        catch (JsonException) { }
        return null;
    }

    /// <summary>Operator-clicked lookup. Never throws; on any failure returns an error and the caller falls back to
    /// the offline guess.</summary>
    public static async Task<(string Code, string? Country, string? Error)> LookupAsync(HttpClient http, string? url, CancellationToken ct)
    {
        var u = string.IsNullOrWhiteSpace(url) ? DefaultLookupUrl : url.Trim();
        if (!Uri.TryCreate(u, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0)
            return ("", null, "The lookup address must be an https:// URL.");
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Accept.ParseAdd("text/plain, application/json");
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!res.IsSuccessStatusCode) return ("", null, $"The lookup service answered {(int)res.StatusCode}.");
            var body = await res.Content.ReadAsStringAsync(cts.Token);
            if (body.Length > 4096) body = body[..4096];
            var country = ParseCountry(body);
            if (country is null) return ("", null, "The lookup service's reply had no country.");
            var code = RegionCodes.FromCountry(country);
            return code.Length > 0 ? (code, country, null) : ("", country, $"No region for country {country}; pick one.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ("", null, "The lookup service didn't answer in time."); }
        catch (HttpRequestException ex) { return ("", null, "Can't reach the lookup service: " + ex.Message); }
    }
}
