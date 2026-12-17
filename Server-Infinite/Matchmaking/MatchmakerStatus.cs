using System.Text.Json.Serialization;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [exvs2-lobbies 2026-11-16] The public GET /status reply. Totals only: never card ids, access codes, chip ids,
/// names, pcb serials, node ids or IP addresses.
/// </summary>
public sealed record MatchmakerStatusReply(
    [property: JsonPropertyName("service")] string Service,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("online")] int Online,
    [property: JsonPropertyName("searching")] int Searching,
    [property: JsonPropertyName("inMatch")] int InMatch,
    [property: JsonPropertyName("matches")] int Matches,
    [property: JsonPropertyName("updatedAt")] DateTime UpdatedAt,
    [property: JsonPropertyName("cacheSeconds")] int CacheSeconds,
    // [exvs2-lobbies 2026-11-17] this run's id (start time, base36): card servers build the shared match id from it
    [property: JsonPropertyName("boot"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Boot = null,
    // [2026-11-20 status] this server's region tag (docs/REGIONS.md), the same as /players and the master list; left out when unset
    [property: JsonPropertyName("region"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Region = null,
    // [2026-11-28] human cabinets in the Class (ranked) partner-recruit queue (world 22). Always present (0 when none).
    [property: JsonPropertyName("searchingClassPartner")] int SearchingClassPartner = 0,
    // Rooms the wait fallback formed after connection-quality limits were set aside. Totals only.
    [property: JsonPropertyName("qualityFallbackRooms")] int QualityFallbackRooms = 0);

/// <summary>
/// [exvs2-lobbies 2026-11-16] Builds <see cref="MatchmakerStatusReply"/> from the matchmaker at most once per
/// <c>cacheSeconds</c> (callers in between get the cached reply), so /status costs one lock per few seconds.
/// </summary>
public sealed class MatchmakerStatus
{
    /// <summary>Matchmaker version reported when Status.Version is empty: "0.7.0+&lt;commit&gt;" (see <see cref="BuildInfo"/>).</summary>
    public static string BuiltInVersion => BuildInfo.Version;
    public const string ServiceName = "exvs2-matchmaking";

    private readonly object _gate = new();
    private readonly Func<double, Matchmaker.StatusCounts> _counts;
    private readonly Func<double> _clock;
    private readonly Func<DateTime> _utcNow;
    private readonly string _version;
    private readonly int _cacheSeconds;
    private MatchmakerStatusReply? _cached;
    private double _cachedAt;

    public MatchmakerStatus(Func<double, Matchmaker.StatusCounts> counts, Func<double> clock, Func<DateTime>? utcNow = null,
        string? version = null, int cacheSeconds = 5)
    {
        _counts = counts;
        _clock = clock;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _version = string.IsNullOrWhiteSpace(version) ? BuiltInVersion : version.Trim();
        _cacheSeconds = Math.Max(0, cacheSeconds);
    }

    public MatchmakerStatus(Matchmaker mm, Func<double> clock, double onlineWindow, double inMatchWindow,
        string? version = null, int cacheSeconds = 5)
        : this(now => mm.GetStatusCounts(now, onlineWindow, inMatchWindow), clock, null, version, cacheSeconds) { }

    public int CacheSeconds => _cacheSeconds;

    /// <summary>Matchmaker boot id served as "boot" (null = omitted).</summary>
    public string? Boot { get; init; }

    /// <summary>[2026-11-20 status] The live RegionCode setting (read per build, so a change in Settings shows at once).</summary>
    public Func<string?>? RegionCode { get; init; }

    private string? Region()
    {
        try { return Exvs2.Master.Protocol.RegionCodes.Clean(RegionCode?.Invoke()) is { Length: > 0 } rc ? rc : null; }
        catch (Exception) { return null; }
    }

    public MatchmakerStatusReply Get()
    {
        lock (_gate)
        {
            var now = _clock();
            if (_cached != null && now - _cachedAt < _cacheSeconds) return _cached;
            var c = _counts(now);
            var at = _utcNow();
            _cached = new MatchmakerStatusReply(ServiceName, _version, c.Online, c.Searching, c.InMatch, c.Matches,
                new DateTime(at.Ticks - at.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc), _cacheSeconds, Boot, Region(),
                c.SearchingClassPartner, c.QualityFallbackRooms);
            _cachedAt = now;
            return _cached;
        }
    }
}
