using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ServerInfinite.Lobbies;

/// <summary>
/// [exvs2-lobbies 2026-11-17] Structured match events (docs/EVENTS.md, schema v1): one JSON object per line in
/// <c>Logs/events/events-YYYYMMDD.jsonl</c>, next to (not instead of) the text logs. Logging only: no reply to a
/// cabinet changes.
///
/// Privacy rules (enforced here and by Tests/Matchmaking.Tests/StructuredEventTests.cs):
/// * never card ids, chip ids, access codes, session ids, tokens, tag secrets, partner codes, am ids / pilot ids;
/// * a cabinet is <c>cab</c> = short hash of its pcb serial (same on every component, so events can be joined);
/// * an IP address is only ever a short salted hash (<c>ip</c>); free text is scrubbed of IPv4 addresses and
///   card fields before it is written.
/// </summary>
public sealed class EventRecord
{
    public const int SchemaVersion = 1;

    public EventRecord(string src, string ev)
    {
        Src = src;
        Ev = ev;
    }

    /// <summary>"mm" (matchmaker), "card" (card server), "tool".</summary>
    public string Src { get; }
    /// <summary>Event name, see <see cref="EventNames"/>.</summary>
    public string Ev { get; }
    /// <summary>Wall-clock time; set by the sink when null.</summary>
    public DateTimeOffset? At { get; set; }
    public List<KeyValuePair<string, object?>> Fields { get; } = new(8);

    public EventRecord With(string key, object? value)
    {
        if (value is null) return this;
        if (value is string s && s.Length == 0) return this;
        Fields.Add(new(key, value));
        return this;
    }

    public object? Get(string key)
    {
        foreach (var kv in Fields)
            if (kv.Key == key) return kv.Value;
        return null;
    }
}

/// <summary>Where events go. Implementations must never block the caller on disk.</summary>
public interface IEventSink
{
    bool Enabled { get; }
    void Emit(EventRecord e);
}

public sealed class NullEventSink : IEventSink
{
    public static readonly NullEventSink Instance = new();
    public bool Enabled => false;
    public void Emit(EventRecord e) { }
}

/// <summary>Collects events in memory (tests, the overhead benchmark).</summary>
public sealed class ListEventSink : IEventSink
{
    private readonly object _gate = new();
    public List<EventRecord> Events { get; } = new();
    public bool Enabled => true;
    public void Emit(EventRecord e)
    {
        e.At ??= DateTimeOffset.Now;
        lock (_gate) Events.Add(e);
    }
    public List<EventRecord> Snapshot() { lock (_gate) return Events.ToList(); }
}

/// <summary>Ids that are safe to log: short hashes and the match id.</summary>
public static class EventIds
{
    private static byte[] _ipSalt = RandomNumberGenerator.GetBytes(16);

    /// <summary>
    /// Salt for IP hashes. Each server keeps its own (Logs/events/.salt), so an IP hash only matches within one
    /// server's logs and can't be looked up in a table of all IPv4 addresses without that file.
    /// </summary>
    public static void SetIpSalt(byte[] salt)
    {
        if (salt is { Length: >= 8 }) _ipSalt = salt.ToArray();
    }

    /// <summary>
    /// Cabinet key: "c" + 8 hex of SHA-256("exvs2-ev1|cab|" + serial). Unsalted on purpose so the matchmaker, the card
    /// server and the launcher (which knows its own cabs' serials) compute the same key. Serials are not secrets
    /// (the text logs already print their last 4 characters).
    /// </summary>
    public static string? Cab(string? pcbSerial)
    {
        if (string.IsNullOrWhiteSpace(pcbSerial)) return null;
        if (CabCache.TryGetValue(pcbSerial, out var known)) return known;
        var s = pcbSerial.Trim();
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes("exvs2-ev1|cab|" + s.ToUpperInvariant()), hash);
        var key = "c" + Convert.ToHexString(hash[..4]).ToLowerInvariant();
        if (CabCache.Count > 10000) CabCache.Clear();
        CabCache[pcbSerial] = key;
        return key;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> CabCache = new(StringComparer.Ordinal);

