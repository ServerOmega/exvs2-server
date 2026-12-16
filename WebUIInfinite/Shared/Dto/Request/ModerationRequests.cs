namespace WebUIInfinite.Shared.Dto.Request;

public class ModerationAddRequest
{
    /// <summary>local (this server only) or master (shared with peered servers).</summary>
    public string Scope { get; set; } = "local";
    /// <summary>card-ban, card-timeout, or ip-ban.</summary>
    public string Kind { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Reason { get; set; } = "";
    /// <summary>Timeout length in minutes. Ignored for a ban.</summary>
    public int Minutes { get; set; }
}

public class ModerationRemoveRequest
{
    public string Issuer { get; set; } = "";
    public string Id { get; set; } = "";
}
