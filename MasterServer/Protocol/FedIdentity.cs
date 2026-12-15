// exvs2-lobbies 2026-11-20 federation F2 (docs/FEDERATION.md sections 4 and 13). Shared source: compiled into
// MasterServer and linked into Server-Infinite, so masters and servers sign and verify the same way.
// BCL only: ES256 (ECDSA P-256, IEEE P1363 signatures), SHA-256, a canonical JSON form (sorted keys, no whitespace).
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Exvs2.Master.Protocol;

/// <summary>Base64url and base32 helpers (no padding).</summary>
public static class FedB64
{
    public static string Url(ReadOnlySpan<byte> b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[]? FromUrl(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 8192) return null;
        var t = s.Replace('-', '+').Replace('_', '/');
        t = t.PadRight(t.Length + (4 - t.Length % 4) % 4, '=');
        try { return Convert.FromBase64String(t); } catch (FormatException) { return null; }
    }

    private const string B32 = "abcdefghijklmnopqrstuvwxyz234567";
    public static string Base32(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b; bits += 8;
            while (bits >= 5) { sb.Append(B32[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) sb.Append(B32[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }
}

/// <summary>
/// Canonical JSON: object keys sorted by ordinal UTF-16 order, no whitespace, numbers and strings as System.Text.Json
/// writes them. Both sides use this one function, so a signature over it is stable. Not a full RFC 8785 (JCS)
/// implementation (number formatting differs for non-integers); federation objects only carry integers, strings,
/// booleans, arrays and objects.
/// </summary>
public static class FedCanonical
{
    private static readonly JsonWriterOptions Opt = new() { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static byte[] Bytes(JsonNode? node, string? omitTopLevel = "sig")
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, Opt)) Write(w, node, omitTopLevel);
        return ms.ToArray();
    }

    private static void Write(Utf8JsonWriter w, JsonNode? n, string? omit)
    {
        switch (n)
        {
            case null: w.WriteNullValue(); break;
            case JsonObject o:
                w.WriteStartObject();
                foreach (var kv in o.Where(kv => kv.Key != omit).OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    w.WritePropertyName(kv.Key);
                    Write(w, kv.Value, null);
                }
                w.WriteEndObject();
                break;
            case JsonArray a:
                w.WriteStartArray();
                foreach (var x in a) Write(w, x, null);
                w.WriteEndArray();
                break;
            default: n.WriteTo(w); break;
        }
    }
}

/// <summary>A server's federation identity: an ES256 key pair. Server id = "srv1-" + base32(sha256(SPKI))[..20].</summary>
public sealed class FedKey : IDisposable
{
    public const string Alg = "es256";
    private readonly ECDsa _ec;
    public byte[] PublicSpki { get; }
    public string ServerId { get; }
    public string PublicB64 => FedB64.Url(PublicSpki);

    private FedKey(ECDsa ec)
    {
        _ec = ec;
        PublicSpki = ec.ExportSubjectPublicKeyInfo();
        ServerId = IdOf(PublicSpki);
    }

    public static FedKey Create() => new(ECDsa.Create(ECCurve.NamedCurves.nistP256));

    public static FedKey FromPkcs8(byte[] pkcs8)
    {
        var ec = ECDsa.Create();
        ec.ImportPkcs8PrivateKey(pkcs8, out _);
        if (ec.KeySize != 256) throw new CryptographicException("federation key must be P-256");
        return new FedKey(ec);
    }

    public byte[] ExportPkcs8() => _ec.ExportPkcs8PrivateKey();

    public static string IdOf(byte[] spki) => "srv1-" + FedB64.Base32(SHA256.HashData(spki))[..20];

    public string Sign(byte[] data) => FedB64.Url(_ec.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

    public static bool Verify(byte[] spki, byte[] data, string? sig)
    {
        var s = FedB64.FromUrl(sig);
        if (s is null || s.Length != 64) return false;
        try
        {
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(spki, out _);
            if (ec.KeySize != 256) return false;
            return ec.VerifyData(data, s, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException) { return false; }
    }

    public void Dispose() => _ec.Dispose();
}

/// <summary>Capability tokens for federation F2/F3 (in addition to <see cref="FedCaps"/>).</summary>
public static class FedCaps2
{
    /// <summary>Signs a self-certifying server descriptor (ES256) and signs peer requests with it.</summary>
    public const string Sign = "fed-sign-v1";
    /// <summary>Cross-server shared queues (tickets, two-phase room offers, signed match records).</summary>
    public const string Queues = "fed-queues-v1";
    /// <summary>[2026-11-25] Shares in-store searches (one shop's cabinets on different matchmakers meet in one room).</summary>
    public const string InStore = "fed-instore-v1";
    /// <summary>[2026-12-09] Per-room UDP relay for cabs that can't connect directly (relay part in /commit; the
    /// relay-v1 capability). A cross-server room uses the relay only when every server in it says so.</summary>
    public const string Relay = "fed-relay-v1";
    /// <summary>[2026-12-14 federated friends] Peer-to-peer friends between players' home servers (docs/FEDERATED-FRIENDS.md).</summary>
    public const string Friends = "fed-friends-v1";
    /// <summary>Master: stores descriptors and gossips them with other masters.</summary>
    public const string Gossip = "fed-gossip-v1";
}

/// <summary>A verified descriptor.</summary>
public sealed record FedDescriptorInfo(string ServerId, byte[] PublicSpki, long Seq, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt,
    string Endpoint, string Name, string Version, string GameVersion, int WireBlock, IReadOnlyList<string> Caps, bool SharedQueues, JsonObject Raw);

/// <summary>Self-signed server descriptors (docs/FEDERATION.md 4.2) and signed requests (4.3).</summary>
public static class FedDescriptor
{
    public const string Type = "exvs2.descriptor";
    public const int MaxBytes = 8192;
    /// <summary>A descriptor is valid this long after it was issued (servers re-issue every hour).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    public static JsonObject Build(FedKey key, long seq, DateTimeOffset issuedAt, string endpoint, string name, string version,
        string gameVersion, int wireBlock, IEnumerable<string> caps, bool sharedQueues)
    {
        var o = new JsonObject
        {
            ["type"] = Type, ["v"] = 1, ["serverId"] = key.ServerId, ["seq"] = seq,
            ["issuedAt"] = issuedAt.ToUnixTimeSeconds(), ["expiresAt"] = (issuedAt + Lifetime).ToUnixTimeSeconds(),
            ["key"] = new JsonObject { ["alg"] = FedKey.Alg, ["pub"] = key.PublicB64 },
            ["endpoint"] = endpoint ?? "", ["name"] = name ?? "", ["version"] = version ?? "", ["gameVersion"] = gameVersion ?? "",
            ["wireBlock"] = wireBlock,
            ["caps"] = new JsonArray(caps.Distinct().OrderBy(c => c, StringComparer.Ordinal).Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
            ["policy"] = new JsonObject { ["sharedQueues"] = sharedQueues },
        };
        o["sig"] = key.Sign(FedCanonical.Bytes(o));
        return o;
    }

    /// <summary>Checks type, the self-certifying id (id = hash of the key), the signature and the validity window.</summary>
    public static bool TryVerify(JsonNode? node, DateTimeOffset now, out FedDescriptorInfo? info, out string error)
    {
        info = null; error = "";
        try
        {
            if (node is not JsonObject o) { error = "not an object"; return false; }
            if (FedCanonical.Bytes(o, null).Length > MaxBytes) { error = "too large"; return false; }
            if ((string?)o["type"] != Type || (int?)o["v"] != 1) { error = "type"; return false; }
            var id = (string?)o["serverId"] ?? "";
            var key = o["key"] as JsonObject;
            if ((string?)key?["alg"] != FedKey.Alg) { error = "alg"; return false; }
            var spki = FedB64.FromUrl((string?)key?["pub"]);
            if (spki is null || FedKey.IdOf(spki) != id) { error = "id does not match key"; return false; }
            if (!FedKey.Verify(spki, FedCanonical.Bytes(o), (string?)o["sig"])) { error = "bad signature"; return false; }
            var issued = DateTimeOffset.FromUnixTimeSeconds((long?)o["issuedAt"] ?? 0);
            var expires = DateTimeOffset.FromUnixTimeSeconds((long?)o["expiresAt"] ?? 0);
            if (issued > now + TimeSpan.FromMinutes(5)) { error = "issued in the future"; return false; }
            if (expires <= now || expires - issued > Lifetime + TimeSpan.FromMinutes(1)) { error = "expired"; return false; }
            var caps = (o["caps"] as JsonArray)?.Select(x => (string?)x ?? "").Where(x => x.Length is > 0 and <= 40).Take(32).ToList() ?? new List<string>();
            info = new FedDescriptorInfo(id, spki, (long?)o["seq"] ?? 0, issued, expires, (string?)o["endpoint"] ?? "", (string?)o["name"] ?? "",
                (string?)o["version"] ?? "", (string?)o["gameVersion"] ?? "", (int?)o["wireBlock"] ?? 0, caps,
                (bool?)o["policy"]?["sharedQueues"] ?? false, o);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException or OverflowException)
        {
            error = "malformed: " + ex.GetType().Name;
            return false;
        }
    }
}

/// <summary>Signed peer requests and replies (docs/FEDERATION.md 4.3). The audience is the RECEIVER's server id (not
/// an HTTP Host header), so a request signed for one peer can't be replayed at another, and no proxy / forwarding
/// header takes part in authentication.</summary>
public static class FedSigning
{
    public const string Scheme = "exvs2-fed-v1";
    public const string HeaderServer = "X-Fed-Server";
    public const string HeaderAudience = "X-Fed-Audience";
    public const string HeaderTimestamp = "X-Fed-Timestamp";
    public const string HeaderNonce = "X-Fed-Nonce";
    public const string HeaderSignature = "X-Fed-Signature";
    public const int MaxBodyBytes = 262_144;

    public static string BodyHash(ReadOnlySpan<byte> body) => Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();

    public static byte[] RequestString(string method, string audience, string path, long ts, string nonce, ReadOnlySpan<byte> body) =>
        Encoding.UTF8.GetBytes($"{Scheme}\n{method.ToUpperInvariant()}\n{audience}\n{path}\n{ts}\n{nonce}\n{BodyHash(body)}");

    public static byte[] ReplyString(string requester, string nonce, int status, ReadOnlySpan<byte> body) =>
        Encoding.UTF8.GetBytes($"{Scheme}-reply\n{requester}\n{nonce}\n{status}\n{BodyHash(body)}");

    public static string NewNonce() => FedB64.Url(RandomNumberGenerator.GetBytes(18));

    public static bool NonceOk(string? n) => n is { Length: >= 16 and <= 64 } && n.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
