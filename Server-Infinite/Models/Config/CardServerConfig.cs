using System.Text.Json;

namespace ServerInfinite.Models.Config;

public class CardServerConfig
{
    public const string CARD_SERVER_SECTION = "CardServerConfig";
    
    public bool DisableTelop { get; set; } = false;
    public uint MaxReplaySaveSlotPerPlayer { get; set; }

    public GameConfigurations GameConfigurations { get; set; } = new();

    // exvs2-lobbies: online matchmaking (experimental)
    public OnlineMatchingConfigurations OnlineMatching { get; set; } = new();

    // exvs2-lobbies: online tag / partner invites (experimental)
    public OnlineTagConfigurations OnlineTag { get; set; } = new();

    public override string ToString()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
        };
        var jsonString = JsonSerializer.Serialize(this, options);
        return jsonString;
    }
}