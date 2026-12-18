using System.Text.Json;

namespace ServerInfinite.Models.Config;

public class CardServerConfig
{
    public const string CARD_SERVER_SECTION = "CardServerConfig";
    
    public bool DisableTelop { get; set; } = false;
    public uint MaxReplaySaveSlotPerPlayer { get; set; }

    public GameConfigurations GameConfigurations { get; set; } = new();

    /// <summary>Which card server answers the cabinets (Legacy by default). docs/CARD-ENGINE.md</summary>
    public CardEngineConfigurations CardEngine { get; set; } = new();

    // exvs2-lobbies: online matchmaking (experimental)
    public OnlineMatchingConfigurations OnlineMatching { get; set; } = new();

    /// <summary>exvs2-lobbies results-hang fix #4 (experimental, off by default): answer SaveVsmToResult (205),
    /// SaveMedal (211), SaveFailedBattleLogOn (225), RegisterOption (306), LoadReplayCard (406) and PreSaveReplay (407)
    /// with minimal Success replies instead of ErrServer "Unhandled case". Nothing is stored.</summary>
    public bool PostMatchStubs { get; set; } = false;

    /// <summary>exvs2-lobbies: log SaveVsmOnResult.network_report (per-cabinet RTT / loss, input delay, pauses), one
    /// line per report. Logging only.</summary>
    public bool LogNetworkReport { get; set; } = true;

    /// <summary>exvs2-lobbies results-hang draft (analysis/results-hang-sim.md section 5, EXPERIMENTAL, 0 = off):
    /// deadline in ms (500-9000) for post-match saves (200/201/203/204/207/220/221/223/224). A save not finished in time
    /// gets an immediate Success with an empty body; the handler still finishes in the background.</summary>
    public int PostMatchWatchdogMs { get; set; } = 0;

    /// <summary>exvs2-lobbies: mask AccessCode / ChipId / SessionId / Token values in the "Request is" dump. Logging only.</summary>
    public bool MaskCardSecretsInLog { get; set; } = true;

    /// <summary>exvs2-lobbies: RESULT-SAVE / RESULT-WAIT / RESULT-GAP lines that time each cabinet's results screen from
    /// its result save to its next request (Lobbies/ResultGapTrace.cs). Logging only.</summary>
    public bool LogResultGap { get; set; } = true;

    /// <summary>exvs2-lobbies: values of the LoadBlackList reply (the game's online-match quality limits). Defaults are
    /// upstream's fixed values, so nothing changes unless they are edited.</summary>
    public LoadBlackListConfigurations LoadBlackList { get; set; } = new();

    // exvs2-lobbies: online tag / partner invites (experimental)
    public OnlineTagConfigurations OnlineTag { get; set; } = new();

    // exvs2-lobbies: friend requests and block (NG) lists, 2026-11-15
    public FriendsConfigurations Friends { get; set; } = new();

    // exvs2-lobbies: global Class / Mix leaderboards, 2026-11-16
    public LeaderboardConfigurations Leaderboard { get; set; } = new();

    // exvs2-lobbies: source filtering, rate limits and log masking (security hardening 2026-11-15)
    public SecurityConfigurations Security { get; set; } = new();

    // exvs2-lobbies: public read-only matchmaker status (GET /status, totals only), 2026-11-16
    public StatusConfigurations Status { get; set; } = new();

    // exvs2-lobbies: public player list (GET /players) and card-server presence, 2026-11-18
    public PlayerListConfigurations PlayerList { get; set; } = new();

    /// <summary>[exvs2-lobbies 2026-11-20] Optional connection filter (wired / Wi-Fi) with server-side link probes.</summary>
    public ConnectionFilterConfigurations ConnectionFilter { get; set; } = new();

    /// <summary>[2026-12-05] Only put cabs running the same hook DLL build in one room (off by default).</summary>
    public HookLockConfigurations HookLock { get; set; } = new();

    // exvs2-lobbies: structured match events (JSON lines, background writer), 2026-11-17
    public StructuredLogConfigurations StructuredLog { get; set; } = new();

