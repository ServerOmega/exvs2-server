using System.Text.Json;
using Exvs2.Master.Protocol;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.MasterList;

/// <summary>
/// Copies and applies ONLY the allowlisted shared config keys on <see cref="CardServerConfig"/> and
/// <see cref="Matchmaker"/>. Local-only settings, secrets, hostnames, ports, credentials, and Relay.ForwardData
/// are never touched.
/// </summary>
public static class SharedConfigApplier
{

    public static void ApplyToMatchmaker(Matchmaker target, CardServerConfig cfg)
    {
        var mm = cfg.OnlineMatching;
        var cf = cfg.ConnectionFilter;
        var nc = cfg.NetcodeCheck;
        var hl = cfg.HookLock;

        target.UpdateConfigLocked(m =>
        {
            m.MinimizeHumanWait = mm.MinimizeHumanWait;
            m.FillAfter = mm.FillAfterSeconds;
            m.FillTimerMode = Matchmaker.ParseFillTimerMode(mm.FillTimerMode);
            m.MaxFillWait = mm.MaxFillWaitSeconds;
            m.InStoreFillAfter = mm.InStoreFillAfterSeconds;
            m.InStoreMaxFillWait = mm.InStoreMaxFillWaitSeconds;
            m.AllowPartial = mm.AllowPartialRooms;
            m.SoftWait = mm.SoftAttributeWaitSeconds;
            m.StaleAfter = Math.Max(3 * Math.Max(1u, mm.PollingIntervalSeconds), mm.StaleAfterSeconds);
            m.MatchFresh = Math.Min(m.StaleAfter, Math.Max(2.0 * Math.Max(1u, mm.PollingIntervalSeconds) + 2, mm.StaleAfterSeconds / 2));

            m.CpuStandIns = mm.CpuStandInSeats;
            m.HumansVsCpu = mm.HumansTeamVsCpu;
            m.LoneTeamVsCpu = mm.LoneTeamVsCpu;
            m.NoCpuPartner = mm.NoCpuPartner;
            m.ContinuePairMode = Matchmaker.ParseContinuePairMode(mm.ContinuePairMode);
            m.ContinuePairSeconds = mm.ContinuePairSeconds;
            m.ContinuePairScope = Matchmaker.ParseContinuePairScope(mm.ContinuePairScope);
            m.ContinuePairAfterCpuSeconds = mm.ContinuePairAfterCpuSeconds;
            m.CpuPartnerCancelSeconds = mm.CpuPartnerCancelSeconds;
            m.PlaceCpuPartnerTeams = mm.PlaceCpuPartnerTeams;
            m.SoloPairVsCpuSeconds = mm.SoloPairVsCpuSeconds;
            m.SoloPairRegroupSeconds = mm.SoloPairRegroupSeconds;
            m.SoloPairReturnWaitSeconds = mm.SoloPairReturnWaitSeconds;
            m.CrossWorldTeamRooms = mm.CrossWorldTeamRooms;
            m.PairNeverCpu = mm.PairNeverCpu;
            m.PairCpuFallbackSeconds = mm.PairCpuFallbackSeconds;
            m.PairPracticeSearch = mm.PairPracticeSearch;
            m.PairPracticeDwellSeconds = mm.PairPracticeDwellSeconds;
            m.ShuffleHoldForMerge = mm.ShuffleHoldForMerge;
            m.ShuffleNextSearchMerge = mm.ShuffleNextSearchMerge;
            m.ShuffleInSessionRecall = mm.ShuffleInSessionRecall;
            m.MixCompletedMatchPriority = mm.MixCompletedMatchPriority;
            m.ClassMergeWhenThin = mm.ClassMergeWhenThin;
            m.ClassMergeAfterSeconds = mm.ClassMergeAfterSeconds;
            m.ClassMergeWidenSeconds = mm.ClassMergeWidenSeconds;
            m.ClassMergeMaxDistance = mm.ClassMergeMaxDistance;
            m.PairHoldMaxSeconds = mm.PairHoldMaxSeconds;
            m.PairCancelQuarantineSeconds = mm.PairCancelQuarantineSeconds;
            m.TeamUpCancelGraceSeconds = mm.TeamUpCancelGraceSeconds;
            m.TeamUpWaitPracticeRoster = mm.TeamUpWaitPracticeRoster;
            m.TeamUpWaitPracticeCpuBattle = mm.TeamUpWaitPracticeCpuBattle;
            m.RematchCooldownSeconds = mm.RematchCooldownSeconds;
            m.FailedPairThreshold = mm.FailedPairThreshold;
            m.FailedPairWindowSeconds = mm.FailedPairWindowSeconds;
            m.FailedPairCooldownSeconds = mm.FailedPairCooldownSeconds;
            m.FailedPairFallbackSeconds = mm.FailedPairFallbackSeconds;
            m.RoomEndTimeoutSeconds = mm.RoomEndTimeoutSeconds;
            m.RoomFailSeconds = mm.RoomFailSeconds;
            m.BenchSeconds = mm.BenchSeconds;
            m.BenchMaxSeconds = mm.BenchMaxSeconds;
            m.BenchStrikes = mm.BenchStrikes;
            m.BenchWindowSeconds = mm.BenchWindowSeconds;
            m.BenchRemoteCabs = mm.BenchRemoteCabs;
            m.CrossRoomReleaseReentries = mm.CrossRoomReleaseReentries;
            m.BenchCountsRelayedRooms = mm.BenchCountsRelayedRooms;
            m.ReleaseRoomOnReentry = mm.ReleaseRoomOnReentry;
            m.DeadSeatReports = mm.DeadSeatReports;
            m.DeadSeatBenchReporters = mm.DeadSeatBenchReporters;
            m.NoShowSeatSeconds = mm.NoShowSeatSeconds;
            m.NoShowRelaySeconds = mm.NoShowRelaySeconds;
            m.RelayUnsupportedRememberSeconds = mm.RelayUnsupportedRememberSeconds;
            m.TeamCrossHoldSeconds = mm.TeamCrossHoldSeconds;
            m.PairReentryHoldSeconds = mm.PairReentryHoldSeconds;

            m.ConnFilterEnabled = cf.Enabled;
            m.ConnFilterWidenAfter = cf.WidenAfterSeconds;
            m.ConnFilterWidenSteps = cf.Steps();
            m.ConnFilterMaxPairRttMs = cf.MaxPairRttMs;
            m.PingTiebreak = cf.PingTiebreak;
            m.PingTiebreakBucketMs = cf.PingTiebreakBucketMs;
            m.PingTiebreakMaxWaitSeconds = cf.PingTiebreakMaxWaitSeconds;
            m.PingAwarePairing = cf.PingAwarePairing;
            m.PingAwareStartMs = cf.PingAwareStartMs;
            m.PingAwareRelaxMsPerSecond = cf.PingAwareRelaxMsPerSecond;
            m.PingAwareMaxMs = cf.PingAwareMaxMs;
            m.PingAwareMaxWaitSeconds = cf.PingAwareMaxWaitSeconds;
            m.PingAwarePeerTtlSeconds = cf.PingAwarePeerTtlSeconds;
            m.PingHardCapMs = cf.PingHardCapMs;
            m.MaxP2pPing = cf.MaxP2pPing;
            m.MaxP2pWidenSteps = cf.MaxP2pSteps();
            m.MaxP2pPastQualityFallback = cf.MaxP2pPingPastQualityFallback;
            m.PeerRttMinSamples = cf.PeerRttMinSamples;
            m.PeerRttMaxAgeSeconds = cf.PeerRttMaxAgeSeconds;
            m.PairSeparateRttMs = cf.PairSeparateRttMs;
            m.PairSeparateMetric = cf.PairSeparateMetric;
            m.PairSeparateCooldownSeconds = cf.PairSeparateCooldownSeconds;
            m.PairSeparateHoldSeconds = cf.PairSeparateHoldSeconds;
            m.PairSeparateAllowAlways = cf.PairSeparateAllowAlways;
            m.QualityFallback = cf.QualityFallback;
            m.QualityFallbackSeconds = cf.QualityFallbackSeconds;

            m.RequireNetcodeActive = nc.RequireNetcodeActive;
            m.RequireFileChecks = nc.RequireFileChecks;
            m.MinClientVersion = ClientVersionGate.IsValidMinimum(nc.MinClientVersion) ? (nc.MinClientVersion ?? "").Trim() : "";
            m.RequireRemoteNetcode = nc.RequireRemoteNetcode;

            m.HookLockEnabled = hl.Enabled;
            m.HookLockIncludeGameDlls = hl.IncludeGameDlls;
        });
    }

