using Microsoft.Extensions.Options;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Lobbies.Hosting;

/// <summary>
/// [exvs2-lobbies 2026-11-17] Background side of the structured events: runs the card-server gap sweep every 2 s and,
/// when the cabinets use a matchmaker URL, reads that matchmaker's boot id from its public GET /status once a minute so
/// card-server events carry the same match id as the matchmaker's. Nothing here runs on a request.
/// </summary>
public sealed class StructuredEventsService : BackgroundService
{
    private readonly CardServerConfig _cfg;
    private readonly CardEventTracker _tracker;
    private readonly Matchmaker _mm;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<StructuredEventsService> _log;
    private volatile string? _remoteBoot;

    public StructuredEventsService(IOptions<CardServerConfig> options, CardEventTracker tracker, Matchmaker mm,
        IHttpClientFactory http, ILogger<StructuredEventsService> log)
    {
        _cfg = options.Value;
        _tracker = tracker;
        _mm = mm;
        _http = http;
        _log = log;
        var statusUrl = MatchmakerBootId.StatusUrlFor(_cfg.OnlineMatching.MatchUrl);
        _tracker.MatchmakerBoot = statusUrl == null ? () => _mm.BootId : () => _remoteBoot;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!_tracker.Enabled) return;
        var statusUrl = _cfg.StructuredLog.FetchMatchmakerBootId ? MatchmakerBootId.StatusUrlFor(_cfg.OnlineMatching.MatchUrl) : null;
        var nextFetch = DateTime.UtcNow;
        string? lastLogged = null;
        while (!stop.IsCancellationRequested)
        {
            try { _tracker.Sweep(); } catch (Exception) { }
            if (statusUrl != null && DateTime.UtcNow >= nextFetch)
            {
                nextFetch = DateTime.UtcNow.AddSeconds(60);
                try
                {
                    var client = _http.CreateClient("mm-status");
                    client.Timeout = TimeSpan.FromSeconds(5);
                    var boot = MatchmakerBootId.ParseBoot(await client.GetStringAsync(statusUrl, stop));
                    _remoteBoot = boot;
                    if (boot != lastLogged)
                    {
                        lastLogged = boot;
                        _log.LogInformation("Structured events: matchmaker boot id {Boot}", boot ?? "unknown (older matchmaker: events carry the room id only)");
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException || !stop.IsCancellationRequested)
                {
                    _log.LogDebug("Structured events: matchmaker /status not readable: {Error}", e.Message);
                }
            }
            try { await Task.Delay(2000, stop); } catch (OperationCanceledException) { break; }
        }
    }
}
