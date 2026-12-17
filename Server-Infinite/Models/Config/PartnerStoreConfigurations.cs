namespace ServerInfinite.Models.Config;

/// <summary>
/// [2026-12-16 partner store] Route Battle and partner play for two players at different homes (docs/PARTNER-STORE.md).
/// Off by default. Needs HubPass on (the pair's hub passes name their store) and Relay on (the signaling-only session
/// that sets up the direct path); the hub must have "pairStores" on in its lms.json.
/// </summary>
public class PartnerStoreConfigurations
{
    public bool Enabled { get; set; }
    /// <summary>The LM hub the pairs use. Empty = the Client's own hub setting.</summary>
    public string HubHost { get; set; } = "";
    public int HubPort { get; set; }
    /// <summary>That hub's key fingerprint (what the Client pins). Empty = the Client's own setting.</summary>
    public string HubKeyPin { get; set; } = "";
    /// <summary>How long an ask waits for the other player (the Client asks again every second while it waits).</summary>
    public int AskSeconds { get; set; } = 30;
    /// <summary>How long a pair lasts (5-240).</summary>
    public int PairMinutes { get; set; } = 120;
    /// <summary>A player who picked "Find a Partner" can be matched with someone who asked for them by name.</summary>
    public bool FindMatchesInvites { get; set; }
    /// <summary>Maximum concurrent partner-store pairs (1-512), kept separate from matchmaking Relay.MaxSessions.</summary>
    public int MaxPairs { get; set; } = 128;
}
