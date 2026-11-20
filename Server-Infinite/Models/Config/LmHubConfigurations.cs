namespace ServerInfinite.Models.Config;

/// <summary>
/// [exvs2-lobbies 2026-11-19] The LM relay hub's named-LM catalog (the hub's <c>--lms-file</c>, docs/LM-HUB.md) and,
/// optionally, the hub process itself. Two ways to run it:
/// <list type="bullet">
/// <item><b>Standalone</b> (<see cref="Managed"/> = false, the default; e.g. the VPS's exvs2-hub-seat.service): this
/// server only edits <see cref="LmsFile"/>. The hub reads that file at start, so a save says "restart the hub" or runs
/// <see cref="RestartCommand"/> when one is set.</item>
/// <item><b>Managed</b> (<see cref="Managed"/> = true): this server starts <c>Exvs2LmStandin.Host hub</c> with
/// <see cref="LmsFile"/>, keeps it running and restarts it when the catalog is saved (<see cref="RestartOnSave"/>).</item>
/// </list>
/// Nothing here holds a secret: tokens and join codes live in their own files (paths only), and the operator pages
/// only ever say whether a code is set.
/// </summary>
public class LmHubConfigurations
{
    /// <summary>The hub's LM list (JSON, the format of <c>hub --lms-file</c>). Empty = no LM catalog editor.
    /// Relative paths are next to Configurations/server.json's working folder (the server's content root).</summary>
    public string LmsFile { get; set; } = "";

    /// <summary>Run the hub from this server (start with it, restart after catalog saves, restart if it exits).</summary>
    public bool Managed { get; set; } = false;

    /// <summary>Managed: Exvs2LmStandin.Host(.exe). Empty = LmBrowser.RelayProgram.</summary>
    public string Program { get; set; } = "";

    /// <summary>Managed: --listen IP:PORT for relays.</summary>
    public string Listen { get; set; } = "0.0.0.0:48100";

    /// <summary>Managed: --token-file (the shared relay token). Empty = LmBrowser.TokenFile. Path only.</summary>
    public string TokenFile { get; set; } = "";

    /// <summary>Managed: --relays-file (one "relayId token [lms]" per line) instead of one shared token. Path only.</summary>
    public string RelaysFile { get; set; } = "";

    /// <summary>Managed: --control-token-file (web seat changes). Empty = LmBrowser.SeatControlTokenFile; "none" = off.</summary>
    public string ControlTokenFile { get; set; } = "";

    /// <summary>Managed: --seat-hold-s (0-3600).</summary>
    public int SeatHoldSeconds { get; set; } = 120;

    /// <summary>Managed: --max-relays (1-4096).</summary>
    public int MaxRelays { get; set; } = 64;

    /// <summary>Managed: --seat-state-file. Empty = hub-seats.json next to <see cref="LmsFile"/>; "none" = off.</summary>
    public string SeatStateFile { get; set; } = "";

    /// <summary>Managed: --log-dir. Empty = the folder of <see cref="LmsFile"/>.</summary>
    public string LogDir { get; set; } = "";

    /// <summary>Managed: restart the hub after a catalog save so the change takes effect (connected relays reconnect).</summary>
    public bool RestartOnSave { get; set; } = true;

    /// <summary>Managed: start the hub again this many seconds after it exits on its own (doubles up to 5 min; 0 = don't).</summary>
    public int RestartDelaySeconds { get; set; } = 5;

    /// <summary>Standalone: optional command (program then arguments, no shell) run by "Apply to hub" after a save, e.g.
    /// ["sudo","-n","systemctl","restart","exvs2-hub-seat"]. Only editable in server.json, never from a web page.</summary>
    public List<string> RestartCommand { get; set; } = new();

    /// <summary>Keep this many lms.json backups (lms.json.bak-web-*).</summary>
    public int KeepBackups { get; set; } = 20;
}
