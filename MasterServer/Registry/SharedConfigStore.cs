using System.Text.Json;
using Exvs2.Master.Auth;
using Exvs2.Master.Protocol;

namespace Exvs2.Master.Registry;

/// <summary>
/// Persists the master server's shared-config snapshot ({DataDir}/shared_config.json).
/// Only keys in <see cref="SharedConfigCatalog"/> are accepted, stored, or served; secrets and
/// per-server infrastructure keys are never stored or returned.
/// </summary>
public sealed class SharedConfigStore
{
    private static readonly JsonSerializerOptions ReadJson = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
    private static readonly JsonSerializerOptions WriteJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly string _path;
    private readonly IClock _clock;
    private readonly object _gate = new();
    private long _version;
    private DateTime? _updatedAtUtc;
    private SortedDictionary<string, JsonElement> _values = new(StringComparer.Ordinal);
    private string _hash = "";

    public SharedConfigStore(string path, IClock clock)
    {
        _path = Path.GetFullPath(path);
        _clock = clock;
        Load();
    }

    public SharedConfigSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new SharedConfigSnapshot
            {
                SchemaVersion = SharedConfigSnapshot.CurrentSchemaVersion,
                Version = _version,
                Hash = _hash,
                UpdatedAtUtc = _updatedAtUtc,
                Values = _values.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal),
            };
        }
    }

    public (bool Ok, List<string> Errors, SharedConfigSnapshot Snapshot) Replace(IDictionary<string, JsonElement>? raw)
    {
        var errors = new List<string>();
        var next = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        if (raw is not null)
        {
            foreach (var (k, v) in raw)
            {
                if (SharedConfigCatalog.TryValidate(k, v, out var canonical, out var normalized, out var err))
                    next[canonical] = normalized;
                else
                    errors.Add(err ?? $"Invalid setting '{k}'.");
            }
        }
        if (errors.Count > 0)
            return (false, errors, Snapshot());

        lock (_gate)
        {
            _values = next;
            _version++;
            _updatedAtUtc = _clock.UtcNow;
            _hash = SharedConfigCatalog.ComputeHash(_values);
            PersistLocked();
            return (true, errors, new SharedConfigSnapshot
            {
                SchemaVersion = SharedConfigSnapshot.CurrentSchemaVersion,
                Version = _version,
                Hash = _hash,
                UpdatedAtUtc = _updatedAtUtc,
                Values = _values.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal),
            });
        }
    }

    private void Load()
    {
        lock (_gate)
        {
            if (File.Exists(_path))
            {
                try
                {
                    var text = File.ReadAllText(_path);
                    var doc = JsonSerializer.Deserialize<SharedConfigSnapshot>(text, ReadJson);
                    if (doc is not null)
                    {
                        _values = SharedConfigCatalog.FilterAndValidate(doc.Values, out _);
                        _version = Math.Max(0, doc.Version);
                        _updatedAtUtc = doc.UpdatedAtUtc;
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                {
                    _values = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
                    _version = 0;
                    _updatedAtUtc = null;
                }
            }
            _hash = SharedConfigCatalog.ComputeHash(_values);
        }
    }

    private void PersistLocked()
    {
        var snap = new SharedConfigSnapshot
        {
            SchemaVersion = SharedConfigSnapshot.CurrentSchemaVersion,
            Version = _version,
            Hash = _hash,
            UpdatedAtUtc = _updatedAtUtc,
            Values = _values.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal),
        };
        SecureFile.Write(_path, JsonSerializer.Serialize(snap, WriteJson));
    }
}
