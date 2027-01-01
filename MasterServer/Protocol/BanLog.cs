// Card timeouts, card bans and IP bans. A master-scope entry is shared with trusted peers and with masters
// this server publishes to. The shared copy carries a hash of the card or address, the reason and (for a
// timeout) when it ends. The card code or address itself stays in this file for the operator who added it.
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Exvs2.Master.Protocol;

/// <summary>One moderation row. <see cref="Subject"/> is kept only on the server that still has it (the issuer, and
/// any server that already resolved it). Peers match <see cref="Hashes"/>.</summary>
public sealed class BanRecord
{
    public string Id { get; set; } = "";
    public string Issuer { get; set; } = "";
    public long Seq { get; set; }
    /// <summary>"local" (this server only) or "master" (shared with peers and masters).</summary>
    public string Scope { get; set; } = BanLog.ScopeLocal;
    /// <summary>card-ban, card-timeout, ip-ban, or lift (a shared unban / untimeout of someone else's row).</summary>
    public string Kind { get; set; } = "";
    /// <summary>What the operator typed, normalized. Empty once the row was learned from a peer.</summary>
    public string Subject { get; set; } = "";
    public List<string> Hashes { get; set; } = new();
    public string Reason { get; set; } = "";
    public DateTimeOffset? Until { get; set; }
    public bool Revoked { get; set; }
    public string TargetIssuer { get; set; } = "";
    public string TargetId { get; set; } = "";
    public long TargetSeq { get; set; }
    public DateTimeOffset Updated { get; set; }
    /// <summary>A master's ECDSA P-256 signature over the wire fields (<see cref="BanLog.SignedPayload"/>). Lets a
    /// server that pinned that master's key accept the row when a peer relays it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sig { get; set; }
}

/// <summary>What a banned or timed-out player is told. Serialized as JSON for the Client and copied onto response headers.</summary>
public sealed class BanNotice
{
    public bool Blocked { get; set; } = true;
    /// <summary>card_banned, card_timeout, ip_banned, master_card_banned, master_card_timeout, master_ip_banned.</summary>
    public string Error { get; set; } = "";
    /// <summary>Sentence the Client shows, including the reason and, for a timeout, the UTC end time.</summary>
    public string Message { get; set; } = "";
    public string Reason { get; set; } = "";
    /// <summary>UTC end, <c>yyyy-MM-ddTHH:mm:ssZ</c>. Absent when the ban has no end.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Until { get; set; }
    /// <summary>local or master.</summary>
    public string Scope { get; set; } = "";
    /// <summary>card-ban, card-timeout or ip-ban.</summary>
    public string Kind { get; set; } = "";

    public const string HeaderCode = "X-Exvs2-Moderation";
    public const string HeaderMessage = "X-Exvs2-Moderation-Message";
    public const string HeaderReason = "X-Exvs2-Moderation-Reason";
    public const string HeaderUntil = "X-Exvs2-Moderation-Until";
    public const string HeaderScope = "X-Exvs2-Moderation-Scope";
    public const string HeaderKind = "X-Exvs2-Moderation-Kind";

    public void WriteHeaders(Microsoft.AspNetCore.Http.HttpResponse res)
    {
        res.Headers[HeaderCode] = Error;
        res.Headers[HeaderMessage] = Message;
        res.Headers[HeaderReason] = Reason;
        if (Until is not null) res.Headers[HeaderUntil] = Until;
        res.Headers[HeaderScope] = Scope;
        res.Headers[HeaderKind] = Kind;
    }
}

/// <summary>The shared moderation log. Higher <see cref="BanRecord.Seq"/> from the same issuer replaces a row.
/// A lift from any trusted issuer suppresses that exact seq. An unban is a higher seq with <see cref="BanRecord.Revoked"/>.</summary>
public sealed class BanLog
{
    public const string ScopeLocal = "local";
    public const string ScopeMaster = "master";
    public const string KindCardBan = "card-ban";
    public const string KindCardTimeout = "card-timeout";
    public const string KindIpBan = "ip-ban";
    public const string KindLift = "lift";
    public const string LocalIssuer = "local";
    public const int MaxReason = 200;
    /// <summary>Cap for rows learned from other issuers, and separately for this server's own and local rows,
    /// so peers can never fill the space an operator needs.</summary>
    public const int MaxRecords = 2000;
    /// <summary>Cap for rows learned from any single other issuer.</summary>
    public const int MaxPerIssuer = MaxRecords / 2;
    /// <summary>How long a revoked row, or a lift that no longer applies, is kept so an older copy can't revive it.</summary>
    public static readonly TimeSpan EndedRetention = TimeSpan.FromDays(30);

