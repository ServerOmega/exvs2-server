namespace WebUIInfinite.Shared.Dto.Response;

/// <summary>[exvs2-lobbies 2026-11-19] Master server publishing, operator only. The key itself is never here.</summary>
public class MasterServerView
{
    public bool Enabled { get; set; }
    public string Url { get; set; } = "";
    public string PublicName { get; set; } = "";
    /// <summary>The name actually sent (PublicName or ServerName).</summary>
    public string EffectiveName { get; set; } = "";
    public string Region { get; set; } = "";
    public string Description { get; set; } = "";
    public string PublicEndpoint { get; set; } = "";
    public bool Listed { get; set; } = true;
    public bool ShareLms { get; set; } = true;
    public bool SharedQueues { get; set; }
    public int HeartbeatSeconds { get; set; } = 30;
    /// <summary>Whether master shared-config sync is enabled (default true).</summary>
    public bool SyncConfig { get; set; } = true;
    public MasterConfigSyncView ConfigSync { get; set; } = new();
    public bool KeySet { get; set; }
    /// <summary>The key's server id (not secret), e.g. "srv-0a1b2c3d4e".</summary>
    public string? KeyServerId { get; set; }
    /// <summary>Only for a browser on the server's PC.</summary>
    public string? KeyFile { get; set; }
    /// <summary>off | incomplete | ok | error</summary>
    public string Phase { get; set; } = "off";
    public DateTime? LastOkUtc { get; set; }
    public DateTime? LastAttemptUtc { get; set; }
    public string? LastError { get; set; }
    public bool ListedOnMaster { get; set; }
    public List<string> Warnings { get; set; } = new();
    public string? LatestServerVersion { get; set; }
    public string? LatestGameDataVersion { get; set; }
    /// <summary>What is still missing before publishing can be switched on (null = ready).</summary>
    public string? Problem { get; set; }
    public int PublicLmCount { get; set; }
    public string ServerVersion { get; set; } = "";
    /// <summary>[2026-11-20 region] The region code sent with heartbeats ("" = none; set under Settings, Server name).</summary>
    public string RegionCode { get; set; } = "";
    /// <summary>[2026-11-20 F1] One row per master when publishing to several (MasterServer.Urls); empty = one master.</summary>
    public List<MasterRow> Masters { get; set; } = new();
    /// <summary>[2026-11-20 F1] MasterServer.Urls as saved (the extra masters), for the Settings editor. Keys are never sent.</summary>
    public List<ExtraMasterRow> ExtraMasters { get; set; } = new();

    public class ExtraMasterRow
    {
        public string Url { get; set; } = "";
        public bool KeySet { get; set; }
        public string? KeyServerId { get; set; }
    }

    public class MasterRow
    {
        public string Url { get; set; } = "";
        public bool KeySet { get; set; }
        /// <summary>Only for a browser on the server's PC.</summary>
        public string? KeyFile { get; set; }
        public string Phase { get; set; } = "off";
        public DateTime? LastOkUtc { get; set; }
        public string? LastError { get; set; }
        public bool Listed { get; set; }
    }
}

public class MasterServerSaveResponse
{
    public bool Success { get; set; }
    public string Status { get; set; } = "";
    public List<string> Messages { get; set; } = new();
    public MasterServerView? View { get; set; }
}

public class MasterConfigSyncView
{
    public bool Enabled { get; set; } = true;
    /// <summary>off | no_master | ok | fallback | error</summary>
    public string Phase { get; set; } = "no_master";
    public string? MasterUrl { get; set; }
    public DateTime? LastSyncUtc { get; set; }
    public DateTime? LastAttemptUtc { get; set; }
    public string? LastError { get; set; }
    public long Version { get; set; }
    public string? Hash { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Dictionary<string, string> AppliedKeys { get; set; } = new();
}
