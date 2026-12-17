using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ServerInfinite.Models.Config;

namespace ServerInfinite.HubPass;

/// <summary>
/// [exvs2-lobbies 2026-11-20 card sign-in] Signs hub passes (POST /hub/pass) and publishes the public pass key
/// (GET /hub/pass-key). A card "registers" here the first time it gets a pass (cards.json: pass id, first / last
/// time, count). Limits: per-address request bucket (SecurityGuard), new cards per address per day, banned cards,
/// one use per request nonce. Nothing here touches stats, leaderboards or card data.
/// </summary>
public sealed class HubPassService
{
    public sealed record Result(int Status, string? Pass, long Exp, string? Error);

    public sealed class CardRow
    {
        [JsonPropertyName("first")] public DateTime FirstUtc { get; set; }
        [JsonPropertyName("last")] public DateTime LastUtc { get; set; }
        [JsonPropertyName("count")] public long Count { get; set; }
    }

    private readonly HubPassConfigurations _cfg;
    private readonly string _cardsPath;
    private readonly Func<DateTimeOffset> _now;
    private readonly ILogger? _log;
    private readonly Lazy<ECDsa> _key;
    private readonly object _gate = new();
    private Dictionary<string, CardRow>? _cards;
    private readonly ConcurrentDictionary<string, long> _nonces = new();
    private readonly Dictionary<string, (DateOnly Day, int New)> _newPerIp = new();
    private long _dirtyAt;

    public HubPassService(HubPassConfigurations cfg, string contentRoot, ILogger? log = null, Func<DateTimeOffset>? now = null)
    {
        _cfg = cfg;
        _log = log;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        var keyPath = Path.IsPathRooted(cfg.KeyFile) ? cfg.KeyFile : Path.Combine(contentRoot, cfg.KeyFile);
        _cardsPath = Path.IsPathRooted(cfg.CardsFile) ? cfg.CardsFile : Path.Combine(contentRoot, cfg.CardsFile);
        _key = new Lazy<ECDsa>(() => LoadOrCreate(keyPath));
    }

    public bool Enabled => _cfg.Enabled;

    /// <summary>[2026-12-16 partner store] The store a card (pass id) is paired into right now; its passes name it.</summary>
    public Func<string, string?>? StoreFor { get; set; }

    /// <summary>[2026-12-16] A card's signed request checked (signature, clock, used once) without issuing a pass:
    /// the pass id, or null + "clock" / why.</summary>
    public string? CheckCard(HubPassCrypto.PassRequest? req, out string why)
    {
        var now = _now();
        var id = HubPassCrypto.CheckRequest(req, now, out why);
        if (id is null) return null;
        if (_cfg.BannedCards.Contains(id)) { why = "banned"; return null; }
        if (!_nonces.TryAdd(id + "|" + req!.Nonce, now.ToUnixTimeSeconds())) { why = "used"; return null; }
        return id;
    }
    public ECDsa Key => _key.Value;
    public byte[] PublicKey => _key.Value.ExportSubjectPublicKeyInfo();
    public string Issuer => HubPassCrypto.IsIssuer(_cfg.IssuerId?.Trim()) ? _cfg.IssuerId.Trim() : "mm-" + HubPassCrypto.Fingerprint(PublicKey)[..8];

    public object KeyView() => new { iss = Issuer, alg = "ES256", publicKey = HubPassCrypto.B64(PublicKey), fingerprint = HubPassCrypto.Fingerprint(PublicKey) };

    public Result Issue(HubPassCrypto.PassRequest? req, string sourceIp)
    {
        if (!_cfg.Enabled) return new(404, null, 0, "hub passes are off on this server");
        var now = _now();
        var id = HubPassCrypto.CheckRequest(req, now, out var why);
        if (id is null) return new(why == "clock" ? 400 : 403, null, 0, why == "clock" ? "your PC's clock is more than 2 minutes off; fix the time and try again" : "the card's signature didn't check out");
        // A captured request can't be replayed for another pass (they expire in minutes anyway).
        var t = now.ToUnixTimeSeconds();
        if (_nonces.Count > 50_000) foreach (var k in _nonces.Where(x => x.Value < t - 2 * HubPassCrypto.MaxClockSkewSeconds).Select(x => x.Key).ToList()) _nonces.TryRemove(k, out _);
        if (!_nonces.TryAdd(id + "|" + req!.Nonce, t)) return new(403, null, 0, "that request was already used");
        if (_cfg.BannedCards.Contains(id)) return new(403, null, 0, "this card may not get hub passes here");
        lock (_gate)
        {
            var cards = Cards();
            if (!cards.TryGetValue(id, out var row))
            {
                var day = DateOnly.FromDateTime(now.UtcDateTime);
                var n = _newPerIp.TryGetValue(sourceIp, out var c) && c.Day == day ? c.New : 0;
                if (n >= Math.Max(1, _cfg.NewCardsPerIpPerDay)) return new(429, null, 0, "too many new cards from your address today; try again tomorrow");
                _newPerIp[sourceIp] = (day, n + 1);
                if (_newPerIp.Count > 10_000) foreach (var k in _newPerIp.Where(x => x.Value.Day != day).Select(x => x.Key).ToList()) _newPerIp.Remove(k);
                cards[id] = row = new CardRow { FirstUtc = now.UtcDateTime };
                _log?.LogInformation("hub pass: new card {Card}", id[..6]);
            }
            row.LastUtc = now.UtcDateTime;
            row.Count++;
            SaveSoon();
        }
        var life = TimeSpan.FromMinutes(Math.Clamp(_cfg.PassMinutes, 1, 60));
        string? store = null;
        try { store = StoreFor?.Invoke(id); } catch (Exception) { }
        return new(200, HubPassCrypto.IssuePass(Key, Issuer, id, now, life, HubPassCrypto.IsStoreId(store) ? store : null), (now + life).ToUnixTimeSeconds(), null);
    }

    public int CardCount { get { lock (_gate) return Cards().Count; } }

    private Dictionary<string, CardRow> Cards()
    {
        if (_cards is not null) return _cards;
        try { _cards = File.Exists(_cardsPath) ? JsonSerializer.Deserialize<Dictionary<string, CardRow>>(File.ReadAllText(_cardsPath)) : null; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { _log?.LogWarning("hub pass: can't read the cards file ({Type}); starting empty", ex.GetType().Name); }
        return _cards ??= new();
    }

    /// <summary>Writes cards.json at most every 10 s (under _gate).</summary>
    private void SaveSoon()
    {
        var now = Environment.TickCount64;
        if (now - _dirtyAt < 10_000 && File.Exists(_cardsPath)) return;
        _dirtyAt = now;
        Flush();
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (_cards is null) return;
            try { WriteOwnerOnly(_cardsPath, JsonSerializer.Serialize(_cards)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log?.LogWarning("hub pass: can't write the cards file ({Type})", ex.GetType().Name); }
        }
    }

    private static ECDsa LoadOrCreate(string path)
    {
        var k = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (File.Exists(path)) { k.ImportPkcs8PrivateKey(Convert.FromBase64String(File.ReadAllText(path).Trim()), out _); return k; }
        WriteOwnerOnly(path, Convert.ToBase64String(k.ExportPkcs8PrivateKey()) + "\n");
        return k;
    }

    private static void WriteOwnerOnly(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        if (!OperatingSystem.IsWindows()) { using (File.Create(tmp)) { } File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }
}
