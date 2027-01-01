// exvs2-lobbies: optional master server shared-config protocol.
// Shared source: compiled into MasterServer and linked into Server-Infinite so both sides share the exact
// same allowlist, validation bounds, wire schema, and canonical hash. No dependencies beyond the BCL.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Exvs2.Master.Protocol;

/// <summary>Versioned shared-config snapshot served by GET /api/v1/shared-config.</summary>
public sealed class SharedConfigSnapshot
{
    public const int CurrentSchemaVersion = 1;

    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    [JsonPropertyName("version")] public long Version { get; set; }
    [JsonPropertyName("hash")] public string Hash { get; set; } = "";
    [JsonPropertyName("updatedAtUtc")] public DateTime? UpdatedAtUtc { get; set; }
    [JsonPropertyName("values")] public Dictionary<string, JsonElement> Values { get; set; } = new(StringComparer.Ordinal);
}

public enum SharedConfigValueKind
{
    Bool,
    Int,
    UInt,
    Double,
    String,
    DoubleArray,
}

public sealed record SharedConfigKeySpec(
    string Key,
    string Section,
    SharedConfigValueKind Kind,
    double Min = 0,
    double Max = 0,
    string[]? AllowedValues = null,
    int MaxLength = 0,
    int MaxArrayLength = 0);

/// <summary>
/// Explicit allowlist of shared matchmaking / gameplay / connection-filter / netcode-policy settings that a master
/// server may distribute to subscribing matchmakers. Per-server identity, credentials, secrets, hostnames, ports,
/// bind IPs, file paths, local bans, auto-update, and Relay.ForwardData are strictly excluded by design.
/// </summary>
public static class SharedConfigCatalog
{
    public const string Path = "/api/v1/shared-config";

