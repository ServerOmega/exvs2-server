namespace WebUIInfinite.Shared.Dto.Response;

/// <summary>One line of the updater log. <see cref="Problem"/> is a short plain phrase when the line is an error.</summary>
public class OperatorUpdateLogLineDto
{
    public string Text { get; set; } = "";
    public string? Problem { get; set; }
}

/// <summary>What the Update page shows. No addresses.</summary>
public class OperatorUpdateStatusResponse
{
    public string Version { get; set; } = "";
    public string Build { get; set; } = "";
    public string? LatestVersion { get; set; }
    public bool LatestKnown { get; set; }
    public bool UpToDate { get; set; }
    public string? FeedNote { get; set; }
    public bool Enabled { get; set; }
    public string Channel { get; set; } = "stable";
    public string? LastCheckUtc { get; set; }
    public string? NextCheckUtc { get; set; }
    public string LastResult { get; set; } = "";
    public bool UpdateRunning { get; set; }
    public string Progress { get; set; } = "";
    public bool Busy { get; set; }
    public int Online { get; set; }
    public int Searching { get; set; }
    public int InMatch { get; set; }
    public bool CanInstall { get; set; }
    public List<OperatorUpdateLogLineDto> Lines { get; set; } = new();
}

/// <summary>Result of Check now, Update now, or the on/off switch.</summary>
public class OperatorUpdateActionResponse
{
    public bool Started { get; set; }
    public bool NeedsConfirm { get; set; }
    public string Status { get; set; } = "";
    public string Message { get; set; } = "";
    public OperatorUpdateStatusResponse? View { get; set; }
}
