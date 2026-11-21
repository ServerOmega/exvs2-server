using System.Text.Json;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [exvs2-lobbies / EXPERIMENTAL] Monotonic, persisted, globally unique MMS node ids.
/// The cabinet asks for issue_count = 2 and rejects replies with fewer ids; it finds itself in the
/// CheckMatching client list by node_id equality, so ids must never repeat (also across restarts).
/// </summary>
public interface INodeIdAllocator
{
    uint[] Take(int count);
}

public sealed class FileNodeIdAllocator : INodeIdAllocator
{
    private readonly object _gate = new();
    private readonly string? _path;
    private uint _next;
    /// <summary>First id this process hands out if earlier ids were issued before (state file found), else 0.</summary>
    public uint FirstThisRun { get; }

    public FileNodeIdAllocator(string? path, uint start = 1000)
    {
        _path = string.IsNullOrWhiteSpace(path) ? null : path;
        _next = start;
        if (_path != null && File.Exists(_path))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_path));
                if (doc.RootElement.TryGetProperty("next_node_id", out var v))
                {
                    _next = Math.Max(start, v.GetUInt32());
                    FirstThisRun = _next;
                }
            }
            catch (Exception)
            {
                // corrupt state file: keep going from `start`; uniqueness within this run still holds
            }
        }
    }

    public uint[] Take(int count)
    {
        count = Math.Clamp(count, 1, 16);
        lock (_gate)
        {
            var ids = new uint[count];
            for (var i = 0; i < count; i++) ids[i] = _next++;
            if (_path != null)
            {
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(new Dictionary<string, uint> { ["next_node_id"] = _next }));
                File.Move(tmp, _path, overwrite: true);
            }
            return ids;
        }
    }
}
