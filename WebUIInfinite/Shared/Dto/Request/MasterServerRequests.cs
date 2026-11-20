namespace WebUIInfinite.Shared.Dto.Request;

/// <summary>[exvs2-lobbies 2026-11-19] Save the master server publishing settings (docs/MASTER-SERVER.md). Null = leave as is.
/// <see cref="Credential"/> is write-only: it is stored in the key file and never sent back.</summary>
public class MasterServerSettingsRequest
{
    public bool? Enabled { get; set; }
    public string? Url { get; set; }
    public string? PublicName { get; set; }
    public string? Region { get; set; }
    public string? Description { get; set; }
    public string? PublicEndpoint { get; set; }
    public bool? Listed { get; set; }
    public bool? ShareLms { get; set; }
    public bool? SharedQueues { get; set; }
    public int? HeartbeatSeconds { get; set; }
    /// <summary>"serverId:key" from the master operator.</summary>
    public string? Credential { get; set; }
    public bool ClearCredential { get; set; }
}
