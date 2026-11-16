using nue.protocol.exvs;
using Riok.Mapperly.Abstractions;
using ServerInfinite.Context.Battle;

namespace ServerInfinite.Mapper.Context;

/// <summary>
/// exvs2-lobbies 2026-11-16: online battle results (SaveVsmOnResult) mapped into the same context as the offline
/// SaveVsmResult so the shared save commands (history, W/L, stats, per-suit tracker, GP/level...) can be reused.
/// The field mapping is the offline mapper's, field for field (the online proto uses the same names).
/// </summary>
[Mapper]
public static partial class VsmOnResultMapper
{
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.Gp) },
        new[] { nameof(BattleResultContext.CommonDomain), nameof(BattleResultContext.CommonDomain.GpIncrement) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.WinFlag) },
        new[] { nameof(BattleResultContext.CommonDomain), nameof(BattleResultContext.CommonDomain.IsWin) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.LevelId) },
        new[] { nameof(BattleResultContext.PlayerLevelDomain), nameof(BattleResultContext.PlayerLevelDomain.LevelIdBefore) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.PlayerLevelId) },
        new[] { nameof(BattleResultContext.PlayerLevelDomain), nameof(BattleResultContext.PlayerLevelDomain.LevelIdAfter) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.LevelExp) },
        new[] { nameof(BattleResultContext.PlayerLevelDomain), nameof(BattleResultContext.PlayerLevelDomain.ExpIncrement) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.PrestigeId) },
        new[] { nameof(BattleResultContext.PlayerLevelDomain), nameof(BattleResultContext.PlayerLevelDomain.PrestigeId) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.GuestNavId) },
        new[] { nameof(BattleResultContext.NaviDomain), nameof(BattleResultContext.NaviDomain.GuestNavId) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.GuestNavFamiliarity) },
        new[] { nameof(BattleResultContext.NaviDomain), nameof(BattleResultContext.NaviDomain.GuestNavFamiliarityIncrement) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.BattleNavId) },
        new[] { nameof(BattleResultContext.NaviDomain), nameof(BattleResultContext.NaviDomain.BattleNavId) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.BattleNavFamiliarity) },
        new[] { nameof(BattleResultContext.NaviDomain), nameof(BattleResultContext.NaviDomain.BattleNavFamiliarityIncrement) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.SkillPointMobileSuitId) },
        new[] { nameof(BattleResultContext.MobileSuitMasteryDomain), nameof(BattleResultContext.MobileSuitMasteryDomain.MasteryMobileSuitId) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.MstMobileSuitId) },
        new[] { nameof(BattleResultContext.MobileSuitMasteryDomain), nameof(BattleResultContext.MobileSuitMasteryDomain.ActualMobileSuitId) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.TagTeamId) },
        new[] { nameof(BattleResultContext.TeamDomain), nameof(BattleResultContext.TeamDomain.TeamId) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.TagSkillPoint) },
        new[] { nameof(BattleResultContext.TeamDomain), nameof(BattleResultContext.TeamDomain.TeamExp) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.PlayedAt) },
        new[] { nameof(BattleResultContext.BattleStatisticDomain), nameof(BattleResultContext.BattleStatisticDomain.PlayedAt) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.VsElapsedTime) },
        new[] { nameof(BattleResultContext.BattleStatisticDomain), nameof(BattleResultContext.BattleStatisticDomain.ElapsedSeconds) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.StageId) },
        new[] { nameof(BattleResultContext.BattleStatisticDomain), nameof(BattleResultContext.BattleStatisticDomain.StageId) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.ResultScore) },
        new[] { nameof(BattleResultContext.BattleStatisticDomain), nameof(BattleResultContext.BattleStatisticDomain.Score) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.ResultOrder) },
        new[] { nameof(BattleResultContext.BattleStatisticDomain), nameof(BattleResultContext.BattleStatisticDomain.ScoreRank) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.GivenDamage) },
        new[] { nameof(BattleResultContext.BattleStatisticDomain), nameof(BattleResultContext.BattleStatisticDomain.TotalGivenDamage) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.TakenDamage) },
        new[] { nameof(BattleResultContext.BattleStatisticDomain), nameof(BattleResultContext.BattleStatisticDomain.TotalTakenDamage) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.ConsecutiveWin) },
        new[] { nameof(BattleResultContext.BattleStatisticDomain), nameof(BattleResultContext.BattleStatisticDomain.ConsecutiveWinCount) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.NoDamageFlag) },
        new[] { nameof(BattleResultContext.BattleStatisticDomain), nameof(BattleResultContext.BattleStatisticDomain.NoDamageFlag) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.BurstGivenDamage) },
        new[] { nameof(BattleResultContext.BattleStatisticDomain), nameof(BattleResultContext.BattleStatisticDomain.TotalExBurstDamage) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.BurstType) },
        new[] { nameof(BattleResultContext.BattleStatisticDomain), nameof(BattleResultContext.BattleStatisticDomain.BurstType) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.Burst) },
        new[] { nameof(BattleResultContext.BattleStatisticDomain), nameof(BattleResultContext.BattleStatisticDomain.BurstCount) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.Overheat) },
        new[] { nameof(BattleResultContext.BattleStatisticDomain), nameof(BattleResultContext.BattleStatisticDomain.OverheatCount) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.ComboGivenDamage) },
        new[] { nameof(BattleResultContext.BattleStatisticDomain), nameof(BattleResultContext.BattleStatisticDomain.ComboGivenDamage) }
    )]
    [MapProperty(
        new[] { nameof(Request.SaveVsmOnResult.PlayResultGroup.SkinId) },
        new[] { nameof(BattleResultContext.BattleStatisticDomain), nameof(BattleResultContext.BattleStatisticDomain.SkinId) }
    )]
    public static partial BattleResultContext ToBattleResultContext(this Request.SaveVsmOnResult.PlayResultGroup resultGroup);
}