    private static readonly SharedConfigKeySpec[] Specs =
    {
        // OnlineMatching: queue, fill timers, pairing, bench & room rules
        Bool("OnlineMatching.MinimizeHumanWait", "OnlineMatching"),
        Double("OnlineMatching.FillAfterSeconds", "OnlineMatching", 0, 300),
        EnumStr("OnlineMatching.FillTimerMode", "OnlineMatching", "Rolling", "FromFirst"),
        Double("OnlineMatching.MaxFillWaitSeconds", "OnlineMatching", 0, 600),
        Double("OnlineMatching.InStoreFillAfterSeconds", "OnlineMatching", 0, 300),
        Double("OnlineMatching.InStoreMaxFillWaitSeconds", "OnlineMatching", 0, 600),
        Bool("OnlineMatching.AllowPartialRooms", "OnlineMatching"),
        Double("OnlineMatching.SoftAttributeWaitSeconds", "OnlineMatching", 0, 300),
        Double("OnlineMatching.StaleAfterSeconds", "OnlineMatching", 5, 300),
        Bool("OnlineMatching.CpuStandInSeats", "OnlineMatching"),
        Bool("OnlineMatching.HumansTeamVsCpu", "OnlineMatching"),
        Bool("OnlineMatching.LoneTeamVsCpu", "OnlineMatching"),
        Bool("OnlineMatching.NoCpuPartner", "OnlineMatching"),
        EnumStr("OnlineMatching.ContinuePairMode", "OnlineMatching", "Off", "Cancel", "VsCpu"),
        Double("OnlineMatching.ContinuePairSeconds", "OnlineMatching", 0, 300),
        EnumStr("OnlineMatching.ContinuePairScope", "OnlineMatching", "AnyDuo", "Teammates"),
        Double("OnlineMatching.ContinuePairAfterCpuSeconds", "OnlineMatching", -1, 300),
        Double("OnlineMatching.CpuPartnerCancelSeconds", "OnlineMatching", 0, 300),
        Bool("OnlineMatching.PlaceCpuPartnerTeams", "OnlineMatching"),
        Double("OnlineMatching.SoloPairVsCpuSeconds", "OnlineMatching", 0, 300),
        Double("OnlineMatching.SoloPairRegroupSeconds", "OnlineMatching", 0, 600),
        Double("OnlineMatching.SoloPairReturnWaitSeconds", "OnlineMatching", 0, 600),
        Bool("OnlineMatching.CrossWorldTeamRooms", "OnlineMatching"),
        Bool("OnlineMatching.PairNeverCpu", "OnlineMatching"),
        Double("OnlineMatching.PairCpuFallbackSeconds", "OnlineMatching", -1, 600),
        Bool("OnlineMatching.PairPracticeSearch", "OnlineMatching"),
        Double("OnlineMatching.PairPracticeDwellSeconds", "OnlineMatching", 0, 300),
        Bool("OnlineMatching.ShuffleHoldForMerge", "OnlineMatching"),
        Bool("OnlineMatching.ShuffleNextSearchMerge", "OnlineMatching"),
        Bool("OnlineMatching.ShuffleInSessionRecall", "OnlineMatching"),
        Bool("OnlineMatching.MixCompletedMatchPriority", "OnlineMatching"),
        Bool("OnlineMatching.ClassMergeWhenThin", "OnlineMatching"),
        Double("OnlineMatching.ClassMergeAfterSeconds", "OnlineMatching", 0, 300),
        Double("OnlineMatching.ClassMergeWidenSeconds", "OnlineMatching", 0, 300),
        Int("OnlineMatching.ClassMergeMaxDistance", "OnlineMatching", 0, 10),
        Double("OnlineMatching.PairHoldMaxSeconds", "OnlineMatching", 0, 300),
        Double("OnlineMatching.PairCancelQuarantineSeconds", "OnlineMatching", 0, 1800),
        Double("OnlineMatching.TeamUpCancelGraceSeconds", "OnlineMatching", 0, 300),
        Bool("OnlineMatching.TeamUpWaitPracticeRoster", "OnlineMatching"),
        Bool("OnlineMatching.TeamUpWaitPracticeCpuBattle", "OnlineMatching"),
        Double("OnlineMatching.RematchCooldownSeconds", "OnlineMatching", 0, 600),
        Int("OnlineMatching.FailedPairThreshold", "OnlineMatching", 0, 20),
        Double("OnlineMatching.FailedPairWindowSeconds", "OnlineMatching", 0, 7200),
        Double("OnlineMatching.FailedPairCooldownSeconds", "OnlineMatching", 0, 7200),
        Double("OnlineMatching.FailedPairFallbackSeconds", "OnlineMatching", 0, 600),
        Double("OnlineMatching.RoomEndTimeoutSeconds", "OnlineMatching", 30, 3600),
        Double("OnlineMatching.RoomFailSeconds", "OnlineMatching", 5, 600),
        Double("OnlineMatching.BenchSeconds", "OnlineMatching", 0, 600),
        Double("OnlineMatching.BenchMaxSeconds", "OnlineMatching", 0, 1800),
        Int("OnlineMatching.BenchStrikes", "OnlineMatching", 0, 20),
        Double("OnlineMatching.BenchWindowSeconds", "OnlineMatching", 0, 7200),
        Bool("OnlineMatching.BenchRemoteCabs", "OnlineMatching"),
        Int("OnlineMatching.CrossRoomReleaseReentries", "OnlineMatching", 0, 20),
        Bool("OnlineMatching.BenchCountsRelayedRooms", "OnlineMatching"),
        Bool("OnlineMatching.ReleaseRoomOnReentry", "OnlineMatching"),
        Bool("OnlineMatching.DeadSeatReports", "OnlineMatching"),
        Int("OnlineMatching.DeadSeatBenchReporters", "OnlineMatching", 1, 4),
        Double("OnlineMatching.NoShowSeatSeconds", "OnlineMatching", 0, 120),
        Double("OnlineMatching.NoShowRelaySeconds", "OnlineMatching", 0, 120),
        Double("OnlineMatching.RelayUnsupportedRememberSeconds", "OnlineMatching", 0, 7200),
        Double("OnlineMatching.TeamCrossHoldSeconds", "OnlineMatching", 0, 300),
        Double("OnlineMatching.PairReentryHoldSeconds", "OnlineMatching", 0, 120),

        // ConnectionFilter: connection quality, ping tiebreak, ping-aware pairing, quality fallback
        Bool("ConnectionFilter.Enabled", "ConnectionFilter"),
        Double("ConnectionFilter.WidenAfterSeconds", "ConnectionFilter", 0, 3600),
        DoubleArray("ConnectionFilter.WidenSteps", "ConnectionFilter", 0, 3600, 4),
        Double("ConnectionFilter.MaxPairRttMs", "ConnectionFilter", 0, 2000),
        Bool("ConnectionFilter.PingTiebreak", "ConnectionFilter"),
        Double("ConnectionFilter.PingTiebreakBucketMs", "ConnectionFilter", 0, 500),
        Double("ConnectionFilter.PingTiebreakMaxWaitSeconds", "ConnectionFilter", 0, 600),
        Bool("ConnectionFilter.PingAwarePairing", "ConnectionFilter"),
        Double("ConnectionFilter.PingAwareStartMs", "ConnectionFilter", 0, 1000),
        Double("ConnectionFilter.PingAwareRelaxMsPerSecond", "ConnectionFilter", 0, 100),
        Double("ConnectionFilter.PingAwareMaxMs", "ConnectionFilter", 0, 2000),
        Double("ConnectionFilter.PingAwareMaxWaitSeconds", "ConnectionFilter", 0, 600),
        Double("ConnectionFilter.PingAwarePeerTtlSeconds", "ConnectionFilter", 0, 86400),
        Double("ConnectionFilter.PingHardCapMs", "ConnectionFilter", 0, 2000),
        Bool("ConnectionFilter.MaxP2pPing", "ConnectionFilter"),
        DoubleArray("ConnectionFilter.MaxP2pPingWidenSteps", "ConnectionFilter", 0, 600, 4),
        Bool("ConnectionFilter.MaxP2pPingPastQualityFallback", "ConnectionFilter"),
        Int("ConnectionFilter.PeerRttMinSamples", "ConnectionFilter", 1, 100000),
        Double("ConnectionFilter.PeerRttMaxAgeSeconds", "ConnectionFilter", 0, 3600),
        Double("ConnectionFilter.PairSeparateRttMs", "ConnectionFilter", 0, 2000),
        Str("ConnectionFilter.PairSeparateMetric", "ConnectionFilter", 8),
        Double("ConnectionFilter.PairSeparateCooldownSeconds", "ConnectionFilter", 0, 86400),
        Double("ConnectionFilter.PairSeparateHoldSeconds", "ConnectionFilter", 0, 150),
        Bool("ConnectionFilter.PairSeparateAllowAlways", "ConnectionFilter"),
        Bool("ConnectionFilter.QualityFallback", "ConnectionFilter"),
        Double("ConnectionFilter.QualityFallbackSeconds", "ConnectionFilter", 0, 600),

        // NetcodeCheck: netcode & minimum client version policy
        Bool("NetcodeCheck.RequireNetcodeActive", "NetcodeCheck"),
        Bool("NetcodeCheck.RequireFileChecks", "NetcodeCheck"),
        Str("NetcodeCheck.MinClientVersion", "NetcodeCheck", 32),
        Bool("NetcodeCheck.RequireRemoteNetcode", "NetcodeCheck"),

        // HookLock: hook DLL lock policy
        Bool("HookLock.Enabled", "HookLock"),
        Bool("HookLock.IncludeGameDlls", "HookLock"),

        // LoadBlackList: game online-match quality limits
        UInt("LoadBlackList.ThresholdDelayedRtt", "LoadBlackList", 50, 2000),
        UInt("LoadBlackList.MaxBlacklistNum", "LoadBlackList", 0, 100),
        UInt("LoadBlackList.DelayRestrictCondition", "LoadBlackList", 50, 2000),
        UInt("LoadBlackList.DelayPermitCondition", "LoadBlackList", 50, 2000),
        UInt("LoadBlackList.ThresholdDelayedFrame", "LoadBlackList", 1, 60),
    };

