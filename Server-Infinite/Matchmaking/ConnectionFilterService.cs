using ServerInfinite.Models.Config;

namespace ServerInfinite.Matchmaking;

/// <summary>Per-pilot connection status for the presence reply and the Client's My card page (no addresses).</summary>
public sealed record ConnStatus(string Reported, string Effective, string Pref, string Probe, double JitterMs, double SpikeMs, double LossPercent, int Samples);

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
    }

    public bool ProbesOn => Options.Enabled && Options.Probe.Enabled;

    /// <summary>The effective kind and filter of a pilot (unknown / anyone without fresh presence).</summary>
    public PlayerConn Lookup(uint pilotId) => Lookup(pilotId, _clock());

    public PlayerConn Lookup(uint pilotId, double now)
    {
        var c = _presence.ConnOf(pilotId, now, PresenceTtl);
        if (c is null) return PlayerConn.Default;
        var verdict = ProbesOn ? Probes.Stats(c.Value.ProbeSession, now).Verdict : ProbeVerdict.None;
        var require = Options.RequireVerifiedWired && ProbesOn;
        return new PlayerConn(ConnectionFilter.Effective(c.Value.Reported, verdict, require), c.Value.Pref);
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
            ConnectionFilter.Name(st.Verdict), st.JitterMs, st.SpikeMs, st.LossPercent, st.Answered + st.Lost);
    }
}
