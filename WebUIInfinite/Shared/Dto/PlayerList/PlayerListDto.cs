namespace WebUIInfinite.Shared.Dto.PlayerList;

public class PlayerListVisibilityRequest
{
    public string AccessCode { get; set; } = "";
    public string ChipId { get; set; } = "";
    public bool Hidden { get; set; }
}

public class PlayerListVisibilityResponse
{
    public bool Success { get; set; }
    public bool Hidden { get; set; }
    public string? Message { get; set; }
}

/// <summary>One public row from a matchmaker's GET /players (no identifiers).</summary>
public class PlayerListRowDto
{
    public string? Name { get; set; }
    public string State { get; set; } = "";
    public string? Mode { get; set; }
    public string Connection { get; set; } = "unknown";
    public string Quality { get; set; } = "unknown";
    public uint ClassId { get; set; }
}

public class PlayerListResponse
{
    public bool Success { get; set; }
    public string Status { get; set; } = "";
    public string? Message { get; set; }
    public int? Online { get; set; }
    public int? Searching { get; set; }
    public int? InMatch { get; set; }
    public int? Matches { get; set; }
    public bool Truncated { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public List<PlayerListRowDto> Players { get; set; } = new();
}
