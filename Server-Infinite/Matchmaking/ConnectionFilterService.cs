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
        if (BarsMeasured && options.Bars.ShowOnPlayerList)
            presence.MeasuredLink = (pilot, now) =>
            {
                if (_presence.PrefsOf(pilot, now, PresenceTtl) is null) return null;
                // [2026-12-10 bars] filter off, bars on: the same measured word and bars, computed for display only
                if (BarsOnly) { var b = BarsStatus(pilot, now); return (b.Shown, b.Bars, b.RttMs); }
                var c = Lookup(pilot, now);
                return (ConnectionFilter.Name(c.Shown), c.Bars, c.RttMs);   // [2026-11-22] shown word, not the filter's; + ping (batch)
            };
    }

    /// <summary>[2026-12-15 player list filter note] The presence store this service reads (see <see cref="PlayerFilterNote"/>).</summary>
    public PlayerPresenceStore Presence => _presence;

    public bool ProbesOn => Options.Enabled && Options.Probe.Enabled;

    /// <summary>[2026-12-10 bars] The link probes run: while the connection filter is on (as before), or, with the filter off,
    /// while bars are shown on the player list (Bars.ShowOnPlayerList, on by default). Filtering still reads probes only
    /// while <see cref="ProbesOn"/>, so measuring bars alone never changes who is matched with whom.</summary>
    public bool ProbesRunning => Options.Probe.Enabled && (Options.Enabled || Options.Bars.ShowOnPlayerList);

    /// <summary>[2026-12-10 bars] GET /players carries connection bars: the probes run and bars are shown on the player list.</summary>
    public bool BarsMeasured => ProbesRunning && Options.Bars.ShowOnPlayerList;

    /// <summary>[2026-12-10 bars] Bars-only mode: the filter is off but the probes run to measure bars for the player list.</summary>
    public bool BarsOnly => BarsMeasured && !ProbesOn;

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
            ChosenMinBars = c.Value.MinBars,   // [2026-12-20 bars + P2P] the raw choice, for the cab-to-cab limit
            NoWiden = Options.AllowNeverWiden && c.Value.NoWiden,
            StrictWired = Options.AllowNeverWiden && c.Value.StrictWired,
            MaxP2pMs = c.Value.MaxP2pMs,   // [2026-12-18 max P2P ping] independent of Enabled; the matchmaker's MaxP2pPing decides
            AvoidLag = c.Value.AvoidLag,   // [2026-12-19 lag separation] independent of Enabled
            // [2026-11-20 player region]
            Region = _presence.RegionOf(pilotId, now, PresenceTtl)?.Region,
            SameRegion = Options.RegionFilter && _presence.RegionOf(pilotId, now, PresenceTtl)?.SameRegion == true,
            // [2026-12-20 VPN tag / filter] from the Client's presence report
            Vpn = _presence.VpnOf(pilotId, now, PresenceTtl).Vpn,
            ExcludeVpn = _presence.VpnOf(pilotId, now, PresenceTtl).ExcludeVpn,
        };
    }

    /// <summary>
    /// Called for each presence report: keeps or issues the pilot's probe session. Returns the session to echo back
    /// (null when probes are off).
    /// </summary>
    public string? BindSession(uint pilotId, string? requested, double now, System.Net.IPAddress? source = null)
    {
        if (!ProbesRunning || pilotId == 0) { _presence.SetProbeSession(pilotId, null); return null; }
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

    /// <summary>[2026-12-10 bars] The card owner's own measured link in bars-only mode (filter off): the shown word, bars and
    /// median RTT. Display only; nothing here feeds the matchmaker.</summary>
    public (string Shown, int Bars, double RttMs) BarsStatus(uint pilotId, double now)
    {
        var c = _presence.PrefsOf(pilotId, now, PresenceTtl);
        if (!BarsOnly || c is null) return ("unknown", 0, 0);
        var st = Probes.Stats(c.Value.ProbeSession, now);
        return (ConnectionFilter.Name(ConnectionFilter.Shown(c.Value.Reported, st.Verdict)), ConnectionFilter.Bars(st, c.Value.Reported, Options.Bars), st.RttMs);
    }
}
