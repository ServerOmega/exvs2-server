namespace WebUIInfinite.Shared.Dto.Response;

/// <summary>One row on the operator ban list.</summary>
public class ModerationRowDto
{
    public string Id { get; set; } = "";
    public string Issuer { get; set; } = "";
    public string Scope { get; set; } = "";
    public string Kind { get; set; } = "";
    /// <summary>The card or address when this server has it. Empty for a shared row learned from a peer.</summary>
    public string Subject { get; set; } = "";
    public string Reason { get; set; } = "";
    /// <summary>UTC end for a timeout. Empty for a ban that stays until it is removed.</summary>
    public string? Until { get; set; }
    public bool Ended { get; set; }
    /// <summary>This server issued the row, so Remove clears it directly. Otherwise Remove publishes an unban.</summary>
    public bool Own { get; set; }
    public string Where { get; set; } = "";
}

public class ModerationListResponse
{
    public List<ModerationRowDto> Rows { get; set; } = new();
}