    private static readonly JsonSerializerOptions FileJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    private readonly string _path;
    private readonly List<BanRecord> _rows = new();
    private long _nextSeq = 1;
    private string? _signingKey;
    private ECDsa? _signer;
    private readonly Dictionary<string, string> _masters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ECDsa> _verifiers = new(StringComparer.Ordinal);

    public string Issuer { get; private set; }
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    private BanLog(string path, string issuer)
    {
        _path = path;
        Issuer = issuer;
    }

    public static BanLog Load(string path, string? preferredIssuer)
    {
        var log = new BanLog(path, CleanIssuer(preferredIssuer) ?? NewIssuer("mm-"));
        if (!File.Exists(path)) { log.Save(); return log; }
        try
        {
            var file = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(path), FileJson);
            if (file is null) throw new JsonException("ban file is empty");
            if (CleanIssuer(file.Issuer) is { } id) log.Issuer = id;
            log._nextSeq = Math.Max(1, file.NextSeq);
            foreach (var r in file.Records ?? new List<BanRecord>())
                if (log.ValidStored(r)) log._rows.Add(r);
            var max = log._rows.Where(r => r.Issuer == log.Issuer).Select(r => r.Seq).DefaultIfEmpty(0).Max();
            if (log._nextSeq <= max) log._nextSeq = max + 1;
            log._signingKey = file.SigningKey;
            foreach (var (issuer, key) in file.Masters ?? new Dictionary<string, string>())
                if (IsMasterIssuer(issuer) && TryVerifier(key) is { } v) { log._masters[issuer] = key; log._verifiers[issuer] = v; }
            if (log.Prune(log.Clock()) > 0) log.Save();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // Keep the damaged file for the operator, and refuse to start with an empty ban list.
            try { File.Move(path, path + ".bad-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture), overwrite: true); }
            catch (IOException) { }
            throw new InvalidDataException("The ban list could not be read. Restore moderation.json from the .bad copy before starting.", ex);
        }
        return log;
    }

    public static string NewIssuer(string prefix) => prefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    public static string? CleanIssuer(string? id) =>
        id is { Length: >= 3 and <= 80 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? id : null;

    public static string Hash(string family, string normalized) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(family + "\n" + normalized))).ToLowerInvariant();

    /// <summary>Card access code, or a pilot id (digits that fit in a uint). Extra pilot form is added for short numbers.</summary>
    public static bool TryCard(string? raw, out string normalized, out List<string> subjects, out string error)
    {
        subjects = new List<string>();
        normalized = new string((raw ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();
        // A pilot id can be shorter than an access code (1–10 digits). The ban matches "pilot:<id>".
        if (normalized.Length is >= 1 and <= 10 && normalized.All(char.IsAsciiDigit)
            && uint.TryParse(normalized, NumberStyles.None, CultureInfo.InvariantCulture, out var shortPilot) && shortPilot > 0)
        {
            normalized = shortPilot.ToString(CultureInfo.InvariantCulture);
            subjects.Add(normalized);
            subjects.Add("pilot:" + normalized);
            error = "";
            return true;
        }
        if (normalized.Length is < 4 or > 32 || normalized.Any(c => !char.IsAsciiLetterOrDigit(c)))
        {
            error = "Enter a card access code or pilot id (4–32 letters or digits).";
            return false;
        }
        subjects.Add(normalized);
        if (normalized.Length <= 10 && uint.TryParse(normalized, NumberStyles.None, CultureInfo.InvariantCulture, out var pilot) && pilot > 0)
            subjects.Add("pilot:" + pilot.ToString(CultureInfo.InvariantCulture));
        error = "";
        return true;
    }

    public static bool TryIp(string? raw, out string normalized, out string error)
    {
        normalized = "";
        if (!IPAddress.TryParse((raw ?? "").Trim(), out var ip)) { error = "Enter an IP address."; return false; }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.None))
        { error = "That address can't be banned."; return false; }
        normalized = ip.ToString();
        error = "";
        return true;
    }

    public static string CleanReason(string? raw)
    {
        var s = new string((raw ?? "").Select(c => c is >= (char)32 and <= (char)126 ? c : ' ').ToArray()).Trim();
        while (s.Contains("  ", StringComparison.Ordinal)) s = s.Replace("  ", " ", StringComparison.Ordinal);
        return s.Length <= MaxReason ? s : s[..MaxReason].TrimEnd();
    }

