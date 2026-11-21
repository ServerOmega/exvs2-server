namespace WebUIInfinite.Shared.Dto.Request;

/// <summary>[exvs2-lobbies 2026-11-19] Add / change / remove one LM in the relay hub's catalog (lms.json).
/// Every field is optional on "update": null = keep. Join codes and serials are write-only.</summary>
public class LmCatalogEditRequest
{
    /// <summary>add, update, remove, default (make <see cref="Id"/> the default LM), enable, disable.</summary>
    public string Op { get; set; } = "";
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public string? Description { get; set; }
    /// <summary>public or private (private needs a join code).</summary>
    public string? Visibility { get; set; }
    /// <summary>Write-only. Non-empty sets the private LM's join code (saved to its own user-only file, never returned).</summary>
    public string? JoinCode { get; set; }
    /// <summary>1-16.</summary>
    public int? MaxCabs { get; set; }
    /// <summary>Discovery group the relay uses until a cab announces its own.</summary>
    public uint? Group { get; set; }
    public bool ClearGroup { get; set; }
    /// <summary>isolated or shared-experimental.</summary>
    public string? Sharing { get; set; }
    /// <summary>keep or replace (shared LMs: a second cab on a taken seat).</summary>
    public string? SeatConflict { get; set; }
    /// <summary>Write-only LM serial sent to cabs on this LM (saved to its own user-only file, never returned).</summary>
    public string? Serial { get; set; }
    public bool ClearSerial { get; set; }
    public bool? Enabled { get; set; }
    /// <summary>Also make this LM the default.</summary>
    public bool MakeDefault { get; set; }
    /// <summary>Apply to the hub right after saving (managed hub: restart it; standalone: run RestartCommand).
    /// null = LmHub.RestartOnSave for a managed hub, no for a standalone one.</summary>
    public bool? Apply { get; set; }
}

/// <summary>[exvs2-lobbies 2026-11-19] start, stop, restart (managed hub) or apply (managed: restart; standalone: run RestartCommand).</summary>
public class LmHubActionRequest
{
    public string Action { get; set; } = "";
}

/// <summary>[exvs2-lobbies 2026-11-19] LM browser + LM hub settings in server.json. null = keep. Program paths can only be
/// changed from the PC running the server (not from a password session).</summary>
public class LmSettingsRequest
{
    // LmBrowser
    public bool? Enabled { get; set; }
    /// <summary>Cli, Http or File.</summary>
    public string? Source { get; set; }
    public string? RelayProgram { get; set; }
    public string? HubAddress { get; set; }
    public string? TokenFile { get; set; }
    public string? ListRelayId { get; set; }
    public string? HttpUrl { get; set; }
    public string? FilePath { get; set; }
    public int? RefreshSeconds { get; set; }
    public int? PickFreshSeconds { get; set; }
    public int? TimeoutSeconds { get; set; }
    public bool? AllowPrivate { get; set; }
    public string? SeatControlTokenFile { get; set; }
    public int? SeatStatusSeconds { get; set; }
    // LmBrowser.ServerBrowser
    public bool? ServerBrowserEnabled { get; set; }
    public bool? IncludeConfiguredMatchmaker { get; set; }
    public int? ProbeSeconds { get; set; }
    public int? ProbeTimeoutMs { get; set; }
    public int? PlayerProbesPerMinute { get; set; }
    // LmHub
    public string? LmsFile { get; set; }
    public bool? HubManaged { get; set; }
    public string? HubProgram { get; set; }
    public string? HubListen { get; set; }
    public string? HubTokenFile { get; set; }
    public string? HubRelaysFile { get; set; }
    public string? HubControlTokenFile { get; set; }
    public int? HubSeatHoldSeconds { get; set; }
    public int? HubMaxRelays { get; set; }
    public string? HubSeatStateFile { get; set; }
    public string? HubLogDir { get; set; }
    public bool? HubRestartOnSave { get; set; }
    public int? HubRestartDelaySeconds { get; set; }
    /// <summary>Create an empty catalog (one public LM "main") at LmsFile when the file doesn't exist yet.</summary>
    public bool CreateLmsFile { get; set; }
}
