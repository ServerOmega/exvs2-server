using nue.protocol.exvs;

namespace ServerInfinite.Lobbies;

/// <summary>
/// [exvs2-lobbies 2026-11-17] Card-server side of the structured events. Looks at each game request after it was
/// answered (never changes the reply) and emits card_insert / peer_connect / load_end / battle_start / result_saved /
/// disconnect, plus gap_warning when a cabinet stays in loading or on the results screen too long.
///
/// Per cabinet it remembers the last stage, apply_id and room so later events carry them. The match id comes from
/// <see cref="MatchmakerBoot"/> (the matchmaker's boot id, read from its /status) + the room id the game reports in
/// its result; earlier events carry <c>cab</c> + <c>apply</c>, which the matchmaker's events also carry, so the
/// timeline tool can join them.
/// </summary>
public sealed class CardEventTracker
{
    private sealed class CabState
    {
        public string Stage = "";
        public DateTimeOffset StageAt;
        public uint Apply;
        public ulong Room;
        public string? Match;
        public string? Warned;
    }

    private readonly IEventSink _sink;
    private readonly Func<DateTimeOffset> _now;
    private readonly Dictionary<string, CabState> _cabs = new();
    private readonly object _gate = new();

    public CardEventTracker(IEventSink sink, GapThresholds? gaps = null, Func<DateTimeOffset>? now = null)
    {
        _sink = sink;
        Gaps = gaps ?? new GapThresholds();
        _now = now ?? (() => DateTimeOffset.Now);
    }

    public GapThresholds Gaps { get; }

    /// <summary>Boot id of the matchmaker the cabinets use (null = unknown: events carry room, not match).</summary>
    public Func<string?> MatchmakerBoot { get; set; } = () => null;

    public bool Enabled => _sink.Enabled;

    /// <summary>Call after the reply is built. Never throws.</summary>
    public void Observe(Request? req, Response? resp)
    {
        if (req == null || !_sink.Enabled) return;
        try { ObserveCore(req, resp); }
        catch (Exception) { /* logging only */ }
    }

    private void ObserveCore(Request req, Response? resp)
    {
        var cab = EventIds.Cab(req.PcbSerial);
        if (cab == null) return;
        var now = _now();
        var ok = resp == null || resp.Error == Error.Success;
        List<EventRecord> outEvents = new(3);
        lock (_gate)
        {
            // the other cabs are swept at most once a second (and every 2 s by the hosted service);
            // this cab's own stage is checked now, before this request moves it on
            if ((now - _lastSweep).TotalSeconds >= 1) SweepLocked(now, outEvents);
            if (!_cabs.TryGetValue(cab, out var st))
            {
                if (_cabs.Count > 4096) _cabs.Clear();
                _cabs[cab] = st = new CabState();
            }
            else CheckLocked(cab, st, now, outEvents);
            // any request from the cabinet ends a results-screen wait
            switch (req.Type)
            {
                case MethodType.MthdLoadCard:
                    outEvents.Add(Ev(EventNames.CardInsert, cab, now).With("ok", ok));
                    SetStage(st, "menus", now);
                    break;

                case MethodType.MthdCheckCommunication when req.check_communication is { } cc:
                {
                    st.Apply = cc.ApplyId;
                    st.Room = 0;
                    st.Match = null;
                    var udp = cc.UdpHpResult;
                    var e = Ev(EventNames.PeerConnect, cab, now)
                        .With("apply", cc.ApplyId)
                        .With("ok", udp == UdpHpResultType.UdphpSuccess && cc.FoundPlayerFlag)
                        .With("udp", Name(udp))
                        .With("found", cc.FoundPlayerFlag)
                        .With("try", cc.MatchingTryNum)
                        .With("line", Name(cc.LineType))
                        .With("peers", cc.Players.Count)
                        .With("rtt_max", cc.Players.Count > 0 ? cc.Players.Max(p => p.Rtt) : (uint?)null)
                        .With("nat", cc.stun_result != null ? $"{(int)cc.stun_result.nat_mapping_type}/{(int)cc.stun_result.nat_filtering_type}" : null);
                    // start_date / end_date are the cabinet's own unix seconds: search start -> connection done
                    if (cc.StartDate > 1_600_000_000 && cc.EndDate >= cc.StartDate && cc.EndDate - cc.StartDate < 3600)
                        e.With("search_s", (long)(cc.EndDate - cc.StartDate));
                    outEvents.Add(e);
                    if (udp != UdpHpResultType.UdphpSuccess)
                    {
                        outEvents.Add(Ev(EventNames.Disconnect, cab, now).With("apply", cc.ApplyId)
                            .With("stage", "connect").With("reason", "udp-" + Name(udp)));
                        SetStage(st, "menus", now);
                    }
                    else SetStage(st, "loading", now);
                    break;
                }

                case MethodType.MthdSaveBattleLogOn when req.save_battle_log_on is { } bl:
                {
                    var g = bl.BattleLog;
                    var loadS = st.Stage == "loading" ? (now - st.StageAt).TotalSeconds : (double?)null;
                    outEvents.Add(Ev(EventNames.LoadEnd, cab, now).With("apply", NonZero(st.Apply)).With("load_s", loadS));
                    outEvents.Add(Ev(EventNames.BattleStart, cab, now).With("apply", NonZero(st.Apply))
                        .With("mode", g != null ? Name(g.OnlineMatchingMode) : null)
                        .With("humans", g?.Pilots.Count(p => p.IsHuman))
                        .With("seats", g?.Pilots.Count));
                    SetStage(st, "battle", now);
                    break;
                }

                case MethodType.MthdSaveVsmOnResult when req.save_vsm_on_result is { } r:
                {
                    var res = r.Result;
                    var room = res?.RoomId ?? 0;
                    st.Room = room;
                    st.Match = EventIds.MatchId(MatchmakerBoot(), room);
                    var e = Ev(EventNames.ResultSaved, cab, now)
                        .With("match", st.Match).With("room", NonZero(room)).With("apply", NonZero(st.Apply))
                        .With("ok", ok).With("method", "vsm_on")
                        .With("mode", res != null ? Name(res.OnlineMatchingMode) : null)
                        .With("win", res?.WinFlag)
                        .With("battle_s", res?.VsElapsedTime);
                    var nr = r.NetworkReport;
                    if (nr != null && nr.PcbDatas.Count > 0)
                    {
                        e.With("rtt_max", nr.PcbDatas.Max(p => p.MaxRtt));
                        e.With("loss_max", nr.PcbDatas.Max(p => p.PacketLostRate));
                    }
                    outEvents.Add(e);
                    SetStage(st, "results", now);
                    break;
                }

                case MethodType.MthdSaveVsmResult when req.save_vsm_result is { } r2:
                    outEvents.Add(Ev(EventNames.ResultSaved, cab, now).With("apply", NonZero(st.Apply)).With("ok", ok)
                        .With("method", "vsm").With("win", r2.Result?.WinFlag).With("battle_s", r2.Result?.VsElapsedTime));
                    SetStage(st, "results", now);
                    break;

                case MethodType.MthdSaveFailedBattleLogOn when req.save_failed_battle_log_on is { } f:
                {
                    st.Room = f.RoomId;
                    st.Match = EventIds.MatchId(MatchmakerBoot(), f.RoomId);
                    outEvents.Add(Ev(EventNames.Disconnect, cab, now)
                        .With("match", st.Match).With("room", NonZero(f.RoomId)).With("apply", NonZero(st.Apply))
                        .With("stage", st.Stage.Length > 0 ? st.Stage : null)
                        .With("reason", "failed-battle-log")
                        .With("my_fault", f.MyFaultFlag)
                        .With("mode", Name(f.OnlineMatchingMode)));
                    SetStage(st, "menus", now);
                    break;
                }

                default:
                    if (st.Stage == "results" && !ResultGapTrace.IsResultSave(req.Type))
                        SetStage(st, "menus", now);
                    break;
            }
        }
        foreach (var e in outEvents) _sink.Emit(e);
    }

