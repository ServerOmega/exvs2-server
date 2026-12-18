namespace WebUIInfinite.Shared.Dto.Response;

// [2026-12-17 management] Dashboard, maintenance, logs, updates, backups, security.

public class ManageResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
}

public class DashboardCheck
{
    public string Name { get; set; } = "";
    /// <summary>ok, warn, bad or off.</summary>
    public string State { get; set; } = "ok";
    public string Detail { get; set; } = "";
}

public class DashboardView
{
    public bool Success { get; set; } = true;
    public string Message { get; set; } = "";
    public string Version { get; set; } = "";
    public string ServerName { get; set; } = "";
    public string Region { get; set; } = "";
    public double UptimeHours { get; set; }
    public int Online { get; set; }
    public int Searching { get; set; }
    public int InMatch { get; set; }
    public int Rooms { get; set; }
    public int CustomRooms { get; set; }
    public int MatchesLastHour { get; set; }
    public int ErrorsLastHour { get; set; }
    public bool Draining { get; set; }
    public List<DashboardCheck> Checks { get; set; } = new();
    public List<LogLineDto> RecentErrors { get; set; } = new();
    public List<string> Permissions { get; set; } = new();
}

public class LogLineDto
{
    public string File { get; set; } = "";
    public string Text { get; set; } = "";
    public bool Error { get; set; }
}

public class LogFileDto
{
    public string Name { get; set; } = "";
    public long Bytes { get; set; }
    public DateTime ModifiedUtc { get; set; }
}

public class LogsView
{
    public bool Success { get; set; } = true;
    public string Message { get; set; } = "";
    public bool SeesIps { get; set; }
    public List<LogFileDto> Files { get; set; } = new();
    public List<LogLineDto> Lines { get; set; } = new();
}

public class MaintenanceSettingsDto
{
    public List<string> RestartTimes { get; set; } = new();
    public List<string> Days { get; set; } = new();
    public int DrainMinutes { get; set; } = 5;
    public int MaxDrainMinutes { get; set; } = 15;
    public string Message { get; set; } = "";
}

public class MaintenanceViewDto
{
    public bool Success { get; set; } = true;
    public string Message { get; set; } = "";
    public bool Draining { get; set; }
    public string DrainReason { get; set; } = "";
    public DateTime? DrainSinceUtc { get; set; }
    public int InMatch { get; set; }
    public int Searching { get; set; }
    public bool RestartWhenDrained { get; set; }
    public string? NextRestartLocal { get; set; }
    public MaintenanceSettingsDto Settings { get; set; } = new();
    public bool CanRestart { get; set; }
}

public class MaintenanceActionRequest
{
    /// <summary>drain, stop-drain, restart, restart-drained.</summary>
    public string Action { get; set; } = "";
    public int MaxDrainMinutes { get; set; } = 15;
}

public class ConfigHistoryDto
{
    public string Id { get; set; } = "";
    public DateTime Utc { get; set; }
    public long Bytes { get; set; }
    public string Summary { get; set; } = "";
}

public class ConfigBackupsView
{
    public bool Success { get; set; } = true;
    public string Message { get; set; } = "";
    public List<ConfigHistoryDto> History { get; set; } = new();
}

public class ConfigRestoreRequest
{
    public string? Id { get; set; }
    public string? Text { get; set; }
}

public class UpdateStatusDto
{
    public bool Success { get; set; } = true;
    public string Message { get; set; } = "";
    public string RunningVersion { get; set; } = "";
    public bool AutoUpdateEnabled { get; set; }
    public string Channel { get; set; } = "";
    public DateTime? LastCheckUtc { get; set; }
    public string? StagedVersion { get; set; }
    public DateTime? StagedAtUtc { get; set; }
    public List<string> Failed { get; set; } = new();
    public List<string> History { get; set; } = new();
    public bool PreviousAvailable { get; set; }
    /// <summary>The root helper (exvs2-mm-update-request) has run on this server, so one-click install and rollback work.</summary>
    public bool HelperInstalled { get; set; }
    public bool RequestPending { get; set; }
    public string? LastAction { get; set; }
    public bool? LastOk { get; set; }
    public string? LastMessage { get; set; }
    public DateTime? LastFinishedUtc { get; set; }
    public bool CanInstall { get; set; }
}

public class UpdateActionRequest { public string Action { get; set; } = ""; }

public class FederationConfiguredPeerDto
{
    public string ServerId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public bool Enabled { get; set; }
    /// <summary>Added from a trusted master list, not saved in Federation.Peers.</summary>
    public bool Auto { get; set; }
    public string State { get; set; } = "";
}

public class FederationPeerChangeRequest
{
    /// <summary>add, remove, enable or disable.</summary>
    public string Action { get; set; } = "";
    public string ServerId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
}

public class SessionDto
{
    public string Id { get; set; } = "";
    public string Username { get; set; } = "";
    public string Role { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public DateTime UntilUtc { get; set; }
    public string Ip { get; set; } = "";
    public bool Current { get; set; }
}

public class SecurityView
{
    public bool Success { get; set; } = true;
    public string Message { get; set; } = "";
    public bool IsAdmin { get; set; }
    public string Username { get; set; } = "";
    public bool TotpEnabled { get; set; }
    public int RecoveryCodesLeft { get; set; }
    public List<SessionDto> Sessions { get; set; } = new();
    public List<string> OperatorAllowlist { get; set; } = new();
    public bool DiscordWebhookSet { get; set; }
    public bool AlertUpdateAvailable { get; set; }
    public bool AlertErrorSpike { get; set; }
    public bool AlertPeerDropped { get; set; }
    public bool AlertRestart { get; set; }
    public int ErrorSpikeThreshold { get; set; }
    public bool Https { get; set; }
}

public class SecuritySettingsRequest
{
    public List<string>? OperatorAllowlist { get; set; }
    /// <summary>Null = keep the saved webhook. Empty = remove it.</summary>
    public string? DiscordWebhook { get; set; }
    public bool AlertUpdateAvailable { get; set; } = true;
    public bool AlertErrorSpike { get; set; } = true;
    public bool AlertPeerDropped { get; set; } = true;
    public bool AlertRestart { get; set; } = true;
    public int ErrorSpikeThreshold { get; set; } = 20;
}

public class TotpSetupResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public string Secret { get; set; } = "";
    public string Uri { get; set; } = "";
    public List<string> RecoveryCodes { get; set; } = new();
}

public class CodeRequest
{
    public string Code { get; set; } = "";
    public string? Password { get; set; }
    public string? Id { get; set; }
}

public class FederationPeerDto
{
    public string Name { get; set; } = "";
    public string State { get; set; } = "";
    public string Detail { get; set; } = "";
}

public class FederationOverview
{
    public bool Success { get; set; } = true;
    public string Message { get; set; } = "";
    public bool Enabled { get; set; }
    public string ServerId { get; set; } = "";
    public List<FederationPeerDto> Peers { get; set; } = new();
    public List<FederationConfiguredPeerDto> Configured { get; set; } = new();
    /// <summary>This server's federation id (a hash of its public key). Give it to the other operator to peer.</summary>
    public string OwnServerId { get; set; } = "";
    public bool IdentityKeyPresent { get; set; }
    public DateTime? IdentityKeyCreatedUtc { get; set; }
    public bool CanManagePeers { get; set; }
    public bool MasterListPeers { get; set; }
    public List<ConfigSectionView> Sections { get; set; } = new();
}