    public (bool Ok, string Error, BanRecord? Row) Add(string scope, string kind, string subject, string reason, DateTimeOffset? until, IEnumerable<string>? alsoSubjects = null)
    {
        if (scope is not (ScopeLocal or ScopeMaster)) return (false, "Choose this server or the master server list.", null);
        if (kind is not (KindCardBan or KindCardTimeout or KindIpBan)) return (false, "Choose a card ban, a card timeout, or an IP ban.", null);
        var why = CleanReason(reason);
        if (why.Length == 0) return (false, "Enter a reason.", null);
        var now = Clock();
        if (kind == KindCardTimeout)
        {
            if (until is null || until <= now.AddMinutes(1) || until > now.AddDays(366))
                return (false, "A timeout needs an end time from 1 minute to 365 days from now.", null);
        }
        else until = null;

        List<string> subjects;
        string shown;
        if (kind == KindIpBan)
        {
            if (!TryIp(subject, out shown, out var ipErr)) return (false, ipErr, null);
            subjects = new List<string> { shown };
        }
        else
        {
            if (!TryCard(subject, out shown, out subjects, out var cardErr)) return (false, cardErr, null);
            foreach (var extra in alsoSubjects ?? Array.Empty<string>())
            {
                if (TryCard(extra, out _, out var more, out _)) subjects.AddRange(more);
                else if (extra.StartsWith("pilot:", StringComparison.Ordinal) && uint.TryParse(extra.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p > 0)
                    subjects.Add("pilot:" + p.ToString(CultureInfo.InvariantCulture));
            }
        }
        var family = kind == KindIpBan ? "ip" : "card";
        var hashes = subjects.Distinct(StringComparer.Ordinal).Select(s => Hash(family, s)).Distinct(StringComparer.Ordinal).Take(8).ToList();
        lock (_gate)
        {
            if (!OwnRoom(now)) return (false, "The ban list is full. Remove one, then try again.", null);
            var row = new BanRecord
            {
                Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(),
                Issuer = scope == ScopeLocal ? LocalIssuer : Issuer,
                Seq = scope == ScopeLocal ? 1 : _nextSeq++,
                Scope = scope,
                Kind = kind,
                Subject = shown,
                Hashes = hashes,
                Reason = why,
                Until = until,
                Updated = now,
            };
            SignOwn(row);
            _rows.Add(row);
            Save();
            return (true, "", row);
        }
    }

    /// <summary>Unban or remove a timeout this server issued. A shared row from someone else becomes a lift, which propagates.</summary>
    public (bool Ok, string Error, BanRecord? Row) Remove(string issuer, string id)
    {
        issuer = (issuer ?? "").Trim();
        id = (id ?? "").Trim();
        lock (_gate)
        {
            var row = _rows.FirstOrDefault(r => r.Issuer == issuer && r.Id == id && r.Kind != KindLift);
            if (row is null) return (false, "That ban is not on the list.", null);
            if (row.Revoked) return (true, "", row);
            var now = Clock();
            if (row.Issuer == LocalIssuer || row.Issuer == Issuer)
            {
                row.Revoked = true;
                row.Seq = row.Issuer == LocalIssuer ? row.Seq + 1 : _nextSeq++;
                row.Updated = now;
                SignOwn(row);
                Save();
                return (true, "", row);
            }
            if (row.Scope != ScopeMaster) return (false, "That ban is not on the list.", null);
            if (!OwnRoom(now)) return (false, "The ban list is full. Remove one, then try again.", null);
            var lift = new BanRecord
            {
                Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(),
                Issuer = Issuer,
                Seq = _nextSeq++,
                Scope = ScopeMaster,
                Kind = KindLift,
                TargetIssuer = row.Issuer,
                TargetId = row.Id,
                TargetSeq = row.Seq,
                Reason = "",
                Updated = now,
            };
            SignOwn(lift);
            _rows.Add(lift);
            Save();
            return (true, "", lift);
        }
    }

    /// <summary>Keep a newer seq from an accepted issuer. A row we already have keeps its subject when the update has none.</summary>
    public bool Merge(BanRecord incoming)
    {
        lock (_gate)
        {
            if (!MergeLocked(incoming, Clock())) return false;
            Save();
            return true;
        }
    }

    /// <summary>Merge a batch and write the file once.</summary>
    public int MergeAll(IEnumerable<BanRecord> rows)
    {
        lock (_gate)
        {
            var now = Clock();
            var pruned = Prune(now);
            var n = 0;
            foreach (var r in rows) if (MergeLocked(r, now)) n++;
            if (n > 0 || pruned > 0) Save();
            return n;
        }
    }

    private bool MergeLocked(BanRecord incoming, DateTimeOffset now)
    {
        if (!ValidWire(incoming) || incoming.Issuer == Issuer || incoming.Issuer == LocalIssuer) return false;
        var have = _rows.FirstOrDefault(r => r.Issuer == incoming.Issuer && r.Id == incoming.Id);
        if (have is not null && have.Seq >= incoming.Seq) return false;
        // A peer never gets to plant a card code or address. Keep one we already stored for this row.
        incoming.Subject = have?.Subject ?? "";
        if (have is not null)
        {
            _rows[_rows.IndexOf(have)] = incoming;
            return true;
        }
        // A timeout that already ended has nothing to enforce, and no copy of it (any seq) can be in effect again.
        if (incoming.Until is { } end && end <= now) return false;
        if (!ForeignRoom(incoming.Issuer, now)) return false;
        _rows.Add(incoming);
        return true;
    }

    private bool IsOwn(BanRecord r) => r.Issuer == Issuer || r.Issuer == LocalIssuer;

    private bool OwnRoom(DateTimeOffset now)
    {
        if (_rows.Count(IsOwn) < MaxRecords) return true;
        if (Prune(now) > 0) Save();
        return _rows.Count(IsOwn) < MaxRecords;
    }

    private bool ForeignRoom(string issuer, DateTimeOffset now)
    {
        bool Room() => _rows.Count(r => !IsOwn(r)) < MaxRecords && _rows.Count(r => r.Issuer == issuer) < MaxPerIssuer;
        if (Room()) return true;
        Prune(now);
        return Room();
    }

    /// <summary>Drop rows that can no longer block anyone: ended timeouts at once, and revoked rows and lifts that no
    /// longer apply once <see cref="EndedRetention"/> has passed (kept until then so an older copy can't revive them).</summary>
    private int Prune(DateTimeOffset now)
    {
        var cutoff = now - EndedRetention;
        var rows = new Dictionary<(string, string), BanRecord>();
        foreach (var r in _rows) if (r.Kind != KindLift) rows[(r.Issuer, r.Id)] = r;
        return _rows.RemoveAll(r =>
        {
            if (r.Kind == KindLift)
                return r.Updated <= cutoff
                    && (r.Revoked || !rows.TryGetValue((r.TargetIssuer, r.TargetId), out var target) || target.Seq != r.TargetSeq);
            if (r.Until is { } end && end <= now) return true;
            return r.Revoked && r.Updated <= cutoff;
        });
    }

    public List<BanRecord> Snapshot()
    {
        lock (_gate) return _rows.Select(Clone).ToList();
    }

    /// <summary>Master-scope rows this server issued, without the card or address (hashes, reason, end time).</summary>
    public List<BanRecord> ExportOwn()
    {
        lock (_gate) return _rows.Where(r => r.Scope == ScopeMaster && r.Issuer == Issuer).Select(WireCopy).ToList();
    }

    /// <summary>Master-issued rows this server has learned, so a peer that does not pull that master still hears them.</summary>
    public List<BanRecord> ExportRelayedMasters()
    {
        lock (_gate) return _rows.Where(r => r.Scope == ScopeMaster && r.Issuer.StartsWith("mst-", StringComparison.Ordinal)).Select(WireCopy).ToList();
    }

    public BanNotice? Hit(DateTimeOffset now, IEnumerable<(string Family, string Value)> subjects)
    {
        var want = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (family, value) in subjects)
        {
            if (family is not ("card" or "ip") || string.IsNullOrEmpty(value)) continue;
            want.Add(Hash(family, value));
        }
        if (want.Count == 0) return null;
        lock (_gate)
        {
            var lifts = _rows.Where(r => r.Kind == KindLift && !r.Revoked && r.Scope == ScopeMaster).ToList();
            BanRecord? best = null;
            var bestRank = int.MaxValue;
            foreach (var r in _rows)
            {
                if (r.Kind == KindLift || r.Revoked) continue;
                if (r.Until is { } end && end <= now) continue;
                if (!r.Hashes.Any(want.Contains)) continue;
                if (lifts.Any(l => l.TargetIssuer == r.Issuer && l.TargetId == r.Id && l.TargetSeq == r.Seq)) continue;
                var rank = Rank(r);
                if (rank < bestRank) { bestRank = rank; best = r; }
            }
            return best is null ? null : Notice(best);
        }
    }

