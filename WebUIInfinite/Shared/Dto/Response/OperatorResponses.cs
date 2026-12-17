namespace WebUIInfinite.Shared.Dto.Response;

/// <summary>[exvs2-lobbies 2026-11-18] Public: is this browser the operator, and is setup done. No settings values.</summary>
public class OperatorStatusResponse
{
    public bool IsOperator { get; set; }
    public bool IsLoopback { get; set; }
    /// <summary>Signing in with an account is possible (at least one account exists).</summary>
    public bool PasswordSet { get; set; }
    public bool SetupCompleted { get; set; }
    /// <summary>[2026-12-17 server accounts] No account yet: only "create the admin account" (setup code) works.</summary>
    public bool NeedsFirstAdmin { get; set; }
    /// <summary>Upgraded server: the old operator password can be used once instead of the setup code.</summary>
    public bool LegacyPasswordSet { get; set; }
    /// <summary>The browser is on the PC running the server (whether or not it counts as an operator yet).</summary>
    public bool FromThisPc { get; set; }
    /// <summary>Signed-in account name ("This PC" for the server's own browser); empty for players.</summary>
    public string Username { get; set; } = "";
    public bool IsAdmin { get; set; }
    /// <summary>What this operator may do (every permission for an admin). See OperatorPermissions on the server.</summary>
    public List<string> Permissions { get; set; } = new();
    public string ServerName { get; set; } = "";
    /// <summary>[2026-11-19] This server's version, e.g. "0.7.0+0f850d1".</summary>
    public string ServerVersion { get; set; } = "";
}

public class OperatorLoginResponse
{
    public bool Success { get; set; }
    public string Status { get; set; } = "";
    public string? Message { get; set; }
    public string? Session { get; set; }
    /// <summary>[2026-12-17 2FA] Set when the password was right and the account needs its authenticator code.</summary>
    public string? Pending { get; set; }
}

public class OperatorLoginCodeRequest
{
    public string Pending { get; set; } = "";
    public string Code { get; set; } = "";
}

public class OperatorServerEntry
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Region { get; set; } = "";
    /// <summary>A write-only online tag secret is stored for this server. The secret itself is never here.</summary>
    public bool TagSecretSet { get; set; }
}

public class OperatorGameSettings
{
    public uint TrainingMinutes { get; set; }
    public Dictionary<string, string> Fes { get; set; } = new();
    public List<string> FesTypes { get; set; } = new();
    public uint ThresholdDelayedRtt { get; set; }
    public uint ThresholdDelayedFrame { get; set; }
}

/// <summary>Operator only. The tag secret is never here: only whether one is set.</summary>
public class OperatorSettingsView
{
    public string ServerName { get; set; } = "";
    public string MatchUrl { get; set; } = "";
    public bool MatchIsBuiltin { get; set; }
    public string? MatchServerName { get; set; }
    public bool OnlineMatchingEnabled { get; set; }
    public bool TagSecretSet { get; set; }
    public bool TagSecretFromEnvironment { get; set; }
    /// <summary>True when this server is the matchmaker (built-in) and the secret is not from an environment variable.</summary>
    public bool CanGenerateTagSecret { get; set; }
    public string ImagesFolder { get; set; } = "";
    public bool PasswordSet { get; set; }
    public bool LoopbackIsOperator { get; set; }
    public bool IsLoopback { get; set; }
    public bool SetupCompleted { get; set; }
    public List<string> StepsDone { get; set; } = new();
    public List<OperatorServerEntry> Servers { get; set; } = new();
    /// <summary>Origins (scheme://host:port or "builtin") that have a stored secret. Operator only; no secret values.</summary>
    public List<string> TagSecretOrigins { get; set; } = new();
    public OperatorGameSettings Game { get; set; } = new();
    /// <summary>[2026-11-20 quality] Connection filter, bars and widening.</summary>
    public WebUIInfinite.Shared.Dto.Request.OperatorConnFilterSettings ConnFilter { get; set; } = new();
    /// <summary>Saved settings the running server picks up only after a restart (e.g. "Matchmaking server").</summary>
    public List<string> RestartNeeded { get; set; } = new();
    public bool LabelerAvailable { get; set; }
    /// <summary>[2026-11-20 region] Saved region tag ("" = none).</summary>
    public string RegionCode { get; set; } = "";
    /// <summary>[2026-11-20 region] Offline guess from the time zone ("" = none); the operator confirms it.</summary>
    public string RegionSuggestion { get; set; } = "";
    /// <summary>roomTimeZone | systemTimeZone | none</summary>
    public string RegionSuggestionSource { get; set; } = "none";
    /// <summary>The time zone the guess came from (not secret).</summary>
    public string? RegionSuggestionDetail { get; set; }
    public List<OperatorRegionOption> Regions { get; set; } = new();
}

public class OperatorRegionOption
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Covers { get; set; } = "";
}

/// <summary>[2026-11-20 region] Result of the operator-clicked lookup of the server's own country.</summary>
public class RegionLookupResponse
{
    public bool Success { get; set; }
    public string Code { get; set; } = "";
    public string? Country { get; set; }
    public string? Error { get; set; }
}

public class OperatorSaveResponse
{
    public bool Success { get; set; }
    public string Status { get; set; } = "";
    public List<string> Messages { get; set; } = new();
    public List<string> Applied { get; set; } = new();
    public List<string> RestartNeeded { get; set; } = new();
    public string? Backup { get; set; }
    public OperatorSettingsView? Settings { get; set; }
}

/// <summary>
/// [exvs2-lobbies 2026-11-23] Result of generating a new shared online tag secret.
/// <see cref="TagSecret"/> is filled once on success so the operator can copy or download it;
/// it is never logged and never included in <see cref="OperatorSaveResponse.Settings"/>.
/// </summary>
public class OperatorGenerateTagSecretResponse : OperatorSaveResponse
{
    /// <summary>The newly generated secret, returned once. Null on failure or when the caller is not the operator.</summary>
    public string? TagSecret { get; set; }
}

public class OperatorImagesResponse
{
    public bool Success { get; set; }
    public string Status { get; set; } = "";
    public string? Message { get; set; }
    public int Images { get; set; }
    public int Folders { get; set; }
}
