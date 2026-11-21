using Exvs2.Master.Protocol;
using ServerInfinite.LmHubAdmin;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;

namespace ServerInfinite.MasterList;

/// <summary>[exvs2-lobbies 2026-11-19] Live data for master heartbeats: saved settings, /status totals, public LMs.</summary>
public sealed class MasterHeartbeatSource : IMasterHeartbeatSource
{
    private readonly ServerJsonStore _store;
    private readonly CardServerConfig _live;
    private readonly MatchmakerStatus _status;
    private readonly Func<LmHubService> _lms;

    public MasterHeartbeatSource(ServerJsonStore store, CardServerConfig live, MatchmakerStatus status, Func<LmHubService> lms)
    {
        _store = store;
        _live = live;
        _status = status;
        _lms = lms;
    }

    public CardServerConfig Config()
    {
        try { return _store.ReadConfig(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or InvalidOperationException) { return _live; }
    }

    public MatchmakerStatusReply Status() => _status.Get();

    /// <summary>[2026-11-20] Policy only (from the live config the matchmaker started with); nothing per player.</summary>
    public ConnFilterInfo? ConnFilter()
    {
        var c = _live.ConnectionFilter;
        return new ConnFilterInfo
        {
            Enabled = c.Enabled,
            VerifiedWired = c.Enabled && c.RequireVerifiedWired && c.Probe.Enabled,
            WidenAfterSeconds = (int)Math.Clamp(Math.Round(c.WidenAfterSeconds), 0, 3600),
            Bars = c.Enabled && c.Bars.FilterEnabled,
            WidenSteps = c.Steps().Select(x => (int)Math.Clamp(Math.Round(x), 1, 3600)).ToArray(),
            AllowNeverWiden = c.AllowNeverWiden,
            MaxPairRttMs = (int)Math.Clamp(Math.Round(c.MaxPairRttMs), 0, 1000),
        }.Cleaned();
    }

    public IReadOnlyList<LmSummary> PublicLms()
    {
        try
        {
            var v = _lms().View(false);
            return v.Lms.Where(l => l.Enabled && l.Visibility == "public")
                .Select(l => new LmSummary { Id = l.Id, Name = l.Name, MaxCabs = l.MaxCabs, Group = l.Group?.ToString(System.Globalization.CultureInfo.InvariantCulture) })
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return Array.Empty<LmSummary>(); }
    }
}