    public static CardServerConfig CloneAllowedBaseline(CardServerConfig source)
    {
        var copy = new CardServerConfig();
        CopyAllowedValues(source, copy);
        return copy;
    }

    public static void CopyAllowedValues(CardServerConfig source, CardServerConfig target)
    {
        var sm = source.OnlineMatching;
        var tm = target.OnlineMatching;
        tm.MinimizeHumanWait = sm.MinimizeHumanWait;
        tm.FillAfterSeconds = sm.FillAfterSeconds;
        tm.FillTimerMode = sm.FillTimerMode;
        tm.MaxFillWaitSeconds = sm.MaxFillWaitSeconds;
        tm.InStoreFillAfterSeconds = sm.InStoreFillAfterSeconds;
        tm.InStoreMaxFillWaitSeconds = sm.InStoreMaxFillWaitSeconds;
        tm.AllowPartialRooms = sm.AllowPartialRooms;
        tm.SoftAttributeWaitSeconds = sm.SoftAttributeWaitSeconds;
        tm.StaleAfterSeconds = sm.StaleAfterSeconds;
        tm.CpuStandInSeats = sm.CpuStandInSeats;
        tm.HumansTeamVsCpu = sm.HumansTeamVsCpu;
        tm.LoneTeamVsCpu = sm.LoneTeamVsCpu;
        tm.NoCpuPartner = sm.NoCpuPartner;
        tm.ContinuePairMode = sm.ContinuePairMode;
        tm.ContinuePairSeconds = sm.ContinuePairSeconds;
        tm.ContinuePairScope = sm.ContinuePairScope;
        tm.ContinuePairAfterCpuSeconds = sm.ContinuePairAfterCpuSeconds;
        tm.CpuPartnerCancelSeconds = sm.CpuPartnerCancelSeconds;
        tm.PlaceCpuPartnerTeams = sm.PlaceCpuPartnerTeams;
        tm.SoloPairVsCpuSeconds = sm.SoloPairVsCpuSeconds;
        tm.SoloPairRegroupSeconds = sm.SoloPairRegroupSeconds;
        tm.SoloPairReturnWaitSeconds = sm.SoloPairReturnWaitSeconds;
        tm.CrossWorldTeamRooms = sm.CrossWorldTeamRooms;
        tm.PairNeverCpu = sm.PairNeverCpu;
        tm.PairCpuFallbackSeconds = sm.PairCpuFallbackSeconds;
        tm.PairPracticeSearch = sm.PairPracticeSearch;
        tm.PairPracticeDwellSeconds = sm.PairPracticeDwellSeconds;
        tm.ShuffleHoldForMerge = sm.ShuffleHoldForMerge;
        tm.ShuffleNextSearchMerge = sm.ShuffleNextSearchMerge;
        tm.ShuffleInSessionRecall = sm.ShuffleInSessionRecall;
        tm.MixCompletedMatchPriority = sm.MixCompletedMatchPriority;
        tm.ClassMergeWhenThin = sm.ClassMergeWhenThin;
        tm.ClassMergeAfterSeconds = sm.ClassMergeAfterSeconds;
        tm.ClassMergeWidenSeconds = sm.ClassMergeWidenSeconds;
        tm.ClassMergeMaxDistance = sm.ClassMergeMaxDistance;
        tm.PairHoldMaxSeconds = sm.PairHoldMaxSeconds;
        tm.PairCancelQuarantineSeconds = sm.PairCancelQuarantineSeconds;
        tm.TeamUpCancelGraceSeconds = sm.TeamUpCancelGraceSeconds;
        tm.TeamUpWaitPracticeRoster = sm.TeamUpWaitPracticeRoster;
        tm.TeamUpWaitPracticeCpuBattle = sm.TeamUpWaitPracticeCpuBattle;
        tm.RematchCooldownSeconds = sm.RematchCooldownSeconds;
        tm.FailedPairThreshold = sm.FailedPairThreshold;
        tm.FailedPairWindowSeconds = sm.FailedPairWindowSeconds;
        tm.FailedPairCooldownSeconds = sm.FailedPairCooldownSeconds;
        tm.FailedPairFallbackSeconds = sm.FailedPairFallbackSeconds;
        tm.RoomEndTimeoutSeconds = sm.RoomEndTimeoutSeconds;
        tm.RoomFailSeconds = sm.RoomFailSeconds;
        tm.BenchSeconds = sm.BenchSeconds;
        tm.BenchMaxSeconds = sm.BenchMaxSeconds;
        tm.BenchStrikes = sm.BenchStrikes;
        tm.BenchWindowSeconds = sm.BenchWindowSeconds;
        tm.BenchRemoteCabs = sm.BenchRemoteCabs;
        tm.CrossRoomReleaseReentries = sm.CrossRoomReleaseReentries;
        tm.BenchCountsRelayedRooms = sm.BenchCountsRelayedRooms;
        tm.ReleaseRoomOnReentry = sm.ReleaseRoomOnReentry;
        tm.DeadSeatReports = sm.DeadSeatReports;
        tm.DeadSeatBenchReporters = sm.DeadSeatBenchReporters;
        tm.NoShowSeatSeconds = sm.NoShowSeatSeconds;
        tm.NoShowRelaySeconds = sm.NoShowRelaySeconds;
        tm.RelayUnsupportedRememberSeconds = sm.RelayUnsupportedRememberSeconds;
        tm.TeamCrossHoldSeconds = sm.TeamCrossHoldSeconds;
        tm.PairReentryHoldSeconds = sm.PairReentryHoldSeconds;

        var sc = source.ConnectionFilter;
        var tc = target.ConnectionFilter;
        tc.Enabled = sc.Enabled;
        tc.WidenAfterSeconds = sc.WidenAfterSeconds;
        tc.WidenSteps = sc.WidenSteps?.ToArray();
        tc.MaxPairRttMs = sc.MaxPairRttMs;
        tc.PingTiebreak = sc.PingTiebreak;
        tc.PingTiebreakBucketMs = sc.PingTiebreakBucketMs;
        tc.PingTiebreakMaxWaitSeconds = sc.PingTiebreakMaxWaitSeconds;
        tc.PingAwarePairing = sc.PingAwarePairing;
        tc.PingAwareStartMs = sc.PingAwareStartMs;
        tc.PingAwareRelaxMsPerSecond = sc.PingAwareRelaxMsPerSecond;
        tc.PingAwareMaxMs = sc.PingAwareMaxMs;
        tc.PingAwareMaxWaitSeconds = sc.PingAwareMaxWaitSeconds;
        tc.PingAwarePeerTtlSeconds = sc.PingAwarePeerTtlSeconds;
        tc.PingHardCapMs = sc.PingHardCapMs;
        tc.MaxP2pPing = sc.MaxP2pPing;
        tc.MaxP2pPingWidenSteps = sc.MaxP2pPingWidenSteps?.ToArray();
        tc.MaxP2pPingPastQualityFallback = sc.MaxP2pPingPastQualityFallback;
        tc.PeerRttMinSamples = sc.PeerRttMinSamples;
        tc.PeerRttMaxAgeSeconds = sc.PeerRttMaxAgeSeconds;
        tc.PairSeparateRttMs = sc.PairSeparateRttMs;
        tc.PairSeparateMetric = sc.PairSeparateMetric;
        tc.PairSeparateCooldownSeconds = sc.PairSeparateCooldownSeconds;
        tc.PairSeparateHoldSeconds = sc.PairSeparateHoldSeconds;
        tc.PairSeparateAllowAlways = sc.PairSeparateAllowAlways;
        tc.QualityFallback = sc.QualityFallback;
        tc.QualityFallbackSeconds = sc.QualityFallbackSeconds;

        var sn = source.NetcodeCheck;
        var tn = target.NetcodeCheck;
        tn.RequireNetcodeActive = sn.RequireNetcodeActive;
        tn.RequireFileChecks = sn.RequireFileChecks;
        tn.MinClientVersion = sn.MinClientVersion;
        tn.RequireRemoteNetcode = sn.RequireRemoteNetcode;

        var sh = source.HookLock;
        var th = target.HookLock;
        th.Enabled = sh.Enabled;
        th.IncludeGameDlls = sh.IncludeGameDlls;

        var sb = source.LoadBlackList;
        var tb = target.LoadBlackList;
        tb.ThresholdDelayedRtt = sb.ThresholdDelayedRtt;
        tb.MaxBlacklistNum = sb.MaxBlacklistNum;
        tb.DelayRestrictCondition = sb.DelayRestrictCondition;
        tb.DelayPermitCondition = sb.DelayPermitCondition;
        tb.ThresholdDelayedFrame = sb.ThresholdDelayedFrame;
    }

