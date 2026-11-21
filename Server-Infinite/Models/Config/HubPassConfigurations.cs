namespace ServerInfinite.Models.Config;

/// <summary>
/// [exvs2-lobbies 2026-11-20 card sign-in] This server signs short-lived "hub passes" for players' cards, so a relay hub
/// that trusts this server lets them in without the shared relay token (docs/LM-HUB.md "Card sign-in"). Off by default.
/// The card proves it holds its own key (derived from the card's access code and chip id on the player's Client); this
/// server never sees the access code. Passes carry only the card's public pass id, this server's id and two times.
/// </summary>
public class HubPassConfigurations
{
    public bool Enabled { get; set; }
    /// <summary>Issuer id in passes (what hubs list as "iss"). Empty = "mm-" + 8 chars of this server's pass key fingerprint.</summary>
    public string IssuerId { get; set; } = "";
    /// <summary>This server's pass signing key (made on first start, owner-only). Under Data/ so deploys keep it.</summary>
    public string KeyFile { get; set; } = "Data/hub-pass/issuer.key";
    /// <summary>Cards that got a pass (first / last time, count; never anything secret). Under Data/.</summary>
    public string CardsFile { get; set; } = "Data/hub-pass/cards.json";
    /// <summary>How long a pass lasts (the Client gets a new one for every hub connection).</summary>
    public int PassMinutes { get; set; } = 15;
    /// <summary>POST /hub/pass per source address.</summary>
    public int RequestsPerMinute { get; set; } = 10;
    public int Burst { get; set; } = 5;
    /// <summary>Cards seen for the first time per source address per day (stops one address minting many cards).</summary>
    public int NewCardsPerIpPerDay { get; set; } = 5;
    /// <summary>Pass ids that never get a pass.</summary>
    public List<string> BannedCards { get; set; } = new();
}