    public static BanNotice Notice(BanRecord r)
    {
        var reason = string.IsNullOrWhiteSpace(r.Reason) ? "No reason was given." : r.Reason.Trim();
        var master = r.Scope == ScopeMaster;
        string message;
        if (r.Kind == KindCardTimeout)
        {
            var until = (r.Until ?? DateTimeOffset.UnixEpoch).ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            message = master
                ? $"You are timed out on the master server list until {until} UTC. Reason: {reason}"
                : $"You are timed out until {until} UTC. Reason: {reason}";
        }
        else if (r.Kind == KindIpBan)
            message = master
                ? $"This address is banned on the master server list. Reason: {reason}"
                : $"This address is banned. Reason: {reason}";
        else
            message = master
                ? $"This card is banned on the master server list. Reason: {reason}"
                : $"This card is banned. Reason: {reason}";
        var code = (master ? "master_" : "") + (r.Kind switch
        {
            KindCardTimeout => "card_timeout",
            KindIpBan => "ip_banned",
            _ => "card_banned",
        });
        return new BanNotice
        {
            Error = code,
            Message = message,
            Reason = reason,
            Until = r.Until?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            Scope = r.Scope,
            Kind = r.Kind,
        };
    }

    /// <summary>A peer may publish its own rows, and may relay a master-issued row that the master signed with a key this
    /// server pinned from that master's own <c>GET /bans</c>. It may not speak for another matchmaker or master.</summary>
    public bool AcceptFromPeer(string peerId, BanRecord row, bool relayed)
    {
        if (!ValidWire(row)) return false;
        if (!relayed) return row.Issuer == peerId;
        if (!IsMasterIssuer(row.Issuer) || string.IsNullOrEmpty(row.Sig)) return false;
        lock (_gate)
        {
            if (!_verifiers.TryGetValue(row.Issuer, out var key)) return false;
            try { return key.VerifyData(SignedPayload(row), Convert.FromBase64String(row.Sig), HashAlgorithmName.SHA256); }
            catch (FormatException) { return false; }
        }
    }

