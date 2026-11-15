using WebUIInfinite.Shared.Dto.Common;

namespace WebUIInfinite.Shared.Dto.Response;

public class TeamResponse
{
    public string DistinctTeamFormationToken { get; set; } = string.Empty;
    public List<Team> Teams { get; set; } = new();

    /// <summary>This card's globally unique wire pilot id, shown in the Teams tab for cross-server setups.</summary>
    public uint YourPilotId { get; set; } = 0;
}
