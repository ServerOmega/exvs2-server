namespace WebUIInfinite.Shared.Dto.Request;

/// <summary>[exvs2-lobbies 2026-11-18] Operator setup / settings. Every field is optional: null = leave unchanged.</summary>
public class OperatorSettingsRequest
{
    public string? ServerName { get; set; }
    /// <summary>[2026-11-20 region] Region tag (NA, EU, JP, ...; docs/REGIONS.md). "" = none.</summary>
    public string? RegionCode { get; set; }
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
    /// <summary>[2026-11-20 quality] Connection filter, bars and widening (matchmaker side). Null = unchanged.</summary>
    public OperatorConnFilterSettings? ConnFilter { get; set; }
}

/// <summary>[exvs2-lobbies 2026-11-20 quality] ConnectionFilter in server.json, as the operator panel edits it.</summary>
public class OperatorConnFilterSettings
{
    public bool Enabled { get; set; }
    public bool RequireVerifiedWired { get; set; } = true;
    /// <summary>Seconds of a search before each widening step (ascending). Empty = never widen.</summary>
    public List<double> WidenSteps { get; set; } = new() { 60, 120 };
    public bool AllowNeverWiden { get; set; } = true;
    public bool BarsFilterEnabled { get; set; }
    public bool ShowBarsOnPlayerList { get; set; } = true;
    public double MaxPairRttMs { get; set; }
    public double Rtt5Ms { get; set; } = 40;
    public double Rtt4Ms { get; set; } = 80;
    public double Rtt3Ms { get; set; } = 130;
    public double Rtt2Ms { get; set; } = 200;
    /// <summary>View only: the UDP probe port to open in the firewall.</summary>
    public int ProbePort { get; set; } = 28091;
    /// <summary>[2026-11-23] Prefer the lower-ping room among valid ones (after fairness, before queue order).</summary>
    public bool PingTiebreak { get; set; } = true;
    public double PingTiebreakBucketMs { get; set; } = 20;
    /// <summary>0 = no cap.</summary>
    public double PingTiebreakMaxWaitSeconds { get; set; } = 30;
    /// <summary>[2026-11-29] Hold high-ping rooms and relax the cap with wait time. Off by default.</summary>
    public bool PingAwarePairing { get; set; }
    public double PingAwareStartMs { get; set; } = 80;
    public double PingAwareRelaxMsPerSecond { get; set; } = 4;
    /// <summary>0 = no extra ceiling.</summary>
    public double PingAwareMaxMs { get; set; }
    /// <summary>0 = never drop the cap.</summary>
    public double PingAwareMaxWaitSeconds { get; set; } = 45;
    /// <summary>After this long searching, ignore connection-quality limits when a full room is waiting. On by default.</summary>
    public bool QualityFallback { get; set; } = true;
    /// <summary>Seconds. Longer than this, and well under the 150 s match timeout. Default 30.</summary>
    public double QualityFallbackSeconds { get; set; } = 30;
}

public class OperatorSetupStepRequest : OperatorSettingsRequest
{
    /// <summary>name, matchmaking, tagsecret, images, password, finish.</summary>
    public string Step { get; set; } = "";
    public bool Skip { get; set; }
}

public class OperatorLoginRequest
{
    /// <summary>[2026-12-17 server accounts] The account's username.</summary>
    public string Username { get; set; } = "";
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