    public static bool IsMasterIssuer(string? issuer) =>
        CleanIssuer(issuer) is not null && issuer!.StartsWith("mst-", StringComparison.Ordinal);

    /// <summary>Master only: sign this log's own rows from now on, and re-sign the ones it already has. The private key is
    /// created on first use and kept in the ban file. Returns the public key (base64 SubjectPublicKeyInfo).</summary>
    public string EnableSigning()
    {
        lock (_gate)
        {
            if (_signer is null)
            {
                var ec = ECDsa.Create();
                try
                {
                    if (_signingKey is null) throw new CryptographicException("no key yet");
                    ec.ImportPkcs8PrivateKey(Convert.FromBase64String(_signingKey), out _);
                    if (ec.KeySize != 256) throw new CryptographicException("wrong key size");
                }
                catch (Exception ex) when (ex is CryptographicException or FormatException)
                {
                    ec.Dispose();
                    ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    _signingKey = Convert.ToBase64String(ec.ExportPkcs8PrivateKey());
                }
                _signer = ec;
                foreach (var r in _rows.Where(r => r.Issuer == Issuer)) SignOwn(r);
                Save();
            }
            return Convert.ToBase64String(_signer.ExportSubjectPublicKeyInfo());
        }
    }

    /// <summary>This log's public signing key (base64 SubjectPublicKeyInfo), or null when it does not sign.</summary>
    public string? SigningKey
    {
        get { lock (_gate) return _signer is null ? null : Convert.ToBase64String(_signer.ExportSubjectPublicKeyInfo()); }
    }

    /// <summary>Pin a master's signing key, learned from that master's own <c>GET /bans</c> at a configured URL.</summary>
    public bool TrustMaster(string? issuer, string? publicKey)
    {
        if (!IsMasterIssuer(issuer) || publicKey is null || issuer == Issuer || TryVerifier(publicKey) is not { } v) return false;
        lock (_gate)
        {
            if (_masters.TryGetValue(issuer!, out var had) && had == publicKey) { v.Dispose(); return true; }
            if (_verifiers.Remove(issuer!, out var old)) old.Dispose();
            _masters[issuer!] = publicKey;
            _verifiers[issuer!] = v;
            Save();
            return true;
        }
    }

