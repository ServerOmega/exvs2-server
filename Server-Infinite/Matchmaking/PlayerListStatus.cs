namespace ServerInfinite.Matchmaking;

/// <summary>
/// [exvs2-lobbies 2026-11-18] Builds <see cref="PlayerListReply"/> at most once per cacheSeconds so GET /players
/// costs one lock per few seconds.
/// </summary>
public sealed class PlayerListStatus
{
    private readonly object _gate = new();
    private readonly Func<double, (Matchmaker.StatusCounts Counts, IReadOnlyList<LiveCabinet> Live)> _live;
    private readonly PlayerPresenceStore _presence;
    private readonly Func<double> _clock;
    private readonly Func<DateTime> _utcNow;
    private readonly string _version;
    private readonly int _cacheSeconds;
    private readonly double _ttl;
    private readonly int _maxPlayers;
    private PlayerListReply? _cached;
    private double _cachedAt;

    public PlayerListStatus(Func<double, (Matchmaker.StatusCounts, IReadOnlyList<LiveCabinet>)> live,
        PlayerPresenceStore presence, Func<double> clock, Func<DateTime>? utcNow = null,
        string? version = null, int cacheSeconds = 5, double ttl = 90, int maxPlayers = 200)
    {
        _live = live;
        _presence = presence;
        _clock = clock;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _version = string.IsNullOrWhiteSpace(version) ? MatchmakerStatus.BuiltInVersion : version.Trim();
        _cacheSeconds = Math.Max(0, cacheSeconds);
        _ttl = ttl > 0 ? ttl : 90;
        _maxPlayers = maxPlayers > 0 ? maxPlayers : 200;
    }

    public PlayerListStatus(Matchmaker mm, PlayerPresenceStore presence, Func<double> clock,
        double onlineWindow, double inMatchWindow, string? version = null, int cacheSeconds = 5,
        double ttl = 90, int maxPlayers = 200)
        : this(now => (mm.GetStatusCounts(now, onlineWindow, inMatchWindow),
                mm.GetLiveCabinets(now, onlineWindow, inMatchWindow)),
            presence, clock, null, version, cacheSeconds, ttl, maxPlayers) { }

    public int CacheSeconds => _cacheSeconds;
    public PlayerPresenceStore Presence => _presence;

    public PlayerListReply Get()
    {
        lock (_gate)
        {
            var now = _clock();
            if (_cached != null && now - _cachedAt < _cacheSeconds) return _cached;
            var (counts, live) = _live(now);
            var at = _utcNow();
            _cached = _presence.Build(counts, live, now, _ttl, _maxPlayers, _version, _cacheSeconds,
                new DateTime(at.Ticks - at.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc));
            _cachedAt = now;
            return _cached;
        }
    }
}
