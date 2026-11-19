namespace WebUIInfinite.Shared.Dto.Response;

/// <summary>[exvs2-lobbies 2026-11-19] Operator game folders. Never contains cab serials, card codes or boot tokens.</summary>
public class GameFolderListResponse
{
    public bool Success { get; set; }
    public string Status { get; set; } = "";
    public List<string> Messages { get; set; } = new();
    public List<GameCabView> Cabs { get; set; } = new();
    public List<CardServerOption> CardServers { get; set; } = new();
    public bool AllowBrowse { get; set; }
}

public class CardServerOption
{
    /// <summary>this, matchmaker, list:&lt;name&gt;.</summary>
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>host:port written to Server=.</summary>
    public string Value { get; set; } = "";
}

public class GameCabView
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool Valid { get; set; }
    public List<string> Issues { get; set; } = new();
    /// <summary>Why this cab counts as running (then nothing is written), or null.</summary>
    public string? Running { get; set; }
    public bool HasConfig { get; set; }
    public bool HasLmnfig { get; set; }
    public bool HasPcb { get; set; }
    public string? ClientServer { get; set; }
    public string? LmServer { get; set; }
    public string? ClientIp { get; set; }
    public string? LmIp { get; set; }
    public string? LmSocketHook { get; set; }
    public bool? Windowed { get; set; }
    public bool? Borderless { get; set; }
    public bool? FramerateLimit { get; set; }
    public string? Resolution { get; set; }
    public string? OpeningScreenSkip { get; set; }
    public int? Terminal { get; set; }
    public List<GameBattleModeItem> BattleModes { get; set; } = new();
    public string? PcbError { get; set; }
    /// <summary>config.ini has a serial (never shown).</summary>
    public bool SerialSet { get; set; }
    /// <summary>Card server option whose address matches config.ini Server=, or null.</summary>
    public string? CardServerMatch { get; set; }
    public bool CanUndo { get; set; }
    public DateTime? LastChange { get; set; }
}

public class GameBattleModeItem
{
    public string Setting { get; set; } = "";
    public long Value { get; set; }
}

public class GameChangeLine
{
    public string File { get; set; } = "";
    public string Setting { get; set; } = "";
    public string? Before { get; set; }
    public string? After { get; set; }
    /// <summary>The value is an address (masked unless "Show addresses").</summary>
    public bool Address { get; set; }
}

public class GameCabChangeResponse
{
    public bool Success { get; set; }
    /// <summary>Preview, Ok, Unchanged, Invalid, Running, Stale, WriteFailed, NoBackup, NotFound, NotOperator.</summary>
    public string Status { get; set; } = "";
    public List<string> Messages { get; set; } = new();
    public List<GameChangeLine> Changes { get; set; } = new();
    public string? Fingerprint { get; set; }
    public string? Running { get; set; }
    public GameCabView? Cab { get; set; }
}

public class GameBrowseResponse
{
    public bool Success { get; set; }
    public string Status { get; set; } = "";
    public string? Message { get; set; }
    public string Path { get; set; } = "";
    public string? Parent { get; set; }
    public List<GameBrowseEntry> Entries { get; set; } = new();
}

public class GameBrowseEntry
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool LooksLikeGame { get; set; }
}

/// <summary>POST ui/servers/probe: one row like GET ui/servers, or why not.</summary>
public class ServerProbeResponse
{
    public bool Success { get; set; }
    /// <summary>Ok, Invalid, Blocked, RateLimited, Offline, Unknown.</summary>
    public string Status { get; set; } = "";
    public string? Message { get; set; }
    public ServerBrowserItem? Item { get; set; }
}
