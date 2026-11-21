namespace WebUIInfinite.Shared.Dto.Response;

public class BareboneCardProfile
{
    public int CardId { get; set; } = 0;
    public string UserName { get; set; } = string.Empty;
    /// <summary>Full chip id. Security hardening 2026-11-15: empty in the public card list (/ui/card/getAll);
    /// only returned after the access code is checked (/ui/card/authorize) or by /ui/card/getBy/{accessCode}.</summary>
    public string ChipId { get; set; } = string.Empty;

    /// <summary>Masked chip id for the card list ("************1234").</summary>
    public string ChipIdHint { get; set; } = string.Empty;
}