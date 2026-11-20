namespace WebUIInfinite.Shared.Dto.Response;

/// <summary>[exvs2-lobbies 2026-11-19] One LM of the hub's catalog, operator only. Join codes and serials are never here,
/// only whether one is set.</summary>
public class LmCatalogEntryView
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Visibility { get; set; } = "public";
    public bool Enabled { get; set; } = true;
    public bool IsDefault { get; set; }
    public bool JoinCodeSet { get; set; }
    /// <summary>"file" (joinCodeFile), "inline" (joinCode in lms.json) or "" (none).</summary>
    public string JoinCodeSource { get; set; } = "";
    public int MaxCabs { get; set; } = 16;
    public uint? Group { get; set; }
    public string Sharing { get; set; } = "isolated";
    public string SeatConflict { get; set; } = "keep";
    public bool SerialSet { get; set; }
}

public class LmHubStatusView
{
    /// <summary>managed (this server runs the hub) or standalone (another service runs it; this server edits lms.json).</summary>
    public string Mode { get; set; } = "standalone";
    public bool Running { get; set; }
    public int? Pid { get; set; }
    public DateTime? StartedAtUtc { get; set; }
    public int Restarts { get; set; }
    public int? LastExitCode { get; set; }
    public string? LastError { get; set; }
    /// <summary>The hub's last console lines (it never prints tokens or codes; long token-like strings are masked anyway).</summary>
    public List<string> RecentLog { get; set; } = new();
    /// <summary>Standalone: a RestartCommand is configured in server.json, so "Apply to hub" can restart it.</summary>
    public bool RestartCommandSet { get; set; }
    /// <summary>The catalog was saved after the hub started (or since the last apply): the hub still runs the old list.</summary>
    public bool PendingApply { get; set; }
}

/// <summary>LM browser + hub settings from server.json (paths are shown to the operator; token contents never are).</summary>
public class LmSettingsView
{
    public bool Enabled { get; set; }
    public string Source { get; set; } = "Cli";
    public string RelayProgram { get; set; } = "";
    public string HubAddress { get; set; } = "";
    public string TokenFile { get; set; } = "";
    public bool TokenFileExists { get; set; }
    public string ListRelayId { get; set; } = "";
    public string HttpUrl { get; set; } = "";
    public string FilePath { get; set; } = "";
    public int RefreshSeconds { get; set; }
    public int PickFreshSeconds { get; set; }
    public int TimeoutSeconds { get; set; }
    public bool AllowPrivate { get; set; }
    public string SeatControlTokenFile { get; set; } = "";
    public bool SeatControlTokenFileExists { get; set; }
    public int SeatStatusSeconds { get; set; }
    public bool ServerBrowserEnabled { get; set; }
    public bool IncludeConfiguredMatchmaker { get; set; }
    public int ProbeSeconds { get; set; }
    public int ProbeTimeoutMs { get; set; }
    public int PlayerProbesPerMinute { get; set; }

    public string LmsFile { get; set; } = "";
    public bool HubManaged { get; set; }
    public string HubProgram { get; set; } = "";
    public string HubListen { get; set; } = "";
    public string HubTokenFile { get; set; } = "";
    public bool HubTokenFileExists { get; set; }
    public string HubRelaysFile { get; set; } = "";
    public string HubControlTokenFile { get; set; } = "";
    public int HubSeatHoldSeconds { get; set; }
    public int HubMaxRelays { get; set; }
    public string HubSeatStateFile { get; set; } = "";
    public string HubLogDir { get; set; } = "";
    public bool HubRestartOnSave { get; set; }
    public int HubRestartDelaySeconds { get; set; }
    /// <summary>Program paths (RelayProgram, HubProgram) can be changed only from the PC running the server.</summary>
    public bool CanEditPrograms { get; set; }
}

/// <summary>[exvs2-lobbies 2026-11-19] Operator only: the LM catalog, the hub and the LM settings in one reply.</summary>
public class LmCatalogView
{
    /// <summary>LmHub.LmsFile is set.</summary>
    public bool Configured { get; set; }
    public bool FileExists { get; set; }
    /// <summary>The file exists but can't be read or the hub would refuse it (nothing is changed until fixed).</summary>
    public string? Error { get; set; }
    public string DefaultId { get; set; } = "";
    public List<LmCatalogEntryView> Lms { get; set; } = new();
    public int MaxSeats { get; set; } = 16;
    public LmHubStatusView Hub { get; set; } = new();
    public LmSettingsView Settings { get; set; } = new();
    /// <summary>Saved settings the running server picks up only after a restart (the LM browser's hub connection).</summary>
    public List<string> RestartNeeded { get; set; } = new();
}

public class LmCatalogSaveResponse
{
    public bool Success { get; set; }
    public string Status { get; set; } = "";
    public List<string> Messages { get; set; } = new();
    public string? Backup { get; set; }
    public LmCatalogView? View { get; set; }
}