    private static readonly Dictionary<string, SharedConfigKeySpec> ByKey =
        Specs.ToDictionary(s => s.Key, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<SharedConfigKeySpec> All => Specs;

    public static bool IsAllowed(string? key) => !string.IsNullOrWhiteSpace(key) && ByKey.ContainsKey(key.Trim());

    public static bool TryGetSpec(string? key, out SharedConfigKeySpec spec)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            spec = null!;
            return false;
        }
        return ByKey.TryGetValue(key.Trim(), out spec!);
    }

    public static bool TryValidate(string? key, JsonElement raw, out string canonicalKey, out JsonElement normalized, out string? error)
    {
        canonicalKey = "";
        normalized = default;
        error = null;

        if (!TryGetSpec(key, out var spec))
        {
            error = $"Key '{key}' is not in the shared-config allowlist.";
            return false;
        }

        canonicalKey = spec.Key;
        switch (spec.Kind)
        {
            case SharedConfigValueKind.Bool:
                if (raw.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = $"{spec.Key} must be a boolean.";
                    return false;
                }
                normalized = JsonSerializer.SerializeToElement(raw.GetBoolean());
                return true;

            case SharedConfigValueKind.Int:
                if (raw.ValueKind != JsonValueKind.Number || !raw.TryGetInt32(out var iv))
                {
                    error = $"{spec.Key} must be an integer.";
                    return false;
                }
                if (iv < spec.Min || iv > spec.Max)
                {
                    error = $"{spec.Key} must be between {(int)spec.Min} and {(int)spec.Max}.";
                    return false;
                }
                normalized = JsonSerializer.SerializeToElement(iv);
                return true;

            case SharedConfigValueKind.UInt:
                if (raw.ValueKind != JsonValueKind.Number || !raw.TryGetUInt32(out var uv))
                {
                    error = $"{spec.Key} must be a non-negative integer.";
                    return false;
                }
                if (uv < spec.Min || uv > spec.Max)
                {
                    error = $"{spec.Key} must be between {(uint)spec.Min} and {(uint)spec.Max}.";
                    return false;
                }
                normalized = JsonSerializer.SerializeToElement(uv);
                return true;

            case SharedConfigValueKind.Double:
                if (raw.ValueKind != JsonValueKind.Number || !raw.TryGetDouble(out var dv) || !double.IsFinite(dv))
                {
                    error = $"{spec.Key} must be a finite number.";
                    return false;
                }
                if (dv < spec.Min || dv > spec.Max)
                {
                    error = $"{spec.Key} must be between {spec.Min.ToString(CultureInfo.InvariantCulture)} and {spec.Max.ToString(CultureInfo.InvariantCulture)}.";
                    return false;
                }
                normalized = JsonSerializer.SerializeToElement(dv);
                return true;

            case SharedConfigValueKind.String:
                if (raw.ValueKind != JsonValueKind.String)
                {
                    error = $"{spec.Key} must be a string.";
                    return false;
                }
                var sv = (raw.GetString() ?? "").Trim();
                if (spec.MaxLength > 0 && sv.Length > spec.MaxLength)
                {
                    error = $"{spec.Key} exceeds max length of {spec.MaxLength}.";
                    return false;
                }
                if (spec.AllowedValues is { Length: > 0 })
                {
                    var match = spec.AllowedValues.FirstOrDefault(a => string.Equals(a, sv, StringComparison.OrdinalIgnoreCase));
                    if (match is null)
                    {
                        error = $"{spec.Key} must be one of: {string.Join(", ", spec.AllowedValues)}.";
                        return false;
                    }
                    sv = match;
                }
                else if (string.Equals(spec.Key, "NetcodeCheck.MinClientVersion", StringComparison.Ordinal))
                {
                    if (!IsSafeVersionString(sv))
                    {
                        error = $"{spec.Key} contains invalid characters.";
                        return false;
                    }
                }
                normalized = JsonSerializer.SerializeToElement(sv);
                return true;

            case SharedConfigValueKind.DoubleArray:
                if (raw.ValueKind != JsonValueKind.Array)
                {
                    error = $"{spec.Key} must be an array of numbers.";
                    return false;
                }
                var items = new List<double>();
                foreach (var el in raw.EnumerateArray())
                {
                    if (items.Count >= spec.MaxArrayLength)
                    {
                        error = $"{spec.Key} may contain at most {spec.MaxArrayLength} items.";
                        return false;
                    }
                    if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out var item) || !double.IsFinite(item))
                    {
                        error = $"{spec.Key} items must be finite numbers.";
                        return false;
                    }
                    if (item < spec.Min || item > spec.Max)
                    {
                        error = $"{spec.Key} items must be between {spec.Min.ToString(CultureInfo.InvariantCulture)} and {spec.Max.ToString(CultureInfo.InvariantCulture)}.";
                        return false;
                    }
                    items.Add(item);
                }
                normalized = JsonSerializer.SerializeToElement(items.ToArray());
                return true;

            default:
                error = $"Unsupported key kind for {spec.Key}.";
                return false;
        }
    }

    public static SortedDictionary<string, JsonElement> FilterAndValidate(
        IDictionary<string, JsonElement>? raw,
        out List<string> rejected)
    {
        var clean = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        rejected = new List<string>();
        if (raw is null) return clean;
        foreach (var (k, v) in raw)
        {
            if (TryValidate(k, v, out var canonical, out var normalized, out _))
                clean[canonical] = normalized;
            else
                rejected.Add(k);
        }
        return clean;
    }

    public static string ComputeHash(IReadOnlyDictionary<string, JsonElement> canonicalValues)
    {
        var sorted = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (k, v) in canonicalValues) sorted[k] = v;
        var json = JsonSerializer.Serialize(sorted);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static string FormatValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Array => "[" + string.Join(", ", value.EnumerateArray().Select(e => e.ToString())) + "]",
        _ => value.ToString(),
    };

    private static bool IsSafeVersionString(string s)
    {
        if (s.Length == 0) return true;
        foreach (var ch in s)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' or '+'))
                return false;
        }
        return true;
    }

    private static SharedConfigKeySpec Bool(string key, string section) => new(key, section, SharedConfigValueKind.Bool);
    private static SharedConfigKeySpec Int(string key, string section, int min, int max) => new(key, section, SharedConfigValueKind.Int, min, max);
    private static SharedConfigKeySpec UInt(string key, string section, uint min, uint max) => new(key, section, SharedConfigValueKind.UInt, min, max);
    private static SharedConfigKeySpec Double(string key, string section, double min, double max) => new(key, section, SharedConfigValueKind.Double, min, max);
    private static SharedConfigKeySpec EnumStr(string key, string section, params string[] allowed) => new(key, section, SharedConfigValueKind.String, AllowedValues: allowed, MaxLength: 32);
    private static SharedConfigKeySpec Str(string key, string section, int maxLen) => new(key, section, SharedConfigValueKind.String, MaxLength: maxLen);
    private static SharedConfigKeySpec DoubleArray(string key, string section, double min, double max, int maxLen) => new(key, section, SharedConfigValueKind.DoubleArray, min, max, MaxArrayLength: maxLen);
}
