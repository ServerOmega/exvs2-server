using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServerInfinite.LmRelay;

// [exvs2-lobbies 2026-11-18] The LM relay hub's list, as printed by `Exvs2LmStandin.Host relay list-lms --json` /
// `relay seats --json` (exvs2-lm-standin feature/relay-json, format v1). The launcher's LM Seats tab parses the same
// line (Exvs2Launcher.Core.Relay.RelayJson); field names match. The hub never puts codes or IPs in it.

/// <summary>One taken seat: 1-16 (null = cab on a non-standard port), the relay's name and since when.
/// A seat held for a dropped relay has " (reconnecting)" after the name; one kept after a web seat change " (reserved)".</summary>
public sealed record HubSeat(
    [property: JsonPropertyName("seat")] int? Seat,
    [property: JsonPropertyName("relay")] string Relay,
    [property: JsonPropertyName("sinceUtc")] DateTime SinceUtc)
{
    public const string ReconnectingSuffix = " (reconnecting)";
    /// <summary>Kept for that relay after a web seat change until its cab boots (stand-in 0.3.3+).</summary>
    public const string ReservedSuffix = " (reserved)";
    public bool IsReserved => (Relay ?? "").EndsWith(ReservedSuffix, StringComparison.Ordinal);
    public bool IsHeld => IsReserved || (Relay ?? "").EndsWith(ReconnectingSuffix, StringComparison.Ordinal);
    public string RelayName => IsReserved ? Relay[..^ReservedSuffix.Length] : IsHeld ? Relay[..^ReconnectingSuffix.Length] : (Relay ?? "");
}

/// <summary>One LM on the hub.</summary>
public sealed record HubLm(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("cabs")] int Cabs,
    [property: JsonPropertyName("seatsFree")] int SeatsFree,
    [property: JsonPropertyName("maxCabs")] int MaxCabs,
    [property: JsonPropertyName("relays")] int Relays,
    [property: JsonPropertyName("shared")] bool Shared,
    [property: JsonPropertyName("isDefault")] bool IsDefault,
    [property: JsonPropertyName("seats")] IReadOnlyList<HubSeat>? Seats = null,
    // Not printed by the 0.3.2 hub; a newer hub (or an operator file) may mark private LMs. They are never listed.
    [property: JsonPropertyName("private")] bool Private = false)
{
    public IReadOnlyList<HubSeat> SeatList => Seats ?? Array.Empty<HubSeat>();
}

public enum HubError { None, NotConfigured, Auth, Timeout, Unreachable, ProgramMissing, BadOutput, Failed }

/// <summary>One list call. <see cref="Message"/> never holds the hub address, token or codes.</summary>
public sealed record HubListResult(bool Ok, IReadOnlyList<HubLm> Lms, HubError Error, string? Message)
{
    public static HubListResult Fail(HubError e, string message) => new(false, Array.Empty<HubLm>(), e, message);
    public static HubListResult Success(IReadOnlyList<HubLm> lms) => new(true, lms, HubError.None, null);
}

public static class HubJson
{
    private static readonly JsonSerializerOptions Opts = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Parses the hub's one-line JSON (<c>{"v":1,"ok":true,"relayId":..,"lms":[..]}</c>). Banner lines before
    /// it are skipped. A relayId in it is ignored (it is this server's listing name).</summary>
    public static HubListResult Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return HubListResult.Fail(HubError.BadOutput, "no output");
        if (text.Length > 4 * 1024 * 1024) return HubListResult.Fail(HubError.BadOutput, "output too large");
        var trimmed = text.Trim();
        // A pretty-printed file is one JSON document; the CLI prints one line (take the last JSON-looking line).
        var candidate = trimmed.StartsWith('{') && IsJson(trimmed) ? trimmed
            : trimmed.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{'));
        if (candidate is null) return HubListResult.Fail(HubError.BadOutput, "no JSON line");
        try
        {
            using var doc = JsonDocument.Parse(candidate);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return HubListResult.Fail(HubError.BadOutput, "not an object");
            if (!root.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var ver) || ver != 1)
                return HubListResult.Fail(HubError.BadOutput, "unknown format version");
            if (!(root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True))
            {
                var code = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                var err = code switch { "auth" => HubError.Auth, "timeout" => HubError.Timeout, "unreachable" => HubError.Unreachable, _ => HubError.Failed };
                // The hub's message is not passed on (it can name the host); the error kind is enough.
                return HubListResult.Fail(err, code ?? "failed");
            }
            var lms = root.TryGetProperty("lms", out var arr) && arr.ValueKind == JsonValueKind.Array
                ? arr.Deserialize<List<HubLm>>(Opts) ?? new()
                : new List<HubLm>();
            return HubListResult.Success(lms.Where(l => l is not null && !string.IsNullOrWhiteSpace(l.Id)).ToList());
        }
        catch (JsonException) { return HubListResult.Fail(HubError.BadOutput, "unreadable JSON"); }
        catch (InvalidOperationException) { return HubListResult.Fail(HubError.BadOutput, "unexpected JSON"); }
        catch (FormatException) { return HubListResult.Fail(HubError.BadOutput, "unexpected value"); }
    }

    private static bool IsJson(string s)
    {
        try { using var _ = JsonDocument.Parse(s); return true; }
        catch (JsonException) { return false; }
    }
}
