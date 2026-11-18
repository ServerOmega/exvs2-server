using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ServerInfinite.LmRelay;

/// <summary>One card's LM pick and launcher pairing. No access code, chip id, join code, token or IP is stored.</summary>
public sealed class LmPreference
{
    public string? RelayName { get; set; }
    public DateTime? PairedUtc { get; set; }
    public string? LmId { get; set; }
    public string? LmName { get; set; }
    public int? Seat { get; set; }
    public bool IsPrivate { get; set; }
    public bool ApplyWhenIdle { get; set; }
    public DateTime? PickUtc { get; set; }
    /// <summary>The relay's pair code (web seat change). Proves the pairing came from that relay's PC; sent to the hub
    /// with each seat command, never shown, logged or returned.</summary>
    public string? SeatCode { get; set; }
}

/// <summary>
/// [exvs2-lobbies 2026-11-18] Per-card LM picks, keyed by <see cref="CardRef"/> (an HMAC of the card with a random
/// server key, so the file can't be turned back into access codes). Written atomically, user-only on Linux. This is
/// the card server's copy until the hub can store picks itself (docs/LM-BROWSER.md, "Hub changes").
/// </summary>
public sealed class LmPreferenceStore
{
    private readonly string? _path;
    private readonly byte[] _key;
    private readonly object _gate = new();
    private Dictionary<string, LmPreference> _byCard = new(StringComparer.Ordinal);
    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    /// <param name="path">State file, or null for memory only (tests).</param>
    /// <param name="key">HMAC key for card references (32 random bytes; see <see cref="LoadOrCreateKey"/>).</param>
    public LmPreferenceStore(string? path, byte[] key)
    {
        _path = string.IsNullOrWhiteSpace(path) ? null : path;
        _key = key.Length >= 16 ? key : throw new ArgumentException("key too short");
        Load();
    }

    public static byte[] LoadOrCreateKey(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                var b = Convert.FromBase64String(File.ReadAllText(path).Trim());
                if (b.Length >= 16) return b;
            }
            catch (FormatException) { }
        }
        var key = RandomNumberGenerator.GetBytes(32);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        WriteUserOnly(path, Convert.ToBase64String(key));
        return key;
    }

    /// <summary>Stable opaque id for a card: HMAC-SHA256(server key, chip id + access code), 32 hex chars.</summary>
    public string CardRef(string accessCode, string chipId)
    {
        using var h = new HMACSHA256(_key);
        var mac = h.ComputeHash(Encoding.UTF8.GetBytes("exvs2-lm-pick\n" + chipId + "\n" + accessCode));
        return Convert.ToHexString(mac, 0, 16).ToLowerInvariant();
    }

    public LmPreference? Get(string cardRef)
    {
        lock (_gate) return _byCard.TryGetValue(cardRef, out var p) ? Clone(p) : null;
    }

    /// <param name="seatCode">The relay's pair code, or null to keep the one saved for this same relay (a different
    /// relay name forgets it).</param>
    public LmPreference Pair(string cardRef, string relayName, string? seatCode = null)
    {
        lock (_gate)
        {
            var p = _byCard.TryGetValue(cardRef, out var e) ? e : (_byCard[cardRef] = new LmPreference());
            if (!string.Equals(p.RelayName, relayName, StringComparison.Ordinal)) p.SeatCode = null;
            if (!string.IsNullOrEmpty(seatCode)) p.SeatCode = seatCode;
            p.RelayName = relayName;
            p.PairedUtc = UtcNow();
            Save();
            return Clone(p);
        }
    }

    public LmPreference SetPick(string cardRef, string lmId, string? lmName, int? seat, bool isPrivate, bool applyWhenIdle)
    {
        lock (_gate)
        {
            var p = _byCard.TryGetValue(cardRef, out var e) ? e : (_byCard[cardRef] = new LmPreference());
            p.LmId = lmId; p.LmName = lmName; p.Seat = seat; p.IsPrivate = isPrivate; p.ApplyWhenIdle = applyWhenIdle;
            p.PickUtc = UtcNow();
            Save();
            return Clone(p);
        }
    }

    public LmPreference? ClearPick(string cardRef)
    {
        lock (_gate)
        {
            if (!_byCard.TryGetValue(cardRef, out var p)) return null;
            p.LmId = null; p.LmName = null; p.Seat = null; p.IsPrivate = false; p.ApplyWhenIdle = false; p.PickUtc = UtcNow();
            if (p.RelayName is null) _byCard.Remove(cardRef);
            Save();
            return Clone(p);
        }
    }

    public int Count { get { lock (_gate) return _byCard.Count; } }

    private static LmPreference Clone(LmPreference p) => new()
    {
        RelayName = p.RelayName, PairedUtc = p.PairedUtc, LmId = p.LmId, LmName = p.LmName, Seat = p.Seat,
        IsPrivate = p.IsPrivate, ApplyWhenIdle = p.ApplyWhenIdle, PickUtc = p.PickUtc, SeatCode = p.SeatCode,
    };

    private void Load()
    {
        if (_path is null || !File.Exists(_path)) return;
        try
        {
            var d = JsonSerializer.Deserialize<Dictionary<string, LmPreference>>(File.ReadAllText(_path));
            if (d is not null) _byCard = new Dictionary<string, LmPreference>(d, StringComparer.Ordinal);
        }
        catch (JsonException) { /* a broken file starts empty; it is rewritten on the next change */ }
        catch (IOException) { }
    }

    private void Save()
    {
        if (_path is null) return;
        var dir = Path.GetDirectoryName(Path.GetFullPath(_path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = _path + ".tmp";
        WriteUserOnly(tmp, JsonSerializer.Serialize(_byCard, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _path, overwrite: true);
    }

    private static void WriteUserOnly(string path, string text)
    {
        if (File.Exists(path)) File.Delete(path);
        var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        // Setting UnixCreateMode at all (even to null) throws PlatformNotSupportedException on Windows.
        if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var fs = new FileStream(path, opts);
        var b = Encoding.UTF8.GetBytes(text);
        fs.Write(b, 0, b.Length);
    }
}