    private static ECDsa? TryVerifier(string publicKey)
    {
        var ec = ECDsa.Create();
        try
        {
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            if (ec.KeySize == 256) return ec;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { }
        ec.Dispose();
        return null;
    }

    private void SignOwn(BanRecord r)
    {
        if (_signer is null || r.Issuer != Issuer) return;
        r.Sig = Convert.ToBase64String(_signer.SignData(SignedPayload(r), HashAlgorithmName.SHA256));
    }

    /// <summary>Every wire field except the subject (never shared) and the signature itself.</summary>
    public static byte[] SignedPayload(BanRecord r) => Encoding.UTF8.GetBytes(string.Join('\n',
        "exvs2-ban-v1", r.Id, r.Issuer, r.Seq.ToString(CultureInfo.InvariantCulture), r.Scope, r.Kind,
        string.Join(',', r.Hashes), r.Reason, r.Until?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? "",
        r.Revoked ? "1" : "0", r.TargetIssuer, r.TargetId, r.TargetSeq.ToString(CultureInfo.InvariantCulture),
        r.Updated.UtcTicks.ToString(CultureInfo.InvariantCulture)));

    public static bool ValidWire(BanRecord? r)
    {
        if (r is null || CleanIssuer(r.Issuer) is null || r.Issuer == LocalIssuer) return false;
        if (r.Id is not { Length: >= 8 and <= 32 } || r.Id.Any(c => !char.IsAsciiLetterOrDigit(c))) return false;
        if (r.Seq <= 0) return false;
        if (r.Scope is not ("" or ScopeMaster)) return false;
        r.Scope = ScopeMaster;
        if (r.Kind == KindLift)
            return CleanIssuer(r.TargetIssuer) is not null && r.TargetId is { Length: >= 8 and <= 32 } && r.TargetSeq > 0;
        if (r.Kind is not (KindCardBan or KindCardTimeout or KindIpBan)) return false;
        if (r.Hashes is null || r.Hashes.Count is < 1 or > 8 || r.Hashes.Any(h => h is not { Length: 64 } || h.Any(c => !Uri.IsHexDigit(c)))) return false;
        if (!r.Revoked && CleanReason(r.Reason).Length == 0) return false;
        r.Reason = CleanReason(r.Reason);
        if (r.Kind == KindCardTimeout && r.Until is null) return false;
        return true;
    }

    private bool ValidStored(BanRecord r) => ValidWire(r) || (r.Issuer == LocalIssuer && r.Kind is KindCardBan or KindCardTimeout or KindIpBan && r.Hashes.Count > 0);

    private static int Rank(BanRecord r)
    {
        var kind = r.Kind switch { KindCardBan => 0, KindIpBan => 1, _ => 2 };
        return kind * 2 + (r.Scope == ScopeLocal ? 0 : 1);
    }

    private static BanRecord Clone(BanRecord r) => WireCopy(r, r.Subject);

    private static BanRecord WireCopy(BanRecord r) => WireCopy(r, "");

    private static BanRecord WireCopy(BanRecord r, string subject) => new()
    {
        Id = r.Id, Issuer = r.Issuer, Seq = r.Seq, Scope = r.Scope, Kind = r.Kind, Subject = subject,
        Hashes = r.Hashes.ToList(), Reason = r.Reason, Until = r.Until, Revoked = r.Revoked,
        TargetIssuer = r.TargetIssuer, TargetId = r.TargetId, TargetSeq = r.TargetSeq, Updated = r.Updated, Sig = r.Sig,
    };

    private void Save()
    {
        var dto = new FileDto
        {
            Issuer = Issuer, NextSeq = _nextSeq, Records = _rows, SigningKey = _signingKey,
            Masters = _masters.Count == 0 ? null : new Dictionary<string, string>(_masters, StringComparer.Ordinal),
        };
        var json = JsonSerializer.Serialize(dto, FileJson);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var tmp = _path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
            if (!OperatingSystem.IsWindows())
            {
                using (File.Create(tmp)) { }
                File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // the in-memory list still applies; the next change tries again
        }
    }

    private sealed class FileDto
    {
        public int V { get; set; } = 1;
        public string Issuer { get; set; } = "";
        public long NextSeq { get; set; } = 1;
        public List<BanRecord>? Records { get; set; }
        /// <summary>Master only: PKCS#8 private key that signs its rows.</summary>
        public string? SigningKey { get; set; }
        /// <summary>Pinned master signing keys: issuer to base64 SubjectPublicKeyInfo.</summary>
        public Dictionary<string, string>? Masters { get; set; }
    }
}
