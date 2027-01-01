namespace ServerInfinite.Models.Config;

/// <summary>
/// [exvs2-lobbies 2026-11-19] Operator "Game folders" (Settings and setup): the cab folders on this PC whose
/// config.ini, lmnfig.ini and 29\testmode_pcb.json the web UI may edit (only while that cab is closed, with a backup,
/// a preview and Undo). Players never see or change these.
/// </summary>
public class GameFoldersConfigurations
{
    public List<GameFolderEntryConfig> Folders { get; set; } = new();

    /// <summary>Let the operator browse this PC's drives and folders (names only) when adding a folder.</summary>
    public bool AllowBrowse { get; set; } = false;
}

public class GameFolderEntryConfig
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
}
