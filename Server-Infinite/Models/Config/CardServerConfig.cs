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

    /// <summary>exvs2-lobbies results-hang fix #4 (experimental, off by default): answer SaveVsmToResult (205),
    /// SaveMedal (211), SaveFailedBattleLogOn (225), RegisterOption (306), LoadReplayCard (406) and PreSaveReplay (407)
    /// with minimal Success replies instead of ErrServer "Unhandled case". Nothing is stored.</summary>
    public bool PostMatchStubs { get; set; } = false;

    /// <summary>exvs2-lobbies: log SaveVsmOnResult.network_report (per-cabinet RTT / loss, input delay, pauses), one
    /// line per report. Logging only.</summary>
    public bool LogNetworkReport { get; set; } = true;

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