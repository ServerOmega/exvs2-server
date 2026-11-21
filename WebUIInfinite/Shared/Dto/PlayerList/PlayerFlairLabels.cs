using System.Text.Json;

namespace WebUIInfinite.Shared.Dto.PlayerList;

/// <summary>
/// [exvs2-lobbies 2026-11-19] Names for the player list's flair numbers (favorite suit, badge), from the operator's
/// <c>wwwroot/data/playerlist-labels.json</c>: <c>{"suits":{"1234":"Name"},"badges":{"12":"Name"}}</c>. Text only:
/// no pictures or Bandai art. Unknown ids show as "MS #1234" / "Badge #12". A missing or damaged file = no labels.
/// </summary>
public sealed class PlayerFlairLabels
{
    public const string File = "data/playerlist-labels.json";
    public const int MaxEntries = 5000;
    public const int MaxLabelLength = 40;

    private readonly Dictionary<uint, string> _suits = new();
    private readonly Dictionary<uint, string> _badges = new();

    public static readonly PlayerFlairLabels Empty = new();

    public int SuitCount => _suits.Count;
    public int BadgeCount => _badges.Count;

    /// <summary>Parses the labels file; bad entries are skipped, a bad file gives <see cref="Empty"/>.</summary>
    public static PlayerFlairLabels Parse(string? json)
    {
        var l = new PlayerFlairLabels();
        if (string.IsNullOrWhiteSpace(json) || json.Length > 1024 * 1024) return l;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return l;
            Fill(doc.RootElement, "suits", l._suits);
            Fill(doc.RootElement, "badges", l._badges);
        }
        catch (JsonException) { return new PlayerFlairLabels(); }
        return l;
    }

    private static void Fill(JsonElement root, string name, Dictionary<uint, string> into)
    {
        if (!root.TryGetProperty(name, out var o) || o.ValueKind != JsonValueKind.Object) return;
        foreach (var p in o.EnumerateObject())
        {
            if (into.Count >= MaxEntries) break;
            if (!uint.TryParse(p.Name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) || id == 0) continue;
            if (p.Value.ValueKind != JsonValueKind.String) continue;
            var t = Clean(p.Value.GetString());
            if (t is not null) into[id] = t;
        }
    }

    /// <summary>Control characters removed, trimmed, capped. Null when empty.</summary>
    public static string? Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (t.Length == 0) return null;
        return t.Length > MaxLabelLength ? t[..MaxLabelLength] : t;
    }

    /// <summary>Operator label, else <paramref name="fallback"/> (e.g. the WebUI's own suit table), else "MS #id". "—" for 0.</summary>
    public string Suit(uint id, Func<uint, string?>? fallback = null)
    {
        if (id == 0) return "—";
        if (_suits.TryGetValue(id, out var n)) return n;
        string? f = null;
        try { f = Clean(fallback?.Invoke(id)); } catch (System.Exception) { }
        return f is not null and not "-" ? f : $"MS #{id}";
    }

    /// <summary>Operator label, else "Badge #id". "—" for 0.</summary>
    public string Badge(uint id) => id == 0 ? "—" : _badges.TryGetValue(id, out var n) ? n : $"Badge #{id}";

    /// <summary>"Ace 3", "Extreme", "Class #7"-free: 1..4 only. Grade 10 (bottom) .. 1 (top); "—" without a class.</summary>
    public static string ClassGrade(uint classId, uint grade)
    {
        var c = classId switch { 1 => "Pilot", 2 => "Valiant", 3 => "Ace", 4 => "Extreme", _ => null };
        if (c is null) return "—";
        return grade is >= 1 and <= 10 ? $"{c} {grade}" : c;
    }
}
