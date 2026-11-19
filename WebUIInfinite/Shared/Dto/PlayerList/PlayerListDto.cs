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
    /// <summary>[2026-11-19] The player's card server program + version ("unknown" from older ones).</summary>
    public string ClientVersion { get; set; } = "unknown";
    /// <summary>[2026-11-19] The player's game version (e.g. "IB-1.13-b106547"; "unknown" from older card servers).</summary>
    public string GameVersion { get; set; } = "unknown";
    /// <summary>[2026-11-19 flair] Grade inside the class, 10 (bottom) .. 1 (top); 0 = not reported.</summary>
    public uint Grade { get; set; }
    /// <summary>[2026-11-19 flair] Default suit (master id); 0 = not reported. Named from the viewer's label table.</summary>
    public uint FavMsId { get; set; }
    /// <summary>[2026-11-19 flair] Badge (master id); 0 = not reported.</summary>
    public uint BadgeId { get; set; }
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
