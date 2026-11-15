using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ServerInfinite.Models.Cards.Team;

[Table("exvs2ob_tag_team_data")]
public class TagTeamData : BaseEntity
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; }
    
    [Required]
    public int CardId { get; set; }
    
    [Required] 
    public string TeamName { get; set; } = string.Empty;
    
    /// <summary>Local partner card id. 0 when the partner lives on another card server.</summary>
    [Required]
    public uint TeammateCardId { get; set; } = 0;

    /// <summary>Partner's globally unique wire pilot id; 0 for a same-server partner (look up TeammateCardId).</summary>
    public uint RemotePartnerPilotId { get; set; } = 0;

    /// <summary>Partner display name when the partner is not a local card.</summary>
    public string RemotePartnerName { get; set; } = string.Empty;

    /// <summary>Shared matchmaker invite code; empty for same-server teams.</summary>
    public string SharedTagCode { get; set; } = string.Empty;

    /// <summary>
    /// UTC timestamp of the last team-cosmetics payload applied from (or pushed to) /tag.
    /// Null until a cross-server settings sync has happened. Used for last-write-wins.
    /// </summary>
    public DateTime? SettingsUpdatedUtc { get; set; }
    
    [Required]
    public int OnlineRankPoint { get; set; } = 0;
    
    [Required]
    public uint BackgroundPartsId { get; set; } = 0;
    
    [Required]
    public uint EffectId { get; set; } = 0;
    
    [Required]
    public uint EmblemId { get; set; } = 0;
    
    [Required]
    public uint SkillPoint { get; set; } = 0;
    
    [Required]
    public uint SkillPointBoost { get; set; } = 0;
    
    [Required]
    public uint BgmId { get; set; } = 0;
    
    [Required]
    public uint NameColorId { get; set; } = 0;

    [Required] 
    public uint BoostRemains { get; set; } = 9999;
    
    public virtual CardProfile CardProfile { get; set; } = null!;
}