    /// <summary>Timer tick (every few seconds): gap warnings for cabinets that went silent.</summary>
    public void Sweep()
    {
        if (!_sink.Enabled) return;
        List<EventRecord> outEvents = new();
        lock (_gate) SweepLocked(_now(), outEvents);
        foreach (var e in outEvents) _sink.Emit(e);
    }

    private DateTimeOffset _lastSweep;

    private void SweepLocked(DateTimeOffset now, List<EventRecord> outEvents)
    {
        _lastSweep = now;
        foreach (var (cab, st) in _cabs) CheckLocked(cab, st, now, outEvents);
    }

    private void CheckLocked(string cab, CabState st, DateTimeOffset now, List<EventRecord> outEvents)
    {
        {
            var limit = st.Stage switch
            {
                "loading" => Gaps.LoadingSeconds,
                "battle" => Gaps.BattleSeconds,
                "results" => Gaps.ResultsSeconds,
                _ => 0,
            };
            if (limit <= 0 || st.Warned == st.Stage) return;
            var waited = (now - st.StageAt).TotalSeconds;
            if (waited < limit) return;
            st.Warned = st.Stage;
            outEvents.Add(Ev(EventNames.GapWarning, cab, now)
                .With("match", st.Match).With("room", NonZero(st.Room)).With("apply", NonZero(st.Apply))
                .With("stage", st.Stage).With("waited_s", Math.Round(waited, 1)).With("limit_s", limit)
                .With("after", st.Stage switch { "loading" => EventNames.PeerConnect, "battle" => EventNames.BattleStart, _ => EventNames.ResultSaved }));
        }
    }

    private static void SetStage(CabState st, string stage, DateTimeOffset now)
    {
        st.Stage = stage;
        st.StageAt = now;
        st.Warned = null;
    }

    private static EventRecord Ev(string name, string cab, DateTimeOffset now) =>
        new EventRecord("card", name) { At = now }.With("cab", cab);

    private static uint? NonZero(uint v) => v == 0 ? null : v;
    private static ulong? NonZero(ulong v) => v == 0 ? null : v;

    private static string Name<T>(T v) where T : struct, Enum
    {
        var s = v.ToString();
        // UdphpFailTimeout -> fail-timeout, OmmClass -> class, OnlinetSolo -> solo
        foreach (var p in new[] { "Udphp", "Omm", "Onlinet" })
            if (s.StartsWith(p, StringComparison.Ordinal) && s.Length > p.Length) { s = s[p.Length..]; break; }
        var sb = new System.Text.StringBuilder(s.Length + 4);
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsUpper(s[i]) && i > 0) sb.Append('-');
            sb.Append(char.ToLowerInvariant(s[i]));
        }
        return sb.ToString();
    }
}
