using System.Text.Json;

namespace ServerInfinite.Lobbies;

/// <summary>[exvs2-lobbies 2026-11-17] Reading the matchmaker's boot id from its public GET /status.</summary>
public static class MatchmakerBootId
{
    /// <summary>http://host:28090/match -> http://host:28090/status. Null for an empty / invalid MatchUrl (in-process matchmaker).</summary>
    public static string? StatusUrlFor(string? matchUrl)
    {
        if (string.IsNullOrWhiteSpace(matchUrl)) return null;
        var s = matchUrl.Trim();
        if (!s.Contains("://")) s = "http://" + s;
        return Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")
            ? new Uri(u, "/status").ToString() : null;
    }

    /// <summary>The "boot" value of a /status reply, or null.</summary>
    public static string? ParseBoot(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("boot", out var b) && b.ValueKind == JsonValueKind.String &&
                   EventIds.IsBootId(b.GetString()) ? b.GetString() : null;
        }
        catch (Exception) { return null; }
    }
}
