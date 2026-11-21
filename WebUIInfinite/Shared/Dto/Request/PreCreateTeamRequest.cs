namespace WebUIInfinite.Shared.Dto.Request;

public class PreCreateTeamRequest : BasicCardRequest
{
    public uint PartnerCardId { get; set; } = 0;
    /// <summary>exvs2-lobbies: the partner's invitation code (DistinctTeamFormationToken), checked by the server.</summary>
    public string PartnerToken { get; set; } = string.Empty;
}