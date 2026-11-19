using System.Text.Json;

namespace ServerInfinite.PlayerList;

/// <summary>
/// [exvs2-lobbies 2026-11-18] The local relay's public link badges (connection + quality only). The file must not
/// hold IPs, RTTs, adapter names, SSIDs or MACs; extra properties are ignored.
/// </summary>
public sealed class RelayLinkStatus
{
    public string Connection { get; set; } = "unknown";
    public string Quality { get; set; } = "unknown";

    public static RelayLinkStatus Read(string? path, TimeSpan? maxAge = null)
    {
        var none = new RelayLinkStatus();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return none;
        try
        {
            var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(path);
            if (maxAge is TimeSpan m && age > m) return none;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;
            return new RelayLinkStatus
            {
                Connection = Matchmaking.PlayerPresenceStore.NormBadge(
                    r.TryGetProperty("connection", out var c) ? c.GetString() : null, "wired", "wifi", "unknown"),
                Quality = Matchmaking.PlayerPresenceStore.NormBadge(
                    r.TryGetProperty("quality", out var q) ? q.GetString() : null, "stable", "unstable", "unknown"),
            };
        }
        catch (Exception)
        {
            return none;
        }
    }
}
