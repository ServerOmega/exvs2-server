namespace ServerInfinite.Models.Config;

/// <summary>
/// [2026-12-13 auto-update] Opt-in self-update for a Linux matchmaker (docs/AUTO-UPDATE.md). Read only by the separate
/// updater (<c>Server-Infinite auto-update run</c>, started by the exvs2-mm-update.timer systemd unit), never by the running
/// server. Off by default: nothing is contacted until an operator sets <see cref="Enabled"/> and enables the timer.
/// </summary>
public class AutoUpdateConfigurations
{
    /// <summary>Master switch. false (default) = the updater logs "disabled" and exits without contacting anything.</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>"stable" (default): normal releases only. "prerelease": pre-releases too, whichever is newer.</summary>
    public string Channel { get; set; } = "stable";

    /// <summary>How often the release feed is checked, in minutes (at least 15). The timer itself ticks every 5 minutes so
    /// a downloaded update can be installed as soon as the server is quiet.</summary>
    public int CheckIntervalMinutes { get; set; } = 60;

    /// <summary>GitHub "releases" API address (or a mirror serving the same JSON). Must be https (http only to
    /// 127.0.0.1 / localhost, for tests).</summary>
    public string FeedUrl { get; set; } = "https://api.github.com/repos/ServerOmega/exvs2-server/releases";

    /// <summary>Optional install window in UTC, "HH:mm-HH:mm" (may wrap midnight, e.g. "10:00-13:00" = 2-5 AM Pacific
    /// standard time). Blank (default) = any time. Either way an update is only installed while the server is idle.</summary>
    public string QuietHoursUtc { get; set; } = "";

    /// <summary>The server must look idle (no match running, nobody searching) for this many seconds in a row before the
    /// swap. Default 60, minimum 15.</summary>
    public int IdleSeconds { get; set; } = 60;

    /// <summary>Also require nobody searching (default true), not just no match running. A restart drops searching cabs.</summary>
    public bool RequireNoSearching { get; set; } = true;

    /// <summary>How long one timer run waits for an idle gap before giving up until the next tick, in minutes (default 4).</summary>
    public int MaxWaitMinutes { get; set; } = 4;

    /// <summary>After the restart the new build must answer its /status with the new version within this many seconds,
    /// or the previous build is put back. Default 90.</summary>
    public int HealthTimeoutSeconds { get; set; } = 90;

    /// <summary>Status address used for the idle check and the health check. Blank = http://127.0.0.1:28090/status.</summary>
    public string StatusUrl { get; set; } = "";

    /// <summary>systemd service that runs the matchmaker (default exvs2-mm, as tools/vps/deploy.sh installs it).</summary>
    public string ServiceName { get; set; } = "exvs2-mm";

    public const string DefaultStatusUrl = "http://127.0.0.1:28090/status";
}
