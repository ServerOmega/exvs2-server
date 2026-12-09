// [2026-11-24 security audit H1] Card proof for /tag calls (docs/TAG-KEYS.md "Card proof").
// A Client signs each /tag request that acts for one of its cards with that card's sign-in key (the same P-256 key the
// hub card sign-in uses, derived from the card's owner key, so the same card proves itself the same way on every
// Client). The matchmaker binds the pilot to the card on the first valid proof; after that only that card may act for
// the pilot, through any card server key. Older Clients send no proof and keep the old first-use rules.
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using ServerInfinite.HubPass;

namespace ServerInfinite.Matchmaking;

public enum PilotProofMode
{
    /// <summary>The proof header is ignored and no binding is consulted (the behaviour before 2026-11-24).</summary>
    Off,
    /// <summary>Default. A valid proof binds the pilot to its card; a bound pilot needs its card's proof. Pilots that
    /// never sent a proof (older Clients, other card servers) keep the old rules, so nothing changes for them.</summary>
    Bind,
    /// <summary>Like Bind, and an untrusted key without a server id (exvs2-client) must prove every pilot it acts for.
    /// Turn on only once every Client on this matchmaker sends proofs (older Clients get 403 pilot-proof-required).</summary>
    Require,
}

public static class PilotProof
{
    public const string Header = "X-Pilot-Proof";
    public const string BodyHashItem = "exvs2.bodySha256";
    internal const string VerifiedItem = "exvs2.verifiedPilotProofs";
    public const string Scheme = "exvs2-tag-pilot-v1";
    /// <summary>Bodies up to this size are hashed for the proof (bigger requests can't carry one).</summary>
    public const int MaxBodyBytes = 256 * 1024;
    public const int MaxProofsPerRequest = 4;

    public static PilotProofMode ParseMode(string? s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "off" or "false" or "none" => PilotProofMode.Off,
        "require" or "required" => PilotProofMode.Require,
        _ => PilotProofMode.Bind,   // empty / unknown = the safe default that changes nothing for older Clients
    };

    /// <summary>The text a card signs. Path is the request path from "/tag" on (no query).</summary>
    public static byte[] Text(uint pilotId, string method, string path, long unixSeconds, string nonce, string bodySha256Hex) =>
        Encoding.UTF8.GetBytes($"{Scheme}\n{pilotId}\n{method.ToUpperInvariant()}\n{TagPath(path)}\n{unixSeconds}\n{nonce}\n{bodySha256Hex.ToLowerInvariant()}");

    public static string TagPath(string path)
    {
        var i = path.IndexOf("/tag", StringComparison.OrdinalIgnoreCase);
        return i < 0 ? path : path[i..];
    }

    public static string BodyHash(ReadOnlySpan<byte> body) => Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();

    /// <summary>One proof: <c>v1.{pilot}.{card SPKI b64url}.{unix seconds}.{nonce b64url}.{ES256 P1363 sig b64url}</c>.</summary>
    public static string Make(ECDsa cardKey, uint pilotId, string method, string path, long unixSeconds, string nonce, string bodySha256Hex)
    {
        var spki = cardKey.ExportSubjectPublicKeyInfo();
        var sig = cardKey.SignData(Text(pilotId, method, path, unixSeconds, nonce, bodySha256Hex), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"v1.{pilotId}.{HubPassCrypto.B64(spki)}.{unixSeconds}.{nonce}.{HubPassCrypto.B64(sig)}";
    }

    public sealed record Checked(uint PilotId, string PassId);

    /// <summary>Verifies every proof in the header. Proofs map pilot -> card pass id. <paramref name="error"/> is set (and
    /// the result is null) when any proof is malformed, stale, replayed or doesn't verify: a request never silently
    /// falls back to "no proof".</summary>
    public static Dictionary<uint, string>? CheckAll(string? header, string method, string path, string? bodySha256Hex,
        DateTimeOffset now, int maxSkewSeconds, NonceCache nonces, out string? error)
    {
        error = null;
        var map = new Dictionary<uint, string>();
        if (string.IsNullOrWhiteSpace(header)) return map;
        var items = header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (items.Length > MaxProofsPerRequest) { error = "too many proofs"; return null; }
        if (bodySha256Hex is null) { error = "body too large for a proof"; return null; }
        foreach (var item in items)
        {
            var c = CheckOne(item, method, path, bodySha256Hex, now, maxSkewSeconds, nonces, out error);
            if (c is null) return null;
            if (map.TryGetValue(c.PilotId, out var other) && other != c.PassId) { error = "two cards for one pilot"; return null; }
            map[c.PilotId] = c.PassId;
        }
        return map;
    }

    public static Checked? CheckOne(string item, string method, string path, string bodySha256Hex, DateTimeOffset now, int maxSkewSeconds,
        NonceCache nonces, out string? error)
    {
        error = "malformed proof";
        if (item.Length > 600) return null;
        var parts = item.Split('.');
        if (parts.Length != 6 || parts[0] != "v1") return null;
        if (!uint.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pilot) || pilot == 0) return null;
        if (!long.TryParse(parts[3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ts)) return null;
        var nonce = parts[4];
        if (!HubPassCrypto.IsNonce(nonce)) return null;
        var spki = HubPassCrypto.FromB64(parts[2]);
        var sig = HubPassCrypto.FromB64(parts[5]);
        if (spki is null || sig is not { Length: 64 }) return null;
        if (Math.Abs(now.ToUnixTimeSeconds() - ts) > maxSkewSeconds) { error = "clock"; return null; }
        using var key = HubPassCrypto.ImportPublic(spki);
        if (key is null) return null;
        bool ok;
        try { ok = key.VerifyData(Text(pilot, method, path, ts, nonce, bodySha256Hex), sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation); }
        catch (CryptographicException) { ok = false; }
        if (!ok) { error = "signature"; return null; }
        var passId = HubPassCrypto.PassId(spki);
        if (!nonces.TryUse(passId + "|" + nonce, now.ToUnixTimeSeconds() + 2L * maxSkewSeconds)) { error = "replayed"; return null; }
        error = null;
        return new Checked(pilot, passId);
    }
}

/// <summary>Nonces seen within the clock window (a captured proof can't be sent again).</summary>
public sealed class NonceCache(int max = 200_000)
{
    private readonly ConcurrentDictionary<string, long> _seen = new();

    public bool TryUse(string key, long expiresUnix)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (_seen.Count >= max)
            foreach (var kv in _seen) if (kv.Value < now) _seen.TryRemove(kv.Key, out _);
        if (_seen.Count >= max) _seen.Clear();   // flooded with fresh nonces: forget rather than refuse every Client
        return _seen.TryAdd(key, expiresUnix);
    }
}