    /// <summary>[2026-12-13 log retention] Automatic deletion of old log files (Logs.RetentionDays, default 14; 0 = keep forever).</summary>
    public LogRetentionConfigurations Logs { get; set; } = new();

    // exvs2-lobbies: Custom Match rooms (LM LoadRoom / RegisterRoom), 2026-11-17
    public CustomRoomConfigurations CustomRooms { get; set; } = new();

    // exvs2-lobbies: WebUI server browser, LM list with seats and LM picker for the LM relay hub, 2026-11-18
    public LmBrowserConfigurations LmBrowser { get; set; } = new();

    /// <summary>[exvs2-lobbies 2026-11-20 federation F2/F3] Signed peering and cross-server shared queues (off by default).</summary>
    public FederationConfigurations Federation { get; set; } = new();

    /// <summary>[2026-12-06 netcode active] Refuse cards whose cab runs a modified exe or has no netcode (ONLINE_MATCHMAKING.md "Netcode active check").</summary>
    public NetcodeCheckConfigurations NetcodeCheck { get; set; } = new();

    /// <summary>[2026-12-09 relay fallback] Per-room UDP relay for pairs of cabs that can't connect directly. On by default.</summary>
    public RelayConfigurations Relay { get; set; } = new();

    /// <summary>[exvs2-lobbies 2026-11-19] The relay hub's LM catalog (lms.json) and, optionally, the hub process (docs/LM-HUB.md).</summary>
    public LmHubConfigurations LmHub { get; set; } = new();

    /// <summary>[exvs2-lobbies 2026-11-19] Optional master server publishing (docs/MASTER-SERVER.md). Off by default.</summary>
    public MasterServerConfigurations MasterServer { get; set; } = new();

    /// <summary>[exvs2-lobbies 2026-11-20] Hub passes for card sign-in on relay hubs (docs/LM-HUB.md "Card sign-in"). Off by default.</summary>
    public HubPassConfigurations HubPass { get; set; } = new();

    /// <summary>[2026-12-16] Route Battle and partner play across homes (docs/PARTNER-STORE.md). Off by default.</summary>
    public PartnerStoreConfigurations PartnerStore { get; set; } = new();

    // exvs2-lobbies: first-run web setup and operator settings (launcher parity), 2026-11-18
    /// <summary>This server's display name (web page title, /setup step 1). Like the launcher's profile name.</summary>
    public string ServerName { get; set; } = "";
    /// <summary>[2026-11-20 region] This server's region tag (docs/REGIONS.md: NA, EU, JP, ...). Every player on this
    /// server shows it next to their name; also sent to the master. Empty = not set (setup suggests one).</summary>
    public string RegionCode { get; set; } = "";
    /// <summary>[2026-11-20 region] Used only when the operator clicks "Look up" in Settings: an https URL that answers
    /// with this server's own country code ("US"). Empty = https://ipinfo.io/country.</summary>
    public string RegionLookupUrl { get; set; } = "";
    public WebSetupConfigurations WebSetup { get; set; } = new();

    /// <summary>[exvs2-lobbies 2026-11-19] Operator game folders editor (docs/WEBUI-LAUNCHER-PARITY.md).</summary>
    public GameFoldersConfigurations GameFolders { get; set; } = new();

    // [2026-12-13] opt-in self-update for Linux matchmakers, read by the separate updater only (docs/AUTO-UPDATE.md)
    public AutoUpdateConfigurations AutoUpdate { get; set; } = new();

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

/// <summary>exvs2-lobbies: LoadBlackList reply values (upstream defaults). RTT in ms, delay in frames.</summary>
public class LoadBlackListConfigurations
{
    /// <summary>Peers above this RTT fail hole punching with "RTT out of limit" (UDPHP_FAIL_RTT_OUT_OF_LIMIT).</summary>
    public uint ThresholdDelayedRtt { get; set; } = 300;
    public uint MaxBlacklistNum { get; set; } = 1;
    public uint DelayRestrictCondition { get; set; } = 300;
    public uint DelayPermitCondition { get; set; } = 300;
    /// <summary>Input-delay frames above which a match counts as delayed.</summary>
    public uint ThresholdDelayedFrame { get; set; } = 5;
}
