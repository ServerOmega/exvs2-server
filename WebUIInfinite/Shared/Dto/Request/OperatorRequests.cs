namespace WebUIInfinite.Shared.Dto.Request;

/// <summary>[exvs2-lobbies 2026-11-18] Operator setup / settings. Every field is optional: null = leave unchanged.</summary>
public class OperatorSettingsRequest
{
    public string? ServerName { get; set; }
    /// <summary>"" = built-in (this server is the matchmaker); otherwise a URL or host[:port] (port 28090, path /match).</summary>
    public string? MatchUrl { get; set; }
    /// <summary>Use the matchmaker of this server-browser entry (wins over MatchUrl).</summary>
    public string? MatchServerName { get; set; }
    /// <summary>Write-only. Non-empty sets it; never returned or logged.</summary>
    public string? TagSecret { get; set; }
    public bool ClearTagSecret { get; set; }
    /// <summary>Save or clear the tag secret for this listed server without switching to it.</summary>
    public string? TagSecretServerName { get; set; }
    /// <summary>Save or clear the tag secret for this matchmaker address (unlisted / "My servers").</summary>
    public string? TagSecretUrl { get; set; }
    public string? ImagesFolder { get; set; }
    public string? NewPassword { get; set; }
    public string? CurrentPassword { get; set; }
    public bool RemovePassword { get; set; }
    public bool? LoopbackIsOperator { get; set; }
    public uint? TrainingMinutes { get; set; }
    /// <summary>Day (Monday..Sunday) → FesType name.</summary>
    public Dictionary<string, string>? Fes { get; set; }
    public uint? ThresholdDelayedRtt { get; set; }
    public uint? ThresholdDelayedFrame { get; set; }
}

public class OperatorSetupStepRequest : OperatorSettingsRequest
{
    /// <summary>name, matchmaking, tagsecret, images, password, finish.</summary>
    public string Step { get; set; } = "";
    public bool Skip { get; set; }
}

public class OperatorLoginRequest
{
    public string Password { get; set; } = "";
}

public class OperatorServerListRequest
{
    /// <summary>add, update (rename and/or new URL), remove.</summary>
    public string Op { get; set; } = "";
    public string Name { get; set; } = "";
    public string? NewName { get; set; }
    public string? Url { get; set; }
    /// <summary>[2026-11-19] Region badge (null = keep; "" = from the name).</summary>
    public string? Region { get; set; }
}

public class OperatorImagesRequest
{
    /// <summary>Folder to scan; null = the saved ImagesFolder.</summary>
    public string? Folder { get; set; }
}

/// <summary>[exvs2-lobbies 2026-11-18] Switch this card server to a matchmaking server from the server browser.</summary>
public class OperatorUseServerRequest
{
    /// <summary>Listed server name, or the name to add when using an unlisted / "My servers" address.</summary>
    public string? Name { get; set; }
    /// <summary>Required when Name is not already in the shared list (the address of a "My servers" row).</summary>
    public string? Url { get; set; }
    public string? Region { get; set; }
    /// <summary>Optional write-only secret saved for this server and used after the switch.</summary>
    public string? TagSecret { get; set; }
}
