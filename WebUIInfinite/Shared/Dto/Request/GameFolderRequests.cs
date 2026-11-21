namespace WebUIInfinite.Shared.Dto.Request;

/// <summary>[exvs2-lobbies 2026-11-19] Operator: add / remove / rename a game (cab) folder.</summary>
public class GameFolderEditRequest
{
    /// <summary>add, remove, rename.</summary>
    public string Op { get; set; } = "";
    public string Name { get; set; } = "";
    public string? NewName { get; set; }
    public string? Path { get; set; }
}

/// <summary>Operator: what to change in one cab's files. Null / "keep" = leave as it is. Preview first (no
/// Fingerprint), then apply with the Fingerprint the preview returned.</summary>
public class GameCabChangeRequest
{
    public string Name { get; set; } = "";
    /// <summary>keep, this, matchmaker, list, custom.</summary>
    public string CardServerMode { get; set; } = "keep";
    public string? CardServerList { get; set; }
    public string? CardServerCustom { get; set; }
    /// <summary>Also write Server= to lmnfig.ini (the LM), like the launcher does.</summary>
    public bool AlsoLm { get; set; } = true;
    public string? ClientIp { get; set; }
    public string? LmIp { get; set; }
    public int? Terminal { get; set; }
    /// <summary>Set every battleMode to 0 (online matching), like the launcher's wizard.</summary>
    public bool BattleModeOnline { get; set; }
    public bool? Windowed { get; set; }
    public bool? Borderless { get; set; }
    public string? Resolution { get; set; }
    public bool? FramerateLimit { get; set; }
    public string? OpeningScreenSkip { get; set; }
    /// <summary>Set lmnfig.ini DisableSocketHook=False (never True).</summary>
    public bool LmSocketHookOn { get; set; }
    public string? Fingerprint { get; set; }
}

public class GameCabNameRequest
{
    public string Name { get; set; } = "";
}

/// <summary>Server browser "Add server" check (players: their own list in the browser; operator: before saving).</summary>
public class ServerProbeRequest
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string? Region { get; set; }
}
