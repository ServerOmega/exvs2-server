using System.Text.Json.Nodes;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-06 room data] Suit names from this server's own web data (wwwroot/data/MobileSuits.json, the English names),
/// so a Client without an image folder can still name every suit. Read once per file change; capped.
/// </summary>
public static class SuitNameCatalog
{
    private static readonly object Gate = new();
    private static (string Path, DateTime Stamp, Dictionary<string, string> Names)? _cache;
    public const int MaxEntries = 5000;

    public static Dictionary<string, string> Load(string? webRoot)
    {
        if (string.IsNullOrEmpty(webRoot)) return new();
        var path = System.IO.Path.Combine(webRoot, "data", "MobileSuits.json");
        try
        {
            if (!System.IO.File.Exists(path)) return new();
            var stamp = System.IO.File.GetLastWriteTimeUtc(path);
            lock (Gate)
            {
                if (_cache is { } c && c.Path == path && c.Stamp == stamp) return c.Names;
                var names = Parse(System.IO.File.ReadAllText(path));
                _cache = (path, stamp, names);
                return names;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(); }
    }

    public static Dictionary<string, string> Parse(string json)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        JsonNode? root;
        try { root = JsonNode.Parse(json.TrimStart('\uFEFF')); } catch (System.Text.Json.JsonException) { return d; }
        if (root is not JsonArray a) return d;
        foreach (var x in a.OfType<JsonObject>())
        {
            if (d.Count >= MaxEntries) break;
            long id;
            try { id = (long?)(x["Id"] ?? x["ID"]) ?? 0; } catch (Exception) { continue; }
            if (id <= 0 || id > 99_999) continue;
            string? v;
            try { v = (string?)x["Value"]; } catch (Exception) { continue; }
            if (string.IsNullOrWhiteSpace(v) || v == "-") continue;
            var t = new string(v.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
            d[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] = t.Length > 40 ? t[..40] : t;
        }
        return d;
    }
}
