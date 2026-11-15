using WebUIInfinite.Shared.Dto.Common;

namespace WebUIInfinite.Shared.Dto.Request;

public class UpsertTeamsRequest : BasicCardRequest
{
    public List<Team> Teams { get; set; } = new();

    /// <summary>
    /// Ids of teams the user deleted in the WebUI since the last save. Needed so deleting a card's LAST team
    /// (Teams empty) is a real delete and not mistaken for "nothing loaded" (fix 2026-11-15).
    /// </summary>
    public List<uint> DeletedTeamIds { get; set; } = new();
}