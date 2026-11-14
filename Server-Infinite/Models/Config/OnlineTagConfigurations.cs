namespace ServerInfinite.Models.Config;

/// <summary>
/// [exvs2-lobbies / EXPERIMENTAL, untested with the real game] Online tag (play with a specific partner from another
/// shop), analysis/partner-invites.md. A tag team is created in the WebUI (partner's user id + invitation code); the
/// card server then lists it in LoadCard.MobileUserGroup.tag_teams (36), the cabinet offers it under online tag and
/// both cabinets search MMS world 5 with pair key = min(own pilot id, partner_id).
/// </summary>
public class OnlineTagConfigurations
{
    /// <summary>Send the card's tag teams in LoadCard.MobileUserGroup.tag_teams (field 36).</summary>
    public bool SendTagTeams { get; set; } = true;

    /// <summary>
    /// TagTeamGroup.tag_status (required field, meaning unknown). 0 first (static analysis, partner-invites.md 6 Step A);
    /// if the online-tag list stays empty in the game, try 1.
    /// </summary>
    public uint TagStatus { get; set; } = 0;

    /// <summary>Max teams per card in the list (the WebUI allows 20 per leader).</summary>
    public int MaxTeams { get; set; } = 20;

    /// <summary>
    /// The partner's invitation code works once: after a team is created with it, the partner gets a new code
    /// (shown in their WebUI). false = upstream behaviour (the code never changes).
    /// </summary>
    public bool OneTimeInviteCode { get; set; } = true;
}
