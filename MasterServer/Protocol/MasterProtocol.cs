// exvs2-lobbies 2026-11-19: EXVS2 master server wire protocol (docs/MASTER-SERVER.md). Shared source: this file is
// compiled into MasterServer and linked into Server-Infinite, so both sides sign and read the same way.
// No dependencies beyond the BCL.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Exvs2.Master.Protocol;

/// <summary>One heartbeat from a matchmaking server (POST /api/v1/heartbeat, signed). Totals only: never card ids,
/// names of players, access codes, serials, join codes or tokens.</summary>
public sealed class HeartbeatRequest
{
    /// <summary>Display name in the server browser.</summary>
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    /// <summary>Free-form region label, e.g. "US-West", "JP", "EU".</summary>
    [JsonPropertyName("region")] public string Region { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    /// <summary>Public base URL players add to their server browser, e.g. "http://mm.example.net:28080". The master
    /// derives /status, /players and /match from it.</summary>
    [JsonPropertyName("endpoint")] public string Endpoint { get; set; } = "";
    /// <summary>Server program version ("0.7.0+abc1234").</summary>
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    /// <summary>Game version the server targets ("IB-1.13-b106547").</summary>
    [JsonPropertyName("gameVersion")] public string GameVersion { get; set; } = "";
    [JsonPropertyName("online")] public int Online { get; set; }
    [JsonPropertyName("searching")] public int Searching { get; set; }
    [JsonPropertyName("inMatch")] public int InMatch { get; set; }
    [JsonPropertyName("matches")] public int Matches { get; set; }
    /// <summary>Public LMs only (summary). Private LMs and join codes are never sent.</summary>
    [JsonPropertyName("lms")] public List<LmSummary> Lms { get; set; } = new();
    /// <summary>Opt-in: false = keep the registration alive but leave this server off the public list.</summary>
    [JsonPropertyName("listed")] public bool Listed { get; set; } = true;
    /// <summary>Phase 2 hint (not used yet): the server would join shared queues if the master offered them.</summary>
    [JsonPropertyName("sharedQueues")] public bool SharedQueues { get; set; }
    /// <summary>The server's run id (changes on restart).</summary>
    [JsonPropertyName("boot")] public string? Boot { get; set; }
    /// <summary>[2026-11-20] Whether this server enforces players' wired / Wi-Fi filters (server policy only: never a
    /// player's adapter, link stats or filter choice). Null = older server that doesn't say.</summary>
    [JsonPropertyName("connFilter")] public ConnFilterInfo? ConnFilter { get; set; }
    /// <summary>[2026-11-20 region] Fixed region tag (RegionCodes: NA, EU, JP, ...); "" = not set. Players of this
    /// server show it next to their name.</summary>
    [JsonPropertyName("regionCode")] public string? RegionCode { get; set; }
    /// <summary>[2026-11-20 F1] Federation capabilities (docs/FEDERATION.md), e.g. "multi-master-v1". Unknown ones are
    /// dropped by the master.</summary>
    [JsonPropertyName("caps")] public List<string>? Caps { get; set; }
    /// <summary>[2026-11-20 F2] The server's self-signed descriptor (FedDescriptor), stored and gossiped by masters that
    /// know it. Older masters ignore it.</summary>
    [JsonPropertyName("descriptor")] public JsonObject? Descriptor { get; set; }
    /// <summary>[2026-11-20 card sign-in] The relay hub's public address (opt-in, MasterServer.ShareHub), so a player with
    /// only the master list can fill in the hub. Never a token or code: only host, port, the hub's public key
    /// fingerprint and whether it takes card sign-in (passes from this server's POST /hub/pass).</summary>
    [JsonPropertyName("hub")] public HubInfo? Hub { get; set; }
    /// <summary>[2026-12-08 cross-match links] Federation ids ("srv1-...") of the peers this server can reach right now (both
    /// sides list each other and the signed link answers). Null = an older server that doesn't say; empty = none. The master
    /// counts two servers as cross-matching only when each one lists the other here. Ids only: never an address or a key.</summary>
    [JsonPropertyName("fedLinks"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? FedLinks { get; set; }
}

/// <summary>[2026-11-20 card sign-in] Where a server's LM relay hub is, for the Client's Relay mode (docs/LM-HUB.md "Card sign-in").</summary>
public sealed class HubInfo
{
    /// <summary>Host name or IP players connect to (no scheme, no port).</summary>
    [JsonPropertyName("host")] public string Host { get; set; } = "";
    [JsonPropertyName("port")] public int Port { get; set; } = 48100;
    /// <summary>The hub accepts card sign-in (no relay token needed): get a pass from this server's endpoint + /hub/pass.</summary>
    [JsonPropertyName("cardSignin")] public bool CardSignin { get; set; }
    /// <summary>base64url(SHA-256(hub identity public key)), 43 chars; the Client checks the hub's handshake signature against it.</summary>
    [JsonPropertyName("hubKey")] public string? HubKey { get; set; }

    public static bool IsFingerprint(string? s) => s is { Length: 43 } && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>Host rule: a DNS name (letters, digits, '-', '.', at least one dot) or an IP literal, at most 253 chars.</summary>
    public static string? CleanHost(string? raw)
    {
        var h = (raw ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (h.StartsWith('[') && h.EndsWith(']')) h = h[1..^1];
        if (h.Length is 0 or > 253) return null;
        if (System.Net.IPAddress.TryParse(h, out var ip)) return ip.ToString();
        if (!h.Contains('.') || h.Split('.').Any(l => l.Length is 0 or > 63 || l.StartsWith('-') || l.EndsWith('-') || !l.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))) return null;
        return h;
    }

    /// <summary>A cleaned copy, or null when the host or port is unusable. Card sign-in needs a valid key fingerprint.</summary>
    public HubInfo? Cleaned()
    {
        var host = CleanHost(Host);
        if (host is null || Port is < 1 or > 65535) return null;
        var key = IsFingerprint(HubKey) ? HubKey : null;
        return new HubInfo { Host = host, Port = Port, HubKey = key, CardSignin = CardSignin && key is not null };
    }
}

/// <summary>[2026-11-20 F1] Capability tokens a server may announce (docs/FEDERATION.md section 12).</summary>
public static class FedCaps
{
    /// <summary>Publishes to several masters (MasterServer.Urls) and is safe to list on all of them.</summary>
    public const string MultiMaster = "multi-master-v1";
    public static readonly string[] Known = { MultiMaster, FedCaps2.Sign, FedCaps2.Queues };
    public static List<string> Clean(IEnumerable<string>? caps) =>
        (caps ?? Array.Empty<string>()).Where(c => Known.Contains(c, StringComparer.Ordinal)).Distinct().ToList();
}

/// <summary>[2026-11-20] A server's connection-filter policy (ONLINE_MATCHMAKING.md "Connection filter").</summary>
public sealed class ConnFilterInfo
{
    /// <summary>The matchmaker honors players' Anyone / Wired or unknown / Wired only choice.</summary>
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    /// <summary>"Wired" counts only after the server's own UDP link probes agree.</summary>
    [JsonPropertyName("verifiedWired")] public bool VerifiedWired { get; set; }
    /// <summary>The filter is dropped after this long searching (0 = never).</summary>
    [JsonPropertyName("widenAfterSeconds")] public int WidenAfterSeconds { get; set; }
    /// <summary>[2026-11-20 quality] Players' "minimum bars" (Any / 3+ / 4+ / 5) filter is honored.</summary>
    [JsonPropertyName("bars")] public bool Bars { get; set; }
    /// <summary>[2026-11-20 quality] Widening steps in seconds (each loosens one level; the last drops filters). Empty = never.</summary>
    [JsonPropertyName("widenSteps")] public int[]? WidenSteps { get; set; }
    /// <summary>[2026-11-20 quality] Players may choose "never widen".</summary>
    [JsonPropertyName("allowNeverWiden")] public bool AllowNeverWiden { get; set; }
    /// <summary>[2026-11-20 quality] Estimated pair RTT cap in ms (0 = off).</summary>
    [JsonPropertyName("maxPairRttMs")] public int MaxPairRttMs { get; set; }

    /// <summary>A cleaned copy: nothing enabled unless the filter is, at most 4 ascending steps of 1..3600 s.</summary>
    public ConnFilterInfo Cleaned() => new()
    {
        Enabled = Enabled,
        VerifiedWired = Enabled && VerifiedWired,
        WidenAfterSeconds = Math.Clamp(WidenAfterSeconds, 0, 3600),
        Bars = Enabled && Bars,
        WidenSteps = Enabled && WidenSteps is { Length: > 0 } w ? w.Where(x => x > 0).Select(x => Math.Min(x, 3600)).Distinct().OrderBy(x => x).Take(4).ToArray() : null,
        AllowNeverWiden = Enabled && AllowNeverWiden,
        MaxPairRttMs = Enabled ? Math.Clamp(MaxPairRttMs, 0, 1000) : 0,
    };
}

public sealed class LmSummary
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("maxCabs")] public int MaxCabs { get; set; }
    [JsonPropertyName("group")] public string? Group { get; set; }
}

public sealed class HeartbeatReply
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("serverId")] public string ServerId { get; set; } = "";
    [JsonPropertyName("listed")] public bool Listed { get; set; }
    /// <summary>How often the master wants heartbeats (seconds).</summary>
    [JsonPropertyName("heartbeatSeconds")] public int HeartbeatSeconds { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("warnings")] public List<string> Warnings { get; set; } = new();
    /// <summary>Phase 3/4 hooks: newest versions the master knows about (empty until those phases ship).</summary>
    [JsonPropertyName("latestServerVersion")] public string? LatestServerVersion { get; set; }
    [JsonPropertyName("latestGameDataVersion")] public string? LatestGameDataVersion { get; set; }
}

