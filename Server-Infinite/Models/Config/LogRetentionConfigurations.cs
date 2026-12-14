namespace ServerInfinite.Models.Config;

/// <summary>
/// [2026-12-13 log retention] Automatic deletion of the server's own old log files (CardServerConfig.Logs in server.json).
/// A background service looks at the listed folders every CleanupIntervalHours and deletes log files whose last write is
/// older than RetentionDays. It only touches matching log files inside the server folder, never anything else
/// (never Data, Configurations or Certificates). Takes effect when the server starts.
/// </summary>
public class LogRetentionConfigurations
{
    /// <summary>true = delete old log files. false = never delete (the event log still obeys StructuredLog.MaxTotalMegabytes).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Delete log files older than this many days. 0 = keep forever. Also the age limit of the Logs/events files.</summary>
    public int RetentionDays { get; set; } = 14;

    /// <summary>How often the cleanup runs (hours, 1 to 168). It also runs once a minute after the server starts.</summary>
    public int CleanupIntervalHours { get; set; } = 6;

    /// <summary>Folders to clean, separated by ; (relative to the server folder). Must be inside the server folder.</summary>
    public string Directories { get; set; } = "./Logs";

    /// <summary>File name patterns to delete, separated by ; (* and ? only). Files that start with a dot (such as .salt) are never deleted.</summary>
    public string Patterns { get; set; } = "*.txt;*.log;*.jsonl";
}
