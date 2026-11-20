using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Exvs2.Master.Protocol;

namespace Exvs2.Master.Auth;

/// <summary>
/// Per-server signing keys issued by the master operator ({DataDir}/keys.json, owner-only). A key is shown once when
/// it is made (CLI "keys add" or the operator page) as a credential line "serverId:key" for the server's key file.
/// Disabling a key hides its server from the list and refuses its heartbeats at once.
/// </summary>
public sealed class KeyStore
{
    public sealed class ServerKey
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("label")] public string Label { get; set; } = "";
        [JsonPropertyName("key")] public string Key { get; set; } = "";
        [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
        [JsonPropertyName("createdAt")] public DateTime CreatedAt { get; set; }
        [JsonIgnore] public byte[] KeyBytes => MasterSigning.FromBase64Url(Key) ?? Array.Empty<byte>();
    }

    public sealed record Issued(string Id, string Label, string Credential);

    public const int LabelMax = 40;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _gate = new();
    private readonly string _path;
    private readonly IClock _clock;
    private List<ServerKey> _keys;

    public KeyStore(string path, IClock? clock = null)
    {
        _path = path;
        _clock = clock ?? new SystemClock();
        _keys = Load(path);
    }

    public string Path => _path;

    private static List<ServerKey> Load(string path)
    {
        if (!File.Exists(path)) return new();
        var list = JsonSerializer.Deserialize<List<ServerKey>>(File.ReadAllText(path)) ?? new();
        return list.Where(k => MasterSigning.IsServerId(k.Id) && k.KeyBytes.Length >= 16).ToList();
    }

    private void Save() => SecureFile.Write(_path, JsonSerializer.Serialize(_keys, Json));

    public IReadOnlyList<ServerKey> List() { lock (_gate) return _keys.Select(Copy).ToList(); }

    public ServerKey? Find(string? id)
    {
        if (!MasterSigning.IsServerId(id)) return null;
        lock (_gate) return _keys.FirstOrDefault(k => k.Id == id) is { } k ? Copy(k) : null;
    }

    private static ServerKey Copy(ServerKey k) => new() { Id = k.Id, Label = k.Label, Key = k.Key, Enabled = k.Enabled, CreatedAt = k.CreatedAt };

    public static string CleanLabel(string? label)
    {
        var s = new string((label ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return s.Length > LabelMax ? s[..LabelMax] : s;
    }

    public Issued Add(string? label)
    {
        var clean = CleanLabel(label);
        lock (_gate)
        {
            string id;
            do id = "srv-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant();
            while (_keys.Any(k => k.Id == id));
            var key = MasterSigning.Base64Url(RandomNumberGenerator.GetBytes(32));
            _keys.Add(new ServerKey { Id = id, Label = clean.Length > 0 ? clean : id, Key = key, Enabled = true, CreatedAt = _clock.UtcNow });
            Save();
            return new Issued(id, clean.Length > 0 ? clean : id, id + ":" + key);
        }
    }

    public bool SetEnabled(string id, bool enabled)
    {
        lock (_gate)
        {
            var k = _keys.FirstOrDefault(x => x.Id == id);
            if (k is null) return false;
            k.Enabled = enabled;
            Save();
            return true;
        }
    }

    public bool Rename(string id, string? label)
    {
        lock (_gate)
        {
            var k = _keys.FirstOrDefault(x => x.Id == id);
            var clean = CleanLabel(label);
            if (k is null || clean.Length == 0) return false;
            k.Label = clean;
            Save();
            return true;
        }
    }

    public bool Remove(string id)
    {
        lock (_gate)
        {
            if (_keys.RemoveAll(x => x.Id == id) == 0) return false;
            Save();
            return true;
        }
    }
}
