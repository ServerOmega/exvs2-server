namespace WebUIInfinite.Shared.Dto.Response;

/// <summary>/ui/card/authorize reply. <see cref="ChipId"/> is set only when the access code was correct.</summary>
public class CardAuthorizationResponse : BasicResponse
{
    public string ChipId { get; set; } = string.Empty;
}