    public static void ApplySnapshotValues(
        CardServerConfig target,
        IReadOnlyDictionary<string, JsonElement>? rawValues,
        out Dictionary<string, string> applied,
        out List<string> ignored)
    {
        applied = new Dictionary<string, string>(StringComparer.Ordinal);
        ignored = new List<string>();
        if (rawValues is null || rawValues.Count == 0) return;

        foreach (var (rawKey, rawVal) in rawValues)
        {
            if (!SharedConfigCatalog.TryValidate(rawKey, rawVal, out var key, out var val, out _))
            {
                ignored.Add(rawKey);
                continue;
            }
            if (key == "NetcodeCheck.MinClientVersion")
            {
                var sv = val.GetString() ?? "";
                if (!ClientVersionGate.IsValidMinimum(sv))
                {
                    ignored.Add(rawKey);
                    continue;
                }
            }
            if (ApplyOne(target, key, val))
                applied[key] = SharedConfigCatalog.FormatValue(val);
            else
                ignored.Add(rawKey);
        }
    }

    private static bool ApplyOne(CardServerConfig target, string key, JsonElement val)
    {
        var om = target.OnlineMatching;
        var cf = target.ConnectionFilter;
        var nc = target.NetcodeCheck;
        var hl = target.HookLock;
        var bl = target.LoadBlackList;

        switch (key)
        {
            case "OnlineMatching.MinimizeHumanWait": om.MinimizeHumanWait = val.GetBoolean(); return true;
            case "OnlineMatching.FillAfterSeconds": om.FillAfterSeconds = val.GetDouble(); return true;
            case "OnlineMatching.FillTimerMode": om.FillTimerMode = val.GetString() ?? "Rolling"; return true;
            case "OnlineMatching.MaxFillWaitSeconds": om.MaxFillWaitSeconds = val.GetDouble(); return true;
            case "OnlineMatching.InStoreFillAfterSeconds": om.InStoreFillAfterSeconds = val.GetDouble(); return true;
            case "OnlineMatching.InStoreMaxFillWaitSeconds": om.InStoreMaxFillWaitSeconds = val.GetDouble(); return true;
            case "OnlineMatching.AllowPartialRooms": om.AllowPartialRooms = val.GetBoolean(); return true;
            case "OnlineMatching.SoftAttributeWaitSeconds": om.SoftAttributeWaitSeconds = val.GetDouble(); return true;
            case "OnlineMatching.StaleAfterSeconds": om.StaleAfterSeconds = val.GetDouble(); return true;
            case "OnlineMatching.CpuStandInSeats": om.CpuStandInSeats = val.GetBoolean(); return true;
            case "OnlineMatching.HumansTeamVsCpu": om.HumansTeamVsCpu = val.GetBoolean(); return true;
            case "OnlineMatching.LoneTeamVsCpu": om.LoneTeamVsCpu = val.GetBoolean(); return true;
            case "OnlineMatching.NoCpuPartner": om.NoCpuPartner = val.GetBoolean(); return true;
            case "OnlineMatching.ContinuePairMode": om.ContinuePairMode = val.GetString() ?? "VsCpu"; return true;
            case "OnlineMatching.ContinuePairSeconds": om.ContinuePairSeconds = val.GetDouble(); return true;
            case "OnlineMatching.ContinuePairScope": om.ContinuePairScope = val.GetString() ?? "AnyDuo"; return true;
            case "OnlineMatching.ContinuePairAfterCpuSeconds": om.ContinuePairAfterCpuSeconds = val.GetDouble(); return true;
            case "OnlineMatching.CpuPartnerCancelSeconds": om.CpuPartnerCancelSeconds = val.GetDouble(); return true;
            case "OnlineMatching.PlaceCpuPartnerTeams": om.PlaceCpuPartnerTeams = val.GetBoolean(); return true;
            case "OnlineMatching.SoloPairVsCpuSeconds": om.SoloPairVsCpuSeconds = val.GetDouble(); return true;
            case "OnlineMatching.SoloPairRegroupSeconds": om.SoloPairRegroupSeconds = val.GetDouble(); return true;
            case "OnlineMatching.SoloPairReturnWaitSeconds": om.SoloPairReturnWaitSeconds = val.GetDouble(); return true;
            case "OnlineMatching.CrossWorldTeamRooms": om.CrossWorldTeamRooms = val.GetBoolean(); return true;
            case "OnlineMatching.PairNeverCpu": om.PairNeverCpu = val.GetBoolean(); return true;
            case "OnlineMatching.PairCpuFallbackSeconds": om.PairCpuFallbackSeconds = val.GetDouble(); return true;
            case "OnlineMatching.PairPracticeSearch": om.PairPracticeSearch = val.GetBoolean(); return true;
            case "OnlineMatching.PairPracticeDwellSeconds": om.PairPracticeDwellSeconds = val.GetDouble(); return true;
            case "OnlineMatching.ShuffleHoldForMerge": om.ShuffleHoldForMerge = val.GetBoolean(); return true;
            case "OnlineMatching.ShuffleNextSearchMerge": om.ShuffleNextSearchMerge = val.GetBoolean(); return true;
            case "OnlineMatching.ShuffleInSessionRecall": om.ShuffleInSessionRecall = val.GetBoolean(); return true;
            case "OnlineMatching.MixCompletedMatchPriority": om.MixCompletedMatchPriority = val.GetBoolean(); return true;
            case "OnlineMatching.ClassMergeWhenThin": om.ClassMergeWhenThin = val.GetBoolean(); return true;
            case "OnlineMatching.ClassMergeAfterSeconds": om.ClassMergeAfterSeconds = val.GetDouble(); return true;
            case "OnlineMatching.ClassMergeWidenSeconds": om.ClassMergeWidenSeconds = val.GetDouble(); return true;
            case "OnlineMatching.ClassMergeMaxDistance": om.ClassMergeMaxDistance = val.GetInt32(); return true;
            case "OnlineMatching.PairHoldMaxSeconds": om.PairHoldMaxSeconds = val.GetDouble(); return true;
            case "OnlineMatching.PairCancelQuarantineSeconds": om.PairCancelQuarantineSeconds = val.GetDouble(); return true;
            case "OnlineMatching.TeamUpCancelGraceSeconds": om.TeamUpCancelGraceSeconds = val.GetDouble(); return true;
            case "OnlineMatching.TeamUpWaitPracticeRoster": om.TeamUpWaitPracticeRoster = val.GetBoolean(); return true;
            case "OnlineMatching.TeamUpWaitPracticeCpuBattle": om.TeamUpWaitPracticeCpuBattle = val.GetBoolean(); return true;
            case "OnlineMatching.RematchCooldownSeconds": om.RematchCooldownSeconds = val.GetDouble(); return true;
            case "OnlineMatching.FailedPairThreshold": om.FailedPairThreshold = val.GetInt32(); return true;
            case "OnlineMatching.FailedPairWindowSeconds": om.FailedPairWindowSeconds = val.GetDouble(); return true;
            case "OnlineMatching.FailedPairCooldownSeconds": om.FailedPairCooldownSeconds = val.GetDouble(); return true;
            case "OnlineMatching.FailedPairFallbackSeconds": om.FailedPairFallbackSeconds = val.GetDouble(); return true;
            case "OnlineMatching.RoomEndTimeoutSeconds": om.RoomEndTimeoutSeconds = val.GetDouble(); return true;
            case "OnlineMatching.RoomFailSeconds": om.RoomFailSeconds = val.GetDouble(); return true;
            case "OnlineMatching.BenchSeconds": om.BenchSeconds = val.GetDouble(); return true;
            case "OnlineMatching.BenchMaxSeconds": om.BenchMaxSeconds = val.GetDouble(); return true;
            case "OnlineMatching.BenchStrikes": om.BenchStrikes = val.GetInt32(); return true;
            case "OnlineMatching.BenchWindowSeconds": om.BenchWindowSeconds = val.GetDouble(); return true;
            case "OnlineMatching.BenchRemoteCabs": om.BenchRemoteCabs = val.GetBoolean(); return true;
            case "OnlineMatching.CrossRoomReleaseReentries": om.CrossRoomReleaseReentries = val.GetInt32(); return true;
            case "OnlineMatching.BenchCountsRelayedRooms": om.BenchCountsRelayedRooms = val.GetBoolean(); return true;
            case "OnlineMatching.ReleaseRoomOnReentry": om.ReleaseRoomOnReentry = val.GetBoolean(); return true;
            case "OnlineMatching.DeadSeatReports": om.DeadSeatReports = val.GetBoolean(); return true;
            case "OnlineMatching.DeadSeatBenchReporters": om.DeadSeatBenchReporters = val.GetInt32(); return true;
            case "OnlineMatching.NoShowSeatSeconds": om.NoShowSeatSeconds = val.GetDouble(); return true;
            case "OnlineMatching.NoShowRelaySeconds": om.NoShowRelaySeconds = val.GetDouble(); return true;
            case "OnlineMatching.RelayUnsupportedRememberSeconds": om.RelayUnsupportedRememberSeconds = val.GetDouble(); return true;
            case "OnlineMatching.TeamCrossHoldSeconds": om.TeamCrossHoldSeconds = val.GetDouble(); return true;
            case "OnlineMatching.PairReentryHoldSeconds": om.PairReentryHoldSeconds = val.GetDouble(); return true;

            case "ConnectionFilter.Enabled": cf.Enabled = val.GetBoolean(); return true;
            case "ConnectionFilter.WidenAfterSeconds": cf.WidenAfterSeconds = val.GetDouble(); return true;
            case "ConnectionFilter.WidenSteps": cf.WidenSteps = val.EnumerateArray().Select(e => e.GetDouble()).ToArray(); return true;
            case "ConnectionFilter.MaxPairRttMs": cf.MaxPairRttMs = val.GetDouble(); return true;
            case "ConnectionFilter.PingTiebreak": cf.PingTiebreak = val.GetBoolean(); return true;
            case "ConnectionFilter.PingTiebreakBucketMs": cf.PingTiebreakBucketMs = val.GetDouble(); return true;
            case "ConnectionFilter.PingTiebreakMaxWaitSeconds": cf.PingTiebreakMaxWaitSeconds = val.GetDouble(); return true;
            case "ConnectionFilter.PingAwarePairing": cf.PingAwarePairing = val.GetBoolean(); return true;
            case "ConnectionFilter.PingAwareStartMs": cf.PingAwareStartMs = val.GetDouble(); return true;
            case "ConnectionFilter.PingAwareRelaxMsPerSecond": cf.PingAwareRelaxMsPerSecond = val.GetDouble(); return true;
            case "ConnectionFilter.PingAwareMaxMs": cf.PingAwareMaxMs = val.GetDouble(); return true;
            case "ConnectionFilter.PingAwareMaxWaitSeconds": cf.PingAwareMaxWaitSeconds = val.GetDouble(); return true;
            case "ConnectionFilter.PingAwarePeerTtlSeconds": cf.PingAwarePeerTtlSeconds = val.GetDouble(); return true;
            case "ConnectionFilter.PingHardCapMs": cf.PingHardCapMs = val.GetDouble(); return true;
            case "ConnectionFilter.MaxP2pPing": cf.MaxP2pPing = val.GetBoolean(); return true;
            case "ConnectionFilter.MaxP2pPingWidenSteps": cf.MaxP2pPingWidenSteps = val.EnumerateArray().Select(e => e.GetDouble()).ToArray(); return true;
            case "ConnectionFilter.MaxP2pPingPastQualityFallback": cf.MaxP2pPingPastQualityFallback = val.GetBoolean(); return true;
            case "ConnectionFilter.PeerRttMinSamples": cf.PeerRttMinSamples = val.GetInt32(); return true;
            case "ConnectionFilter.PeerRttMaxAgeSeconds": cf.PeerRttMaxAgeSeconds = val.GetDouble(); return true;
            case "ConnectionFilter.PairSeparateRttMs": cf.PairSeparateRttMs = val.GetDouble(); return true;
            case "ConnectionFilter.PairSeparateMetric": cf.PairSeparateMetric = val.GetString() ?? "p50"; return true;
            case "ConnectionFilter.PairSeparateCooldownSeconds": cf.PairSeparateCooldownSeconds = val.GetDouble(); return true;
            case "ConnectionFilter.PairSeparateHoldSeconds": cf.PairSeparateHoldSeconds = val.GetDouble(); return true;
            case "ConnectionFilter.PairSeparateAllowAlways": cf.PairSeparateAllowAlways = val.GetBoolean(); return true;
            case "ConnectionFilter.QualityFallback": cf.QualityFallback = val.GetBoolean(); return true;
            case "ConnectionFilter.QualityFallbackSeconds": cf.QualityFallbackSeconds = val.GetDouble(); return true;

            case "NetcodeCheck.RequireNetcodeActive": nc.RequireNetcodeActive = val.GetBoolean(); return true;
            case "NetcodeCheck.RequireFileChecks": nc.RequireFileChecks = val.GetBoolean(); return true;
            case "NetcodeCheck.MinClientVersion": nc.MinClientVersion = val.GetString() ?? ""; return true;
            case "NetcodeCheck.RequireRemoteNetcode": nc.RequireRemoteNetcode = val.GetBoolean(); return true;

            case "HookLock.Enabled": hl.Enabled = val.GetBoolean(); return true;
            case "HookLock.IncludeGameDlls": hl.IncludeGameDlls = val.GetBoolean(); return true;

            case "LoadBlackList.ThresholdDelayedRtt": bl.ThresholdDelayedRtt = val.GetUInt32(); return true;
            case "LoadBlackList.MaxBlacklistNum": bl.MaxBlacklistNum = val.GetUInt32(); return true;
            case "LoadBlackList.DelayRestrictCondition": bl.DelayRestrictCondition = val.GetUInt32(); return true;
            case "LoadBlackList.DelayPermitCondition": bl.DelayPermitCondition = val.GetUInt32(); return true;
            case "LoadBlackList.ThresholdDelayedFrame": bl.ThresholdDelayedFrame = val.GetUInt32(); return true;

            default: return false;
        }
    }
}
