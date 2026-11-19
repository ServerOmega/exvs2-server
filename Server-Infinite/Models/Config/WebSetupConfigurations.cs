using System.Text.Json.Serialization;

namespace ServerInfinite.Models.Config;

/// <summary>
/// [exvs2-lobbies 2026-11-18] First-run web setup and the operator Settings page (docs/WEBUI-LAUNCHER-PARITY.md).
/// Setup and settings answer only the PC running the server (loopback) unless an operator password is set; players
/// can never change server settings, and the operator can't edit other players' cards.
/// </summary>
public class WebSetupConfigurations
{
    /// <summary>False until the operator finishes /setup (each step can be skipped). While false the console prints
    /// "Open http://localhost:PORT/setup".</summary>
    public bool Completed { get; set; }

    /// <summary>Setup steps done or skipped: name, matchmaking, tagsecret, images, password.</summary>
    public List<string> StepsDone { get; set; } = new();

    /// <summary>PBKDF2-SHA256 hash of the operator password ("pbkdf2-sha256$iterations$salt$hash"); empty = no password,
    /// so setup and settings answer loopback only. Never logged.</summary>
    [JsonIgnore]
    public string OperatorPasswordHash { get; set; } = "";

    /// <summary>A browser on the PC running the server (127.0.0.1 / ::1) is the operator without a password. Turn off
    /// if a reverse proxy on this PC forwards outside traffic (it would look like loopback).</summary>
    public bool LoopbackIsOperator { get; set; } = true;

    /// <summary>Folder the operator fills with suit and pilot images (never bundled or downloaded).</summary>
    public string ImagesFolder { get; set; } = "";

    /// <summary>While setup is incomplete, open the setup page in this PC's default browser at start (Windows; Linux
    /// with a desktop session). The --no-browser flag turns it off for one start.</summary>
    public bool OpenSetupInBrowser { get; set; } = true;

    /// <summary>How long an operator password sign-in lasts.</summary>
    public int SessionHours { get; set; } = 12;
}
