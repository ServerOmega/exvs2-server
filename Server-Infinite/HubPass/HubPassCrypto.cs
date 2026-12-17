using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServerInfinite.HubPass;

/// <summary>
/// [exvs2-lobbies 2026-11-20 card sign-in] The pass format shared with exvs2-lm-standin (Relay/CardSignin.cs); both sides
/// are tested against the same vectors. A pass request is signed by the card's own P-256 key; a pass is
/// base64url(claims JSON) "." base64url(ES256 over "exvs2-hub-pass-v1." + first part).
/// </summary>
public static class HubPassCrypto
{
    public const string PassScheme = "exvs2-hub-pass-v1";
    public const string RequestScheme = "exvs2-hub-pass-req-v1";
    public const int MaxClockSkewSeconds = 120;

    public sealed record PassRequest(
        [property: JsonPropertyName("card")] string? Card,
        [property: JsonPropertyName("ts")] long Ts,
        [property: JsonPropertyName("nonce")] string? Nonce,
        [property: JsonPropertyName("sig")] string? Sig);

    public sealed record PassClaims(
        [property: JsonPropertyName("v")] int V,
        [property: JsonPropertyName("iss")] string Iss,
        [property: JsonPropertyName("card")] string Card,
        [property: JsonPropertyName("iat")] long Iat,
        [property: JsonPropertyName("exp")] long Exp,
        // [2026-12-16 partner store] the store the card is paired into (left out when none, so plain passes are unchanged)
        [property: JsonPropertyName("store"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Store = null);

    public static string PassId(byte[] cardSpki) => B64(SHA256.HashData(cardSpki))[..22];
    public static string Fingerprint(byte[] spki) => B64(SHA256.HashData(spki));
    public static bool IsPassId(string? s) => s is { Length: 22 } && s.All(IsB64Char);
    public static bool IsIssuer(string? s) => s is { Length: >= 1 and <= 40 } && s.All(c => IsB64Char(c) || c == '.');
    public static bool IsStoreId(string? s) => s is { Length: 32 } && s.All(ch => ch is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
    public static bool IsNonce(string? s) => s is { Length: >= 16 and <= 64 } && s.All(IsB64Char);
    private static bool IsB64Char(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';

    public static byte[] RequestText(string passId, long unixSeconds, string nonce) =>
        Encoding.UTF8.GetBytes($"{RequestScheme}\n{passId}\n{unixSeconds}\n{nonce}");

    /// <summary>The pass id when the request is well formed, recent and signed by the card key it names; else null + why.</summary>
    public static string? CheckRequest(PassRequest? r, DateTimeOffset now, out string error)
    {
        error = "bad request";
        if (r is null || r.Card is not { Length: > 0 and <= 300 } || !IsNonce(r.Nonce) || r.Sig is not { Length: > 0 and <= 120 }) return null;
        if (Math.Abs(now.ToUnixTimeSeconds() - r.Ts) > MaxClockSkewSeconds) { error = "clock"; return null; }
        var spki = FromB64(r.Card);
        using var key = ImportPublic(spki);
        if (key is null) { error = "bad card key"; return null; }
        var id = PassId(spki!);
        var sig = FromB64(r.Sig);
        if (sig is not { Length: 64 } || !key.VerifyData(RequestText(id, r.Ts, r.Nonce!), sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
        { error = "bad signature"; return null; }
        error = "";
        return id;
    }

    public static string IssuePass(ECDsa issuerKey, string issuer, string passId, DateTimeOffset now, TimeSpan life)
        => IssuePass(issuerKey, issuer, passId, now, life, store: null);

    /// <summary>[2026-12-16] A pass that also names the partner store (32 lowercase hex) the card is paired into.</summary>
    public static string IssuePass(ECDsa issuerKey, string issuer, string passId, DateTimeOffset now, TimeSpan life, string? store)
    {
        if (!IsIssuer(issuer) || !IsPassId(passId)) throw new ArgumentException("bad issuer or pass id");
        if (store is not null && !IsStoreId(store)) throw new ArgumentException("bad partner store id");
        var body = B64(JsonSerializer.SerializeToUtf8Bytes(new PassClaims(1, issuer, passId, now.ToUnixTimeSeconds(), (now + life).ToUnixTimeSeconds(), store)));
        var sig = issuerKey.SignData(Encoding.ASCII.GetBytes(PassScheme + "." + body), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return body + "." + B64(sig);
    }

    /// <summary>Signature and claims check (tests and the e2e harness; hubs use exvs2-lm-standin's copy).</summary>
    public static PassClaims? VerifyPass(string pass, ECDsa issuerKey, DateTimeOffset now)
    {
        var dot = pass.IndexOf('.');
        if (dot <= 0) return null;
        var body = pass[..dot];
        var sig = FromB64(pass[(dot + 1)..]);
        if (sig is not { Length: 64 } || !issuerKey.VerifyData(Encoding.ASCII.GetBytes(PassScheme + "." + body), sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) return null;
        var c = JsonSerializer.Deserialize<PassClaims>(FromB64(body) ?? Array.Empty<byte>());
        return c is not null && c.Exp > now.ToUnixTimeSeconds() ? c : null;
    }

    public static ECDsa? ImportPublic(byte[]? spki)
    {
        if (spki is null || spki.Length is < 60 or > 200) return null;
        try
        {
            var k = ECDsa.Create();
            k.ImportSubjectPublicKeyInfo(spki, out var read);
            if (read != spki.Length || k.KeySize != 256) { k.Dispose(); return null; }
            return k;
        }
        catch (CryptographicException) { return null; }
    }

    public static string B64(ReadOnlySpan<byte> b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[]? FromB64(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Length > 8192) return null;
        var t = s.Trim().Replace('-', '+').Replace('_', '/');
        t = t.PadRight(t.Length + (4 - t.Length % 4) % 4, '=');
        try { return Convert.FromBase64String(t); } catch (FormatException) { return null; }
    }
}
