using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.PlayerList;

/// <summary>
/// [exvs2-lobbies 2026-11-18] Remembers cards that just loaded (or otherwise talked to this card server) and
/// heartbeats POST /tag/presence for each one until they go idle. Failures are logged and never break LoadCard.
/// </summary>
public sealed class PresenceSender : IHostedService, IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<int, Seen> _seen = new();
    private readonly IPresenceClient? _client;
    private readonly PlayerListIdentity _identity;
    private readonly PlayerListConfigurations _cfg;
    private readonly string? _matchHost;
    private readonly int _matchPort;
    private readonly ILogger<PresenceSender>? _log;
    private readonly Func<DateTime> _utc;
    private System.Threading.Timer? _timer;

    private sealed class Seen
    {
        public string Name = "";
        public CardFlair Flair = CardFlair.None;
        public DateTime At;
    }

    public PresenceSender(IPresenceClient? client, PlayerListIdentity identity, IOptions<CardServerConfig> options,
        ILogger<PresenceSender>? log = null, Func<DateTime>? utcNow = null)
    {
        _client = client;
        _identity = identity;
        _cfg = options.Value.PlayerList;
        _log = log;
        _utc = utcNow ?? (() => DateTime.UtcNow);
        var match = options.Value.OnlineMatching.MatchUrl ?? "";
        if (Uri.TryCreate(match.Contains("://", StringComparison.Ordinal) ? match : "http://" + match, UriKind.Absolute, out var u)
            && u.Host.Length > 0)
        {
            _matchHost = u.Host;
            _matchPort = u.Port;
        }
    }

    /// <summary>For tests with a fixed config and no options wrapper.</summary>
    public PresenceSender(IPresenceClient? client, PlayerListIdentity identity, PlayerListConfigurations cfg,
        string? matchUrl = null, ILogger<PresenceSender>? log = null, Func<DateTime>? utcNow = null)
        : this(client, identity, Microsoft.Extensions.Options.Options.Create(new CardServerConfig
        {
            PlayerList = cfg,
            OnlineMatching = new OnlineMatchingConfigurations { MatchUrl = matchUrl ?? "" },
        }), log, utcNow) { }

    /// <param name="flair">[2026-11-19] The card's public flair (favorite suit, badge, class/grade), read at LoadCard.
    /// Null keeps what was noted before (e.g. a hide/show toggle from the WebUI).</param>
    public void Note(int cardId, string? name, CardFlair? flair = null)
    {
        if (cardId <= 0 || _client is null) return;
        var clean = TagInviteStore.CleanName(name);
        lock (_gate)
        {
            if (!_seen.TryGetValue(cardId, out var s)) _seen[cardId] = s = new Seen();
            if (clean.Length > 0) s.Name = clean;
            if (flair is not null) s.Flair = flair.Clean();
            s.At = _utc();
        }
        _ = FlushOne(cardId);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var every = TimeSpan.FromSeconds(Math.Max(5, _cfg.HeartbeatSeconds));
        _timer = new System.Threading.Timer(_ => _ = FlushAll(), null, every, every);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Change(Timeout.Infinite, 0);
        return Task.CompletedTask;
    }

    public void Dispose() => _timer?.Dispose();

    public (string Connection, string Quality) Badges()
    {
        var link = RelayLinkStatus.Read(
            string.IsNullOrWhiteSpace(_cfg.RelayStatusFile) ? "relay-link.json" : _cfg.RelayStatusFile,
            TimeSpan.FromSeconds(Math.Max(30, _cfg.PresenceTtlSeconds)));
        var connection = link.Connection != "unknown" ? link.Connection : ConnectionType.DetectTo(_matchHost, _matchPort);
        return (connection, link.Quality);
    }

    private async Task FlushAll()
    {
        List<int> ids;
        var now = _utc();
        var idle = TimeSpan.FromSeconds(Math.Max(30, _cfg.IdleAfterSeconds));
        lock (_gate)
        {
            foreach (var id in _seen.Where(kv => now - kv.Value.At > idle).Select(kv => kv.Key).ToList())
                _seen.Remove(id);
            ids = _seen.Keys.ToList();
        }
        foreach (var id in ids) await FlushOne(id);
    }

    private async Task FlushOne(int cardId)
    {
        if (_client is null) return;
        string name;
        CardFlair flair;
        lock (_gate)
        {
            if (!_seen.TryGetValue(cardId, out var s)) return;
            name = s.Name;
            flair = s.Flair;
        }
        var hidden = _identity.IsHidden(cardId);
        if (hidden) flair = CardFlair.None;   // hidden players are left off the list; send no flair for them at all
        var (connection, quality) = Badges();
        var report = new PresenceReport
        {
            PilotId = PilotId.Wire(cardId),
            Name = name,
            Hidden = hidden,
            Connection = connection,
            Quality = quality,
            // [2026-11-19] version reporting (optional fields; older matchmakers ignore them)
            ClientVersion = BuildInfo.ClientVersion,
            GameVersion = BuildInfo.CleanVersion(_cfg.GameVersion) ?? BuildInfo.DefaultGameVersion,
            // [2026-11-19] flair (optional fields; numbers only, no identifiers)
            ClassId = flair.ClassId,
            Grade = flair.Grade,
            FavMsId = flair.FavMsId,
            BadgeId = flair.BadgeId,
        };
        try { await _client.SendAsync(report); }
        catch (Exception ex)
        {
            _log?.LogDebug("presence for a card was not sent: {Error}", ex.Message);
        }
    }
}