/// <summary>One row of the public list (GET /api/v1/servers).</summary>
public sealed class ServerListEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("region")] public string Region { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("endpoint")] public string Endpoint { get; set; } = "";
    [JsonPropertyName("matchUrl")] public string MatchUrl { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("gameVersion")] public string GameVersion { get; set; } = "";
    [JsonPropertyName("online")] public int Online { get; set; }
    [JsonPropertyName("searching")] public int Searching { get; set; }
    [JsonPropertyName("inMatch")] public int InMatch { get; set; }
    [JsonPropertyName("matches")] public int Matches { get; set; }
    [JsonPropertyName("lms")] public List<LmSummary> Lms { get; set; } = new();
    [JsonPropertyName("firstSeen")] public DateTime FirstSeen { get; set; }
    [JsonPropertyName("lastSeen")] public DateTime LastSeen { get; set; }
    /// <summary>True once the master reached the endpoint's /status itself (when endpoint checks are on).</summary>
    [JsonPropertyName("verified")] public bool Verified { get; set; }
    /// <summary>[2026-11-20] Connection-filter policy (null = the server didn't say).</summary>
    [JsonPropertyName("connFilter")] public ConnFilterInfo? ConnFilter { get; set; }
    /// <summary>[2026-11-20 region] Fixed region tag or "" (free-form label stays in <c>region</c>).</summary>
    [JsonPropertyName("regionCode")] public string RegionCode { get; set; } = "";
    /// <summary>[2026-11-20 F1] Capability tokens (FedCaps).</summary>
    [JsonPropertyName("caps")] public List<string> Caps { get; set; } = new();
    /// <summary>[2026-11-20 card sign-in] The server's relay hub (null = not shared).</summary>
    [JsonPropertyName("hub")] public HubInfo? Hub { get; set; }
    /// <summary>[2026-12-08 cross-match links] Which listed servers this one cross-matches with. Absent = the master doesn't know
    /// (older server, or a relayed row); older Clients ignore it.</summary>
    [JsonPropertyName("crossMatch"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CrossMatchInfo? CrossMatch { get; set; }
    /// <summary>[2026-11-23 fed-release] Null = registered on this master; else the peer master's host it came from.</summary>
    [JsonPropertyName("relayedBy"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? RelayedBy { get; set; }
    /// <summary>[2026-12-13 master-list peers] The federation id ("srv1-...", the hash of its key) from the server's own
    /// self-signed descriptor in its heartbeat; null = none. Matchmakers that auto-peer from this list pin the key by it.</summary>
    [JsonPropertyName("fedId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FedId { get; set; }
}

/// <summary>[2026-12-08 cross-match links] Public link info of one listed server. <c>group</c> is the same for every server in one
/// connected group (the lowest server id in it), "" when linked to nothing; <c>with</c> lists the listed servers it is directly
/// linked to (their list ids). Only mutual, healthy links count.</summary>
public sealed class CrossMatchInfo
{
    [JsonPropertyName("group")] public string Group { get; set; } = "";
    [JsonPropertyName("with")] public List<string> With { get; set; } = new();
}

public sealed class ServerListReply
{
    [JsonPropertyName("service")] public string Service { get; set; } = MasterSigning.ServiceName;
    [JsonPropertyName("updatedAt")] public DateTime UpdatedAt { get; set; }
    [JsonPropertyName("count")] public int Count { get; set; }
    [JsonPropertyName("servers")] public List<ServerListEntry> Servers { get; set; } = new();
}

/// <summary>
/// Request signing for server -> master calls. Each server has an id and a secret key issued by the master operator.
/// Headers: X-Master-Server (id), X-Master-Timestamp (unix seconds), X-Master-Nonce (random, 16-64 chars [A-Za-z0-9_-]),
/// X-Master-Signature = base64url(HMAC-SHA256(key, "exvs2-master-v1\n{METHOD}\n{path}\n{timestamp}\n{nonce}\n{sha256hex(body)}")).
/// The master refuses old timestamps and reused nonces, so a captured request cannot be replayed.
/// </summary>
public static class MasterSigning
{
    public const string ServiceName = "exvs2-master";
    public const string Scheme = "exvs2-master-v1";
    public const string HeaderServer = "X-Master-Server";
    public const string HeaderTimestamp = "X-Master-Timestamp";
    public const string HeaderNonce = "X-Master-Nonce";
    public const string HeaderSignature = "X-Master-Signature";
    public const string HeartbeatPath = "/api/v1/heartbeat";
    public const string DeregisterPath = "/api/v1/deregister";
    public const string ListPath = "/api/v1/servers";
    /// <summary>[2026-11-20 F3] Verified self-signed server descriptors this master knows (own heartbeats + gossip).</summary>
    public const string DescriptorsPath = "/api/v1/descriptors";
    /// <summary>Shared ban list (hashes, reasons, timeout ends). GET is the list; POST publishes one server's own rows.</summary>
    public const string BansPath = "/api/v1/bans";
    public const string SharedConfigPath = "/api/v1/shared-config";

    public static string BodyHash(ReadOnlySpan<byte> body) => Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();

    public static string Canonical(string method, string path, long timestamp, string nonce, string bodyHash) =>
        $"{Scheme}\n{method.ToUpperInvariant()}\n{path}\n{timestamp}\n{nonce}\n{bodyHash}";

    public static string Sign(byte[] key, string method, string path, long timestamp, string nonce, ReadOnlySpan<byte> body)
    {
        var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(Canonical(method, path, timestamp, nonce, BodyHash(body))));
        return Base64Url(mac);
    }

    public static bool Verify(byte[] key, string method, string path, long timestamp, string nonce, ReadOnlySpan<byte> body, string signature)
    {
        var expected = Encoding.ASCII.GetBytes(Sign(key, method, path, timestamp, nonce, body));
        var given = Encoding.ASCII.GetBytes(signature ?? "");
        return CryptographicOperations.FixedTimeEquals(expected, given);
    }

    public static string NewNonce() => Base64Url(RandomNumberGenerator.GetBytes(18));

    public static string Base64Url(ReadOnlySpan<byte> b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[]? FromBase64Url(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = s.Trim().Replace('-', '+').Replace('_', '/');
        t = t.PadRight(t.Length + (4 - t.Length % 4) % 4, '=');
        try { return Convert.FromBase64String(t); } catch (FormatException) { return null; }
    }

    public static bool IsNonce(string? n) =>
        n is { Length: >= 16 and <= 64 } && n.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>The credential file a server keeps (written by the master's "keys add"): "serverId:key" on one line.</summary>
    public static bool TryParseCredential(string? text, out string serverId, out byte[] key)
    {
        serverId = ""; key = Array.Empty<byte>();
        var line = (text ?? "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
        if (line is null) return false;
        var i = line.IndexOf(':');
        if (i <= 0) return false;
        var id = line[..i].Trim();
        var k = FromBase64Url(line[(i + 1)..]);
        if (!IsServerId(id) || k is null || k.Length < 16) return false;
        serverId = id; key = k;
        return true;
    }

    public static bool IsServerId(string? id) =>
        id is { Length: >= 3 and <= 40 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