    /// <summary>IP key: "i" + 8 hex of HMAC-SHA-256(salt, ip). Null / empty / 0.0.0.0 = null.</summary>
    public static string? Ip(string? ip)
    {
        var s = (ip ?? "").Trim();
        if (s.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        if (s.Length == 0 || s == "0.0.0.0") return null;
        Span<byte> hash = stackalloc byte[32];
        HMACSHA256.HashData(_ipSalt, Encoding.UTF8.GetBytes(s), hash);
        return "i" + Convert.ToHexString(hash[..4]).ToLowerInvariant();
    }

    /// <summary>Matchmaker boot id: base36 of the start time in seconds (sortable, 6-7 chars).</summary>
    public static string NewBootId(DateTimeOffset? at = null)
    {
        var v = (ulong)Math.Max(1, (at ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds());
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        var sb = new StringBuilder();
        while (v > 0) { sb.Insert(0, digits[(int)(v % 36)]); v /= 36; }
        return sb.ToString();
    }

    /// <summary>One id per match across every log: "m-&lt;matchmaker boot&gt;-&lt;room&gt;".</summary>
    public static string? MatchId(string? boot, ulong room) =>
        string.IsNullOrWhiteSpace(boot) || room == 0 ? null : $"m-{boot.Trim()}-{room}";

    private static readonly Regex BootPattern = new("^[0-9a-z]{1,13}$", RegexOptions.Compiled);
    public static bool IsBootId(string? s) => s != null && BootPattern.IsMatch(s);
}

/// <summary>Serializes an <see cref="EventRecord"/> to one JSON line, scrubbing anything that could leak.</summary>
public static class EventJson
{
    /// <summary>Field names that must never appear in an event (compared case-insensitively, ignoring _ and -).</summary>
    public static readonly HashSet<string> ForbiddenKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "accesscode", "chipid", "cardid", "card", "sessionid", "token", "boottoken", "uploadtoken", "tagsecret",
        "secret", "password", "amid", "banapassportamid", "pilotid", "pcbserial", "serial", "ipaddress", "globalip",
        "globalipaddress", "localip", "localipaddress", "sourceip", "src_ip", "code_raw", "invitecode", "tagcode",
    };

    private static readonly JsonWriterOptions WriterOptions = new() { Indented = false, SkipValidation = true };

    public static bool IsForbiddenKey(string key) =>
        ForbiddenKeys.Contains(key.Replace("_", "").Replace("-", ""));

    public static string Serialize(EventRecord e, DateTimeOffset at)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteNumber("v", EventRecord.SchemaVersion);
            w.WriteString("ts", at.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", System.Globalization.CultureInfo.InvariantCulture));
            w.WriteString("src", e.Src);
            w.WriteString("ev", e.Ev);
            foreach (var (key, value) in e.Fields)
            {
                if (IsForbiddenKey(key)) continue;   // defence in depth: callers never pass these
                WriteValue(w, key, value);
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteValue(Utf8JsonWriter w, string key, object? value)
    {
        switch (value)
        {
            case null: return;
            case string s: w.WriteString(key, Scrub(s)); return;
            case bool b: w.WriteBoolean(key, b); return;
            case int i: w.WriteNumber(key, i); return;
            case uint u: w.WriteNumber(key, u); return;
            case long l: w.WriteNumber(key, l); return;
            case ulong ul: w.WriteNumber(key, ul); return;
            case float f: w.WriteNumber(key, Math.Round(f, 3)); return;
            case double d: w.WriteNumber(key, Math.Round(d, 3)); return;
            case IEnumerable<string> list:
                w.WriteStartArray(key);
                foreach (var x in list) w.WriteStringValue(Scrub(x));
                w.WriteEndArray();
                return;
            case IEnumerable<uint> nums:
                w.WriteStartArray(key);
                foreach (var x in nums) w.WriteNumberValue(x);
                w.WriteEndArray();
                return;
            default: w.WriteString(key, Scrub(value.ToString() ?? "")); return;
        }
    }

    private static readonly Regex Ipv4 = new(@"(?<![\d.])(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})(?![\d])", RegexOptions.Compiled);

    /// <summary>Free text: card fields masked, IPv4 addresses replaced by their hash, partner codes masked.</summary>
    public static string Scrub(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        if (s.Length > 300) s = s[..300] + "…";
        s = LogMask.Mask(s);
        s = Ipv4.Replace(s, m =>
        {
            for (var i = 1; i <= 4; i++)
                if (!int.TryParse(m.Groups[i].Value, out var o) || o > 255) return m.Value;
            return EventIds.Ip(m.Value) ?? m.Value;
        });
        return LogMask.MaskNetwork(s);
    }
}
