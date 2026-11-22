using ServerInfinite.Models.Config;

namespace ServerInfinite.Matchmaking;

/// <summary>Per-pilot connection status for the presence reply and the Client's My card page (no addresses).</summary>
/// <param name="RttMs">[2026-11-20 quality] median RTT to this matchmaker (0 = not measured).</param>
/// <param name="Bars">[2026-11-20 quality] 1–5 connection bars from the probes, 0 = not measured.</param>
public sealed record ConnStatus(string Reported, string Effective, string Pref, string Probe, double JitterMs, double SpikeMs, double LossPercent, int Samples,
    double RttMs = 0, int Bars = 0, int MinBars = 0, bool NoWiden = false, string? Region = null, bool SameRegion = false,
    string? Shown = null);

/// <summary>
/// [exvs2-lobbies 2026-11-20] Joins presence (what the Client reports + the player's filter) with this server's own
/// link probes into the <see cref="PlayerConn"/> the matchmaker filters on.
/// </summary>
public sealed class ConnectionFilterService
{
    private readonly PlayerPresenceStore _presence;
    private readonly Func<double> _clock;
    public ConnectionFilterConfigurations Options { get; }
    public LinkProbeStore Probes { get; }
    public double PresenceTtl { get; init; } = PlayerPresenceStore.DefaultTtl;

    public ConnectionFilterService(PlayerPresenceStore presence, ConnectionFilterConfigurations options, LinkProbeStore? probes = null, Func<double>? clock = null)
    {
        _presence = presence;
        Options = options;
        Probes = probes ?? new LinkProbeStore(options.Probe);
        _clock = clock ?? (() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency);
        // [2026-11-20 quality] GET /players shows the measured word + bars (only while probes run)
        if (ProbesOn && options.Bars.ShowOnPlayerList)
            presence.MeasuredLink = (pilot, now) =>
            {
                if (_presence.PrefsOf(pilot, now, PresenceTtl) is null) return null;
                var c = Lookup(pilot, now);
                return (ConnectionFilter.Name(c.Shown), c.Bars, c.RttMs);   // [2026-11-22] shown word, not the filter's; + ping (batch)
            };
    }

    public bool ProbesOn => Options.Enabled && Options.Probe.Enabled;

    /// <summary>The effective kind and filter of a pilot (unknown / anyone without fresh presence).</summary>
    public PlayerConn Lookup(uint pilotId) => Lookup(pilotId, _clock());

    public PlayerConn Lookup(uint pilotId, double now)
    {
        var c = _presence.PrefsOf(pilotId, now, PresenceTtl);
        if (c is null) return PlayerConn.Default;
        var st = ProbesOn ? Probes.Stats(c.Value.ProbeSession, now) : new LinkStats(0, 0, 0, 0, 0, ProbeVerdict.None);
        var require = Options.RequireVerifiedWired && ProbesOn;
        var bars = ConnectionFilter.Bars(st, c.Value.Reported, Options.Bars);
        return new PlayerConn(ConnectionFilter.Effective(c.Value.Reported, st.Verdict, require), c.Value.Pref)
        {
            ShownKind = ConnectionFilter.Shown(c.Value.Reported, st.Verdict),
            Bars = bars,
            RttMs = bars > 0 ? st.RttMs : null,
            MinBars = Options.Bars.FilterEnabled ? c.Value.MinBars : 0,
            NoWiden = Options.AllowNeverWiden && c.Value.NoWiden,
            StrictWired = Options.AllowNeverWiden && c.Value.StrictWired,
            // [2026-11-20 player region]
            Region = _presence.RegionOf(pilotId, now, PresenceTtl)?.Region,
            SameRegion = Options.RegionFilter && _presence.RegionOf(pilotId, now, PresenceTtl)?.SameRegion == true,
        };
    }

    /// <summary>
    /// Called for each presence report: keeps or issues the pilot's probe session. Returns the session to echo back
    /// (null when probes are off).
    /// </summary>
    public string? BindSession(uint pilotId, string? requested, double now, System.Net.IPAddress? source = null)
    {
        if (!ProbesOn || pilotId == 0) { _presence.SetProbeSession(pilotId, null); return null; }
        var s = Probes.Claim(requested, pilotId, source, now);   // [2026-11-20] per pilot + presence IP
        _presence.SetProbeSession(pilotId, s);
        return s;
    }

    public ConnStatus Status(uint pilotId, double now)
    {
        var c = _presence.ConnOf(pilotId, now, PresenceTtl);
        var st = ProbesOn && c is not null ? Probes.Stats(c.Value.ProbeSession, now) : new LinkStats(0, 0, 0, 0, 0, ProbeVerdict.None);
        var eff = Lookup(pilotId, now);
        return new ConnStatus(ConnectionFilter.Name(c?.Reported ?? LinkKind.Unknown), ConnectionFilter.Name(eff.Kind), ConnectionFilter.Name(eff.Pref),
            ConnectionFilter.Name(st.Verdict), st.JitterMs, st.SpikeMs, st.LossPercent, st.Answered + st.Lost,
            st.RttMs, eff.Bars, eff.MinBars, eff.NoWiden, eff.Region, eff.SameRegion, ConnectionFilter.Name(eff.Shown));
    }
}
