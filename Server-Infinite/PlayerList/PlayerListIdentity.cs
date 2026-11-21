using System.Text.Json;

namespace ServerInfinite.PlayerList;

/// <summary>
/// [exvs2-lobbies 2026-11-18] Per-card "hide me from the player list" choices on this card server. Separate from
/// the leaderboard name switch. Access codes and chip ids are never stored here.
/// </summary>
public sealed class PlayerListIdentity
{
    private readonly object _gate = new();
    private readonly string? _path;
    private readonly HashSet<int> _hidden = new();

    public PlayerListIdentity(string? hiddenPath)
    {
        _path = string.IsNullOrWhiteSpace(hiddenPath) ? null : hiddenPath;
        Load();
    }

    /// <summary>For tests: nothing persisted.</summary>
    public PlayerListIdentity() { }

    public bool IsHidden(int cardId)
    {
        lock (_gate) return _hidden.Contains(cardId);
    }

    public void SetHidden(int cardId, bool hidden)
    {
        lock (_gate)
        {
            if (hidden) _hidden.Add(cardId);
            else _hidden.Remove(cardId);
            Save();
        }
    }

    private sealed class FileDto
    {
        public List<int> Hidden { get; set; } = new();
    }

    private void Load()
    {
        if (_path == null || !File.Exists(_path)) return;
        try
        {
            var f = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(_path));
            if (f == null) return;
            foreach (var id in f.Hidden) _hidden.Add(id);
        }
        catch (Exception) { /* unreadable: start with everyone visible */ }
    }

    private void Save()
    {
        if (_path == null) return;
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new FileDto { Hidden = _hidden.OrderBy(x => x).ToList() }));
        File.Move(tmp, _path, overwrite: true);
    }
}
