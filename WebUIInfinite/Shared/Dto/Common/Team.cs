namespace WebUIInfinite.Shared.Dto.Common;

public class Team
{
    public uint Id { get; set; } = 0;
    public string Name { get; set; } = string.Empty;
    public uint PartnerId { get; set; } = 0;
    public string PartnerName { get; set; } = string.Empty;
    public uint BackgroundPartsId { get; set; } = 0;
    public uint EffectId { get; set; } = 0;
    public uint EmblemId { get; set; } = 0;
    public uint SkillPoint { get; set; } = 0;
    public uint SkillPointBoost { get; set; } = 0;
    public uint BgmId { get; set; } = 0;
    public uint NameColorId { get; set; } = 0;
    public bool OnlineTag { get; set; } = false;

    /// <summary>True when the partner is on another card server (no local card row).</summary>
    public bool IsRemote { get; set; } = false;

    /// <summary>Partner's globally unique wire pilot id (same-server: ServerId * 1_000_000 + local id).</summary>
    public uint PartnerPilotId { get; set; } = 0;

    /// <summary>Shared cross-server partner code; empty for same-server teams.</summary>
    public string SharedTagCode { get; set; } = string.Empty;
}
