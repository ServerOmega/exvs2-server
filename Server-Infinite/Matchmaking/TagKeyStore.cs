using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-11-22 tag keys] Who may get a per-card-server key for /tag (docs/TAG-KEYS.md).
/// <list type="bullet">
/// <item><c>LegacyOnly</c>: no registration; only the shared OnlineTag.TagSecret (or LAN without one) works. The
/// default when OnlineTag.TagAccess is missing, so an existing server.json behaves exactly as before.</item>
/// <item><c>Open</c>: any card server may register and gets its own key.</item>
/// <item><c>Invite</c>: registration needs an invite code the operator made.</item>
/// </list>
/// </summary>
public enum TagAccessMode
{
    LegacyOnly,
    Open,
    Invite,
}

public static class TagAccess
{
    public static TagAccessMode Parse(string? s)
    {
        var v = (s ?? "").Trim().ToLowerInvariant().Replace("_", "-");
        return v switch
        {
            "open" => TagAccessMode.Open,
            "invite" or "invite-only" or "inviteonly" => TagAccessMode.Invite,
            _ => TagAccessMode.LegacyOnly,   // empty / unknown = keep the old behaviour
        };
    }

    public static string Name(TagAccessMode m) => m switch
    {
        TagAccessMode.Open => "open",
        TagAccessMode.Invite => "invite",
        _ => "legacy-only",
    };
}

/// <summary>One per-card-server key. Only the SHA-256 of the key is kept.</summary>
public sealed class TagKeyRecord
{
    public string Id { get; set; } = "";
    public string Hash { get; set; } = "";
    /// <summary>The card server's OnlineTag.ServerId (wire pilot prefix), 0 = the card server has none (exvs2-client).</summary>
    public int ServerId { get; set; }
    public string Label { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public DateTime? LastSeenUtc { get; set; }
    public bool Revoked { get; set; }
    public DateTime? RevokedUtc { get; set; }
    /// <summary>Id of the invite code used (invite mode), never the code itself.</summary>
    public string? InviteId { get; set; }
    /// <summary>Registered while presenting the shared secret: acts like the shared secret (no pilot claims).</summary>
    public bool Trusted { get; set; }
    /// <summary>Masked source address at registration (a.b.x.x).</summary>
    public string? RegisteredFrom { get; set; }
    /// <summary>[2026-11-24 security audit M3] Salted SHA-256 of the full source address at registration (for the
    /// per-address key cap; the address itself is never stored).</summary>
    public string? SourceHash { get; set; }
}

/// <summary>[2026-11-24 security audit H1] A pilot whose requests carry a card proof (X-Pilot-Proof): only that card
/// (its key's pass id) may act for it from now on, whichever card server key it comes through.</summary>
public sealed class TagPilotBinding
{
    public string PassId { get; set; } = "";
    public DateTime BoundUtc { get; set; }
}

/// <summary>One operator-made invite code. Only the SHA-256 of the code is kept; the code is shown once.</summary>
public sealed class TagInviteCodeRecord
{
    public string Id { get; set; } = "";
    public string Hash { get; set; } = "";
    public string Note { get; set; } = "";
    /// <summary>0 = unlimited.</summary>
    public int MaxUses { get; set; } = 1;
    public int Uses { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? ExpiresUtc { get; set; }
    public bool Revoked { get; set; }
}

/// <summary>Which key first acted for a pilot id (so an open-mode key can't act for another card server's players).</summary>
public sealed class TagPilotClaim
{
    public string KeyId { get; set; } = "";
    public DateTime LastUsedUtc { get; set; }
}

public enum TagRegisterStatus
{
    Ok,
    BadRequest,
    Closed,          // legacy-only: no registration here
    InviteRequired,
    InviteInvalid,
    ServerIdTaken,
    Revoked,
    Full,
    /// <summary>[2026-11-24 security audit M3] Too many live keys from this address.</summary>
    SourceFull,
}

public sealed record TagRegisterResult(TagRegisterStatus Status, string? Key = null, TagKeyRecord? Record = null, bool Rotated = false)
{
    /// <summary>Stable machine-readable error word for the JSON reply.</summary>
    public string? Error => Status switch
    {
        TagRegisterStatus.Ok => null,
        TagRegisterStatus.BadRequest => "bad-request",
        TagRegisterStatus.Closed => "registration-closed",
        TagRegisterStatus.InviteRequired => "invite-required",
        TagRegisterStatus.InviteInvalid => "invite-invalid",
        TagRegisterStatus.ServerIdTaken => "server-id-taken",
        TagRegisterStatus.Revoked => "revoked",
        TagRegisterStatus.Full => "full",
        TagRegisterStatus.SourceFull => "source-full",
        _ => "error",
    };

    public int HttpStatus => Status switch
    {
        TagRegisterStatus.Ok => 200,
        TagRegisterStatus.BadRequest => 400,
        TagRegisterStatus.ServerIdTaken => 409,
        TagRegisterStatus.Full => 507,
        TagRegisterStatus.SourceFull => 429,
        _ => 403,
    };

    public string Message => Status switch
    {
        TagRegisterStatus.Ok => "Registered.",
        TagRegisterStatus.BadRequest => "The registration request is not valid.",
        TagRegisterStatus.Closed => "This matchmaker does not hand out keys. Ask its operator for the shared secret.",
        TagRegisterStatus.InviteRequired => "This matchmaker is invite-only. Enter the invite code its operator gave you.",
        TagRegisterStatus.InviteInvalid => "That invite code is not valid, used up or expired.",
        TagRegisterStatus.ServerIdTaken => "Another card server already registered this server id here. Ask the operator to reset it.",
        TagRegisterStatus.Revoked => "The operator blocked this card server's key.",
        TagRegisterStatus.Full => "This matchmaker has no room for more keys.",
        TagRegisterStatus.SourceFull => "Too many card server keys were registered from this address. Ask the operator.",
        _ => "Registration failed.",
    };
}

/// <summary>Who made a /tag call (set by SecurityGuardMiddleware in HttpContext.Items[<see cref="ItemKey"/>]).</summary>
public sealed record TagCaller(TagKeyRecord? Key)
{
    public const string ItemKey = "exvs2.tagCaller";
    /// <summary>A per-card-server key that was not registered with the shared secret: its pilot ids are checked.</summary>
    public bool Restricted => Key is { Trusted: false };
}

public enum TagKeyState
{
    Unknown,
    Valid,
    Revoked,
}

public enum TagPilotCheck
{
    Allowed,
    ClaimedByOther,
    /// <summary>[2026-11-24 security audit M3] The key already holds <see cref="TagKeyStore.MaxClaimsPerKey"/> pilots.</summary>
    KeyFull,
    /// <summary>[2026-11-24 security audit M3] The store holds <see cref="TagKeyStore.MaxPilotClaims"/> claims (after
    /// dropping idle ones).</summary>
    StoreFull,
}

/// <summary>
/// [2026-11-22 tag keys] Per-card-server keys for the matchmaker's /tag API, invite codes and pilot claims
/// (docs/TAG-KEYS.md). JSON-backed (atomic writes); a file changed by the <c>tag-keys</c> CLI is picked up within
/// a couple of seconds. Thread-safe. Keys and invite codes are never stored, returned (after creation) or logged:
/// only their SHA-256.
/// </summary>
public sealed class TagKeyStore
{
    public const string KeyPrefix = "tk1.";
    public const string InvitePrefix = "INV-";
    private const string InviteAlphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    public const int MaxLabelLength = 48;
    public const int MaxNoteLength = 80;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed class State
    {
        public int Version { get; set; } = 1;
        public List<TagKeyRecord> Keys { get; set; } = new();
        public List<TagInviteCodeRecord> Invites { get; set; } = new();
        public Dictionary<string, TagPilotClaim> PilotClaims { get; set; } = new();
        /// <summary>Wire server ids seen on shared-secret calls (open registration can't take them).</summary>
        public List<int> LegacyServerIds { get; set; } = new();
        /// <summary>[2026-11-24 security audit H1] Pilot -> card that proved it (X-Pilot-Proof).</summary>
        public Dictionary<string, TagPilotBinding> PilotBindings { get; set; } = new();
        /// <summary>[2026-11-24 security audit M3] Random salt for <see cref="TagKeyRecord.SourceHash"/>.</summary>
        public string? Salt { get; set; }
    }

    private readonly object _gate = new();
    private readonly string? _path;
    private State _s = new();
    private DateTime _fileStamp;
    private long _fileLen = -1;   // with the time: file times tick only every few ms
    private double _lastFileCheck = double.NegativeInfinity;
    private bool _dirty;
    // [2026-11-22 bug hunt] changes only kept in memory until the next save (claims, last-seen, legacy ids), and the
    // claims the file had at the last load/save: a reload after a CLI change merges these back instead of dropping them
    private readonly HashSet<string> _pendingClaims = new();
    private readonly HashSet<string> _pendingSeen = new();
    private readonly HashSet<int> _pendingLegacyIds = new();
    private HashSet<string> _syncedClaims = new();
    private DateTime _lastSave = DateTime.MinValue;

    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;
    /// <summary>Monotonic seconds, for the file-change poll. Tests replace it.</summary>
    public Func<double> Seconds { get; set; } = () => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    /// <summary>Most keys this store hands out (revoked ones count until reset). 0 = no limit.</summary>
    public int MaxKeys { get; set; } = 2000;
    /// <summary>A pilot claimed by a key that has not acted for it in this long may be taken by another key. Null = never.</summary>
    public TimeSpan? PilotClaimIdle { get; set; } = TimeSpan.FromDays(30);
    /// <summary>[2026-11-24 security audit M3] Most pilots one untrusted key without a server id (exvs2-client) may hold.
    /// Keys with a server id are already limited to their own prefix block. 0 = no limit.</summary>
    public int MaxClaimsPerKey { get; set; } = 500;
    /// <summary>[2026-11-24 security audit M3] Most pilot claims overall; idle ones are dropped first. 0 = no limit.</summary>
    public int MaxPilotClaims { get; set; } = 200_000;
    /// <summary>[2026-11-24 security audit M3] Most live (not revoked) keys registered from one address. 0 = no limit.
    /// Rotating a key never counts.</summary>
    public int MaxKeysPerSource { get; set; } = 20;
    /// <summary>[2026-11-24 security audit M3] When the store is full, keys without a server id that never acted after
    /// registering (no pilot claims, not trusted) and are older than this are forgotten to make room. Null = never.</summary>
    public TimeSpan? PruneUnusedKeysAfter { get; set; } = TimeSpan.FromDays(14);
    /// <summary>[2026-11-24 security audit H1] Most pilots one card (pass id) may be bound to. A card has one pilot id
    /// per card server range; a few spare for collisions. 0 = no limit.</summary>
    public int MaxPilotsPerCard { get; set; } = 4;
    /// <summary>Last-seen / claim timestamps are written to disk at most this often (they are not worth an fsync per call).</summary>
    public TimeSpan TouchSaveInterval { get; set; } = TimeSpan.FromMinutes(5);

    public TagKeyStore(string? statePath = null)
    {
        _path = string.IsNullOrWhiteSpace(statePath) ? null : statePath;
        LoadFromDisk();
    }

    public string? Path => _path;

    // ------------------------------------------------------------------ keys

    public static bool LooksLikeKey(string? presented) =>
        !string.IsNullOrEmpty(presented) && presented.StartsWith(KeyPrefix, StringComparison.Ordinal);

    public static string Sha256Hex(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static bool HashEquals(string expectedHex, string presented)
    {
        var a = Encoding.ASCII.GetBytes(expectedHex);
        var b = Encoding.ASCII.GetBytes(Sha256Hex(presented));
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string? KeyIdOf(string presented)
    {
        if (!LooksLikeKey(presented)) return null;
        var rest = presented.AsSpan(KeyPrefix.Length);
        var dot = rest.IndexOf('.');
        if (dot <= 0 || dot > 32) return null;
        return rest[..dot].ToString();
    }

    private static string NewKey(out string id)
    {
        id = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return KeyPrefix + id + "." + secret;
    }

    public static string CleanLabel(string? s, int max = MaxLabelLength)
    {
        var sb = new StringBuilder();
        foreach (var ch in (s ?? "").Trim())
        {
            if (char.IsControl(ch)) continue;
            sb.Append(ch);
            if (sb.Length >= max) break;
        }
        return sb.ToString().Trim();
    }

    /// <summary>Valid / revoked / unknown, without touching last-seen (for the 401 reason header).</summary>
    public TagKeyState StateOf(string? presented)
    {
        if (presented is null || KeyIdOf(presented) is not { } id) return TagKeyState.Unknown;
        lock (_gate)
        {
            MaybeReload();
            var rec = _s.Keys.FirstOrDefault(k => string.Equals(k.Id, id, StringComparison.Ordinal));
            if (rec is null || !HashEquals(rec.Hash, presented)) return TagKeyState.Unknown;
            return rec.Revoked ? TagKeyState.Revoked : TagKeyState.Valid;
        }
    }

    /// <summary>Let a key act like the shared secret (no pilot claims), e.g. the operator's own card server.</summary>
    public bool SetTrusted(string id, bool trusted)
    {
        lock (_gate)
        {
            MaybeReload(force: true);
            var rec = _s.Keys.FirstOrDefault(k => k.Id == id);
            if (rec is null) return false;
            rec.Trusted = trusted;
            SaveNow();
            return true;
        }
    }

    /// <summary>The key's record when <paramref name="presented"/> is a valid, unrevoked key; touches last-seen.</summary>
    public TagKeyRecord? Validate(string? presented)
    {
        if (presented is null) return null;
        var id = KeyIdOf(presented);
        if (id is null) return null;
        lock (_gate)
        {
            MaybeReload();
            var rec = _s.Keys.FirstOrDefault(k => string.Equals(k.Id, id, StringComparison.Ordinal));
            if (rec is null || rec.Revoked || !HashEquals(rec.Hash, presented)) return null;
            var now = UtcNow();
            if (rec.LastSeenUtc is null || now - rec.LastSeenUtc.Value > TimeSpan.FromMinutes(1))
            {
                rec.LastSeenUtc = now;
                _pendingSeen.Add(rec.Id);
                Touch();
            }
            return Clone(rec);
        }
    }

    /// <summary>
    /// Register a card server. <paramref name="presentedKey"/>: the caller's current key (same server id = rotate it).
    /// <paramref name="presentedLegacy"/>: true when the caller showed the shared secret (the key is Trusted and may take
    /// a server id seen on shared-secret calls).
    /// </summary>
    public TagRegisterResult Register(TagAccessMode mode, int serverId, string? label, string? inviteCode,
        string? presentedKey = null, bool presentedLegacy = false, string? source = null, string? sourceKey = null)
    {
        if (serverId < 0 || serverId > PilotId.MaxServerId) return new(TagRegisterStatus.BadRequest);
        var cleanLabel = CleanLabel(label);
        if (cleanLabel.Length == 0) return new(TagRegisterStatus.BadRequest);
        if (mode == TagAccessMode.LegacyOnly) return new(TagRegisterStatus.Closed);

        lock (_gate)
        {
            MaybeReload(force: true);
            var now = UtcNow();

            // the caller's current key: rotating it never needs an invite
            TagKeyRecord? current = null;
            if (presentedKey is not null && KeyIdOf(presentedKey) is { } curId)
            {
                var r = _s.Keys.FirstOrDefault(k => k.Id == curId);
                if (r is not null && !r.Revoked && HashEquals(r.Hash, presentedKey)) current = r;
            }

            if (serverId > 0)
            {
                var holder = _s.Keys.FirstOrDefault(k => k.ServerId == serverId && k != current);
                if (holder is not null)
                    return new(holder.Revoked ? TagRegisterStatus.Revoked : TagRegisterStatus.ServerIdTaken);
                if (!presentedLegacy && current is null && _s.LegacyServerIds.Contains(serverId))
                    return new(TagRegisterStatus.ServerIdTaken);
            }

            TagInviteCodeRecord? invite = null;
            if (current is null && mode == TagAccessMode.Invite && !presentedLegacy)
            {
                if (string.IsNullOrWhiteSpace(inviteCode)) return new(TagRegisterStatus.InviteRequired);
                invite = FindInvite(inviteCode, now);
                if (invite is null) return new(TagRegisterStatus.InviteInvalid);
            }

            // [2026-11-24 security audit M3] per-address cap on live keys (the shared secret is not limited)
            string? srcHash = null;
            if (!string.IsNullOrEmpty(sourceKey))
            {
                _s.Salt ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                srcHash = Sha256Hex(_s.Salt + "|" + sourceKey);
                if (current is null && !presentedLegacy && MaxKeysPerSource > 0 &&
                    _s.Keys.Count(k => !k.Revoked && k.SourceHash == srcHash) >= MaxKeysPerSource)
                    return new(TagRegisterStatus.SourceFull);
            }

            if (current is null && MaxKeys > 0 && _s.Keys.Count >= MaxKeys) PruneUnusedKeys(now);
            if (current is null && MaxKeys > 0 && _s.Keys.Count >= MaxKeys) return new(TagRegisterStatus.Full);

            var key = NewKey(out var id);
            if (current is not null)
            {
                // rotate: same record (claims follow the new id)
                var oldId = current.Id;
                current.Id = id;
                current.Hash = Sha256Hex(key);
                current.Label = cleanLabel;
                current.ServerId = serverId;
                current.LastSeenUtc = now;
                current.Trusted |= presentedLegacy;
                foreach (var c in _s.PilotClaims.Values)
                    if (c.KeyId == oldId) c.KeyId = id;
                SaveNow();
                return new(TagRegisterStatus.Ok, key, Clone(current), Rotated: true);
            }

            var rec = new TagKeyRecord
            {
                Id = id, Hash = Sha256Hex(key), ServerId = serverId, Label = cleanLabel, CreatedUtc = now, LastSeenUtc = now,
                InviteId = invite?.Id, Trusted = presentedLegacy, RegisteredFrom = source, SourceHash = srcHash,
            };
            if (invite is not null) invite.Uses++;
            _s.Keys.Add(rec);
            SaveNow();
            return new(TagRegisterStatus.Ok, key, Clone(rec));
        }
    }

    /// <summary>[2026-11-24 security audit M3] Forget keys nobody used: no server id, not trusted, never revoked, holding no
    /// pilot and not seen since a minute after they registered, older than <see cref="PruneUnusedKeysAfter"/>.</summary>
    private int PruneUnusedKeys(DateTime now)
    {
        if (PruneUnusedKeysAfter is not { } age) return 0;
        var holders = _s.PilotClaims.Values.Select(c => c.KeyId).ToHashSet();
        var gone = _s.Keys.Where(k => k.ServerId == 0 && !k.Trusted && !k.Revoked && !holders.Contains(k.Id)
            && now - k.CreatedUtc > age && (k.LastSeenUtc is null || k.LastSeenUtc.Value - k.CreatedUtc <= TimeSpan.FromMinutes(1))).ToList();
        foreach (var k in gone) _s.Keys.Remove(k);
        return gone.Count;
    }

    public IReadOnlyList<TagKeyRecord> Keys()
    {
        lock (_gate)
        {
            MaybeReload();
            return _s.Keys.Select(Clone).OrderBy(k => k.CreatedUtc).ToList();
        }
    }

    public int KeyCount { get { lock (_gate) { MaybeReload(); return _s.Keys.Count(k => !k.Revoked); } } }

    /// <summary>Block a key. Its server id stays taken (it can't just register again) until the operator resets it.</summary>
    public bool Revoke(string id)
    {
        lock (_gate)
        {
            MaybeReload(force: true);
            var rec = _s.Keys.FirstOrDefault(k => k.Id == id);
            if (rec is null) return false;
            if (!rec.Revoked) { rec.Revoked = true; rec.RevokedUtc = UtcNow(); }
            DropClaims(id);
            SaveNow();
            return true;
        }
    }

    /// <summary>Forget a key completely: that card server (or another one) can register its server id again.</summary>
    public bool Reset(string id)
    {
        lock (_gate)
        {
            MaybeReload(force: true);
            var n = _s.Keys.RemoveAll(k => k.Id == id);
            if (n == 0) return false;
            DropClaims(id);
            SaveNow();
            return true;
        }
    }

    // ------------------------------------------------------------------ self-service (own keys)

    /// <summary>A key seen this recently counts as "in use now": self-revoke skips it unless the caller insists.</summary>
    public TimeSpan SelfRevokeInUseWindow { get; set; } = TimeSpan.FromMinutes(10);
    /// <summary>Most ids one self-revoke request may name.</summary>
    public const int MaxSelfRevokeIds = 100;

    /// <summary>One key as the player who owns it may see it. No hash, no address, no full key.</summary>
    public sealed record OwnKey(string Id, string Name, DateTime CreatedUtc, DateTime? LastSeenUtc, bool Current, bool InUse);

    public sealed record SelfRevokeResult(int Revoked, int SkippedInUse, int SkippedCurrent, int NotFound);

    /// <summary>Source hash of an address, or null while no key was ever registered from an address (no salt yet).
    /// Never creates the salt.</summary>
    private string? HashOfSource(string? sourceKey)
    {
        if (string.IsNullOrEmpty(sourceKey) || _s.Salt is null) return null;
        return Sha256Hex(_s.Salt + "|" + sourceKey);
    }

    /// <summary>The key records the caller may see and revoke: live, untrusted, no server id (an exvs2-client key, not a
    /// card server's own or an operator's), registered from the caller's address, or from the same address as the
    /// caller's own valid key. Caller holds the lock.</summary>
    private List<TagKeyRecord> OwnKeyRecords(string? sourceKey, string? presentedKey, out TagKeyRecord? current)
    {
        current = null;
        if (presentedKey is not null && KeyIdOf(presentedKey) is { } curId)
        {
            var r = _s.Keys.FirstOrDefault(k => k.Id == curId);
            if (r is not null && !r.Revoked && HashEquals(r.Hash, presentedKey)) current = r;
        }
        var mine = new HashSet<string>(StringComparer.Ordinal);
        if (HashOfSource(sourceKey) is { } h) mine.Add(h);
        if (current?.SourceHash is { } ch) mine.Add(ch);
        if (mine.Count == 0) return new();
        return _s.Keys.Where(k => !k.Revoked && !k.Trusted && k.ServerId == 0 && k.SourceHash is not null && mine.Contains(k.SourceHash)).ToList();
    }

    /// <summary>[self-service keys] The caller's own keys (see <see cref="OwnKeyRecords"/>), oldest first.</summary>
    public IReadOnlyList<OwnKey> OwnKeys(string? sourceKey, string? presentedKey)
    {
        lock (_gate)
        {
            MaybeReload();
            var now = UtcNow();
            var recs = OwnKeyRecords(sourceKey, presentedKey, out var current);
            return recs.OrderBy(k => k.CreatedUtc).Select(k => new OwnKey(k.Id, k.Label, k.CreatedUtc, k.LastSeenUtc,
                current is not null && k.Id == current.Id, InUse(k, now))).ToList();
        }
    }

    private bool InUse(TagKeyRecord k, DateTime now) =>
        k.LastSeenUtc is { } seen && now - seen <= SelfRevokeInUseWindow && seen - k.CreatedUtc > TimeSpan.FromMinutes(1);

    /// <summary>[self-service keys] Forget some of the caller's own keys (same set as <see cref="OwnKeys"/>; any other id
    /// is "not found"). The caller's current key is never removed. A key seen within <see cref="SelfRevokeInUseWindow"/> is
    /// skipped unless <paramref name="includeInUse"/>. A removed key behaves like a reset one: a Client still holding it
    /// gets "unknown" and registers a new one; its pilot claims are released.</summary>
    public SelfRevokeResult SelfRevoke(string? sourceKey, string? presentedKey, IEnumerable<string> ids, bool includeInUse)
    {
        lock (_gate)
        {
            MaybeReload(force: true);
            var now = UtcNow();
            var own = OwnKeyRecords(sourceKey, presentedKey, out var current).ToDictionary(k => k.Id, StringComparer.Ordinal);
            int revoked = 0, inUse = 0, cur = 0, missing = 0;
            foreach (var id in ids.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).Distinct(StringComparer.Ordinal).Take(MaxSelfRevokeIds))
            {
                if (!own.TryGetValue(id, out var rec)) { missing++; continue; }
                if (current is not null && rec.Id == current.Id) { cur++; continue; }
                if (!includeInUse && InUse(rec, now)) { inUse++; continue; }
                _s.Keys.Remove(rec);
                DropClaims(rec.Id);
                revoked++;
            }
            if (revoked > 0) SaveNow();
            return new(revoked, inUse, cur, missing);
        }
    }

    private void DropClaims(string keyId)
    {
        foreach (var p in _s.PilotClaims.Where(kv => kv.Value.KeyId == keyId).Select(kv => kv.Key).ToList())
            _s.PilotClaims.Remove(p);
    }

    // ------------------------------------------------------------------ pilot claims

    /// <summary>
    /// A keyed (untrusted) caller acts for <paramref name="pilotId"/>. First key to do so claims it; another key is refused
    /// while that claim is fresh (<see cref="PilotClaimIdle"/>). Pilot 0 is always allowed (it names nobody).
    /// </summary>
    public TagPilotCheck CheckPilot(string keyId, uint pilotId)
    {
        if (pilotId == 0) return TagPilotCheck.Allowed;
        var k = pilotId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        lock (_gate)
        {
            MaybeReload();
            var now = UtcNow();
            if (_s.PilotClaims.TryGetValue(k, out var c) && c.KeyId != keyId)
            {
                // [2026-11-23 fed-release] a pilot the shared secret marked "legacy" goes to the key registered for its own
                // server id (prefix): a card server that moved from the shared secret to its own key keeps its players
                var ownBlock = c.KeyId == LegacyHolder && pilotId >= PilotId.Block
                    && _s.Keys.Any(x => x.Id == keyId && !x.Revoked && x.ServerId > 0 && (uint)x.ServerId == pilotId / (uint)PilotId.Block);
                var holderAlive = !ownBlock && (c.KeyId == LegacyHolder || _s.Keys.Any(x => x.Id == c.KeyId && !x.Revoked));
                var fresh = PilotClaimIdle is not { } idle || now - c.LastUsedUtc <= idle;
                if (holderAlive && fresh) return TagPilotCheck.ClaimedByOther;
            }
            if (c is null || c.KeyId != keyId)
            {
                if (ClaimCapRefusal(keyId, now, isNew: c is null) is { } full) return full;
                _s.PilotClaims[k] = new TagPilotClaim { KeyId = keyId, LastUsedUtc = now };
                _pendingClaims.Add(k);
                Touch();
            }
            else if (now - c.LastUsedUtc > TimeSpan.FromHours(1))
            {
                c.LastUsedUtc = now;
                _pendingClaims.Add(k);
                Touch();
            }
            return TagPilotCheck.Allowed;
        }
    }

    /// <summary>[2026-11-24 security audit M3] Null when <paramref name="keyId"/> may take one more pilot.</summary>
    private TagPilotCheck? ClaimCapRefusal(string keyId, DateTime now, bool isNew)
    {
        if (MaxClaimsPerKey > 0 && keyId != LegacyHolder &&
            _s.Keys.FirstOrDefault(x => x.Id == keyId) is { ServerId: 0, Trusted: false } &&
            _s.PilotClaims.Values.Count(x => x.KeyId == keyId) >= MaxClaimsPerKey)
            return TagPilotCheck.KeyFull;
        if (isNew && MaxPilotClaims > 0 && _s.PilotClaims.Count >= MaxPilotClaims)
        {
            if (PilotClaimIdle is { } idle)
                foreach (var old in _s.PilotClaims.Where(kv => now - kv.Value.LastUsedUtc > idle && !_s.PilotBindings.ContainsKey(kv.Key)).Select(kv => kv.Key).ToList())
                    _s.PilotClaims.Remove(old);
            if (_s.PilotClaims.Count >= MaxPilotClaims) return TagPilotCheck.StoreFull;
            Touch();
        }
        return null;
    }

    // ------------------------------------------------------------------ [2026-11-24 security audit H1] card-bound pilots

    /// <summary>The card (pass id) this pilot is bound to, or null.</summary>
    public string? BindingOf(uint pilotId)
    {
        if (pilotId == 0) return null;
        lock (_gate)
        {
            MaybeReload();
            return _s.PilotBindings.TryGetValue(pilotId.ToString(System.Globalization.CultureInfo.InvariantCulture), out var b) ? b.PassId : null;
        }
    }

    /// <summary>The card and the time this pilot was bound to it, or null.</summary>
    public (string PassId, DateTime BoundUtc)? BindingRecordOf(uint pilotId)
    {
        if (pilotId == 0) return null;
        lock (_gate)
        {
            MaybeReload();
            return _s.PilotBindings.TryGetValue(pilotId.ToString(System.Globalization.CultureInfo.InvariantCulture), out var b)
                ? (b.PassId, b.BoundUtc) : null;
        }
    }

    public int BindingCount { get { lock (_gate) { MaybeReload(); return _s.PilotBindings.Count; } } }

    /// <summary>Bind a pilot to the card that proved it (first proof wins; the caller checked the old rules first).
    /// False when the card already has <see cref="MaxPilotsPerCard"/> pilots or the pilot is bound to another card.</summary>
    public bool Bind(uint pilotId, string passId)
    {
        if (pilotId == 0 || string.IsNullOrEmpty(passId)) return false;
        var k = pilotId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        lock (_gate)
        {
            MaybeReload(force: true);
            if (_s.PilotBindings.TryGetValue(k, out var b)) return b.PassId == passId;
            if (MaxPilotsPerCard > 0 && _s.PilotBindings.Values.Count(x => x.PassId == passId) >= MaxPilotsPerCard) return false;
            _s.PilotBindings[k] = new TagPilotBinding { PassId = passId, BoundUtc = UtcNow() };
            SaveNow();
            return true;
        }
    }

    /// <summary>A bound pilot's card proved itself through <paramref name="keyId"/>: the claim follows the card (a player
    /// who moved to another Client keeps playing; a key that squatted the pilot loses it).</summary>
    public void TakeClaim(string keyId, uint pilotId)
    {
        if (pilotId == 0) return;
        var k = pilotId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        lock (_gate)
        {
            MaybeReload();
            var now = UtcNow();
            if (_s.PilotClaims.TryGetValue(k, out var c) && c.KeyId == keyId)
            {
                if (now - c.LastUsedUtc > TimeSpan.FromHours(1)) { c.LastUsedUtc = now; _pendingClaims.Add(k); Touch(); }
                return;
            }
            _s.PilotClaims[k] = new TagPilotClaim { KeyId = keyId, LastUsedUtc = now };
            _pendingClaims.Add(k);
            Touch();
        }
    }

    /// <summary>[2026-11-23 fed-release] A card server id that has its own live (not revoked) key here.</summary>
    public bool ServerIdHasKey(int serverId)
    {
        if (serverId <= 0) return false;
        lock (_gate)
        {
            MaybeReload();
            return _s.Keys.Any(k => k.ServerId == serverId && !k.Revoked);
        }
    }

    /// <summary>[2026-11-23 fed-release] Whether the shared secret may act for this pilot: not for a prefixed pilot whose
    /// server id has its own key, nor one a live key is using. Unprefixed pilots (server id 0 card servers) can't be told
    /// apart across card servers, so they keep the old first-use rule.</summary>
    public bool SharedSecretMayActFor(uint pilotId)
    {
        if (pilotId < PilotId.Block) return true;
        var k = pilotId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        lock (_gate)
        {
            MaybeReload();
            var sid = (int)(pilotId / (uint)PilotId.Block);
            if (_s.Keys.Any(x => x.ServerId == sid && !x.Revoked)) return false;
            if (_s.PilotClaims.TryGetValue(k, out var c) && c.KeyId != LegacyHolder && _s.Keys.Any(x => x.Id == c.KeyId && !x.Revoked)
                && (PilotClaimIdle is not { } idle || UtcNow() - c.LastUsedUtc <= idle))
                return false;
            return true;
        }
    }

    /// <summary>[2026-11-24 security audit H1] A wire server id that a card server uses here: its own key, or seen on
    /// shared-secret calls. A key without a server id (exvs2-client) never acts for those prefixes.</summary>
    public bool ServerIdInUse(int serverId)
    {
        if (serverId <= 0) return false;
        lock (_gate)
        {
            MaybeReload();
            return _s.LegacyServerIds.Contains(serverId) || _s.Keys.Any(k => k.ServerId == serverId && !k.Revoked);
        }
    }

    /// <summary>A shared-secret caller acted for this pilot: it now belongs to "legacy" (keys can't take it while fresh).</summary>
    public void NoteLegacyPilot(uint pilotId)
    {
        if (pilotId == 0) return;
        // [fed-release] a prefixed pilot of a server id with its own key stays with that key (the shared secret can't
        // lock a card server out of its own players)
        if (pilotId >= PilotId.Block && ServerIdHasKey((int)(pilotId / (uint)PilotId.Block))) return;
        var k = pilotId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        lock (_gate)
        {
            var now = UtcNow();
            if (_s.PilotClaims.TryGetValue(k, out var c) && c.KeyId == LegacyHolder && now - c.LastUsedUtc < TimeSpan.FromHours(1)) return;
            _s.PilotClaims[k] = new TagPilotClaim { KeyId = LegacyHolder, LastUsedUtc = now };
            _pendingClaims.Add(k);
            Touch();
        }
    }

    /// <summary>A shared-secret call carried this wire server id (e.g. a leaderboard snapshot).</summary>
    public void NoteLegacyServerId(int serverId)
    {
        if (serverId <= 0) return;
        lock (_gate)
        {
            if (_s.LegacyServerIds.Contains(serverId)) return;
            _s.LegacyServerIds.Add(serverId);
            _pendingLegacyIds.Add(serverId);
            Touch();
        }
    }

    public const string LegacyHolder = "legacy";

    /// <summary>Claims by "legacy" count as alive (the shared secret can't be revoked here).</summary>
    public bool ReleasePilot(uint pilotId)
    {
        lock (_gate)
        {
            MaybeReload(force: true);
            var pk = pilotId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var ok = _s.PilotClaims.Remove(pk);
            ok |= _s.PilotBindings.Remove(pk);   // [2026-11-24 security audit H1] the operator can unbind a card too
            if (ok) SaveNow();
            return ok;
        }
    }

    public int PilotClaimCount(string keyId) { lock (_gate) return _s.PilotClaims.Values.Count(c => c.KeyId == keyId); }

    // ------------------------------------------------------------------ invites

    public static string NormalizeInvite(string? code)
    {
        var letters = new string((code ?? "").ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
        if (letters.StartsWith("INV", StringComparison.Ordinal)) letters = letters[3..];
        return new string(letters.Where(ch => InviteAlphabet.IndexOf(ch) >= 0).ToArray());
    }

    private TagInviteCodeRecord? FindInvite(string code, DateTime now)
    {
        var norm = NormalizeInvite(code);
        if (norm.Length < 8) return null;
        var hash = Sha256Hex(norm);
        foreach (var inv in _s.Invites)
        {
            var a = Encoding.ASCII.GetBytes(inv.Hash);
            var b = Encoding.ASCII.GetBytes(hash);
            if (a.Length != b.Length || !CryptographicOperations.FixedTimeEquals(a, b)) continue;
            if (inv.Revoked) return null;
            if (inv.ExpiresUtc is { } exp && now > exp) return null;
            if (inv.MaxUses > 0 && inv.Uses >= inv.MaxUses) return null;
            return inv;
        }
        return null;
    }

    /// <summary>Make an invite code. The plain code is returned only here.</summary>
    public (TagInviteCodeRecord Record, string Code) CreateInvite(int maxUses = 1, double days = 7, string? note = null)
    {
        var chars = new char[12];
        for (int i = 0; i < chars.Length; i++) chars[i] = InviteAlphabet[RandomNumberGenerator.GetInt32(InviteAlphabet.Length)];
        var raw = new string(chars);
        var code = InvitePrefix + raw[..4] + "-" + raw[4..8] + "-" + raw[8..];
        lock (_gate)
        {
            MaybeReload(force: true);
            var now = UtcNow();
            var rec = new TagInviteCodeRecord
            {
                Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant(),
                Hash = Sha256Hex(raw), Note = CleanLabel(note, MaxNoteLength), MaxUses = Math.Max(0, maxUses),
                CreatedUtc = now, ExpiresUtc = days > 0 ? now.AddDays(days) : null,
            };
            _s.Invites.Add(rec);
            SaveNow();
            return (Clone(rec), code);
        }
    }

    public IReadOnlyList<TagInviteCodeRecord> Invites()
    {
        lock (_gate)
        {
            MaybeReload();
            return _s.Invites.Select(Clone).OrderBy(i => i.CreatedUtc).ToList();
        }
    }

    public bool RevokeInvite(string id)
    {
        lock (_gate)
        {
            MaybeReload(force: true);
            var inv = _s.Invites.FirstOrDefault(i => i.Id == id);
            if (inv is null) return false;
            inv.Revoked = true;
            SaveNow();
            return true;
        }
    }

    // ------------------------------------------------------------------ persistence

    private static TagKeyRecord Clone(TagKeyRecord r) => new()
    {
        Id = r.Id, Hash = "", ServerId = r.ServerId, Label = r.Label, CreatedUtc = r.CreatedUtc, LastSeenUtc = r.LastSeenUtc,
        Revoked = r.Revoked, RevokedUtc = r.RevokedUtc, InviteId = r.InviteId, Trusted = r.Trusted, RegisteredFrom = r.RegisteredFrom,
        SourceHash = r.SourceHash,
    };

    private static TagInviteCodeRecord Clone(TagInviteCodeRecord r) => new()
    {
        Id = r.Id, Hash = "", Note = r.Note, MaxUses = r.MaxUses, Uses = r.Uses, CreatedUtc = r.CreatedUtc, ExpiresUtc = r.ExpiresUtc,
        Revoked = r.Revoked,
    };

    private void Touch()
    {
        _dirty = true;
        if (UtcNow() - _lastSave < TouchSaveInterval) return;
        // [2026-11-22 bug hunt] the operator CLI may have changed the file since our last look (revoke, reset, invite):
        // a save must never write our older copy over it. Re-read the file and merge our pending claims / stamps into it.
        if (FileChangedSinceLoad()) { LoadFromDisk(); if (!_dirty) return; }
        SaveNow();
    }

    private bool FileChangedSinceLoad()
    {
        if (_path is null) return false;
        try { var fi = new FileInfo(_path); return fi.Exists && (fi.LastWriteTimeUtc != _fileStamp || fi.Length != _fileLen); }
        catch (IOException) { return false; }
    }

    /// <summary>Write pending last-seen / claim updates (called on shutdown and by tests).</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (!_dirty) return;
            if (FileChangedSinceLoad()) { LoadFromDisk(); if (!_dirty) return; }
            SaveNow();
        }
    }

    /// <summary>Re-read the file when another process changed it. Checked at most every 2 s, except before a change
    /// that is saved at once (<paramref name="force"/>): that must start from the file's latest version, or a CLI revoke
    /// made in the last 2 s would be written over. [2026-11-22 bug hunt]</summary>
    private void MaybeReload(bool force = false)
    {
        if (_path is null) return;
        var now = Seconds();
        if (!force && now - _lastFileCheck < 2) return;
        _lastFileCheck = now;
        try
        {
            if (!File.Exists(_path)) return;
            var fi = new FileInfo(_path);
            if (fi.LastWriteTimeUtc != _fileStamp || fi.Length != _fileLen) LoadFromDisk();
        }
        catch (IOException) { }
    }

    private void LoadFromDisk()
    {
        if (_path is null || !File.Exists(_path)) return;
        try
        {
            var json = File.ReadAllText(_path);
            var s = JsonSerializer.Deserialize<State>(json, JsonOpts);
            if (s is not null)
            {
                s.Keys ??= new();
                s.Invites ??= new();
                s.PilotClaims ??= new();
                s.LegacyServerIds ??= new();
                s.PilotBindings ??= new();
                var merged = MergePending(s);
                _s = s;
                _syncedClaims = SyncedClaims(s);
                _dirty = merged;
                if (!merged) ClearPending();
            }
            { var fi2 = new FileInfo(_path); _fileStamp = fi2.LastWriteTimeUtc; _fileLen = fi2.Length; }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            // keep what we have; a broken file is reported by the CLI
        }
    }

    /// <summary>
    /// [2026-11-22 bug hunt] The file changed under us (operator CLI) while we held unsaved claims / last-seen stamps.
    /// Taking the file as is lost them, so a pilot just claimed by one key could be taken by another after any CLI
    /// command. Keep a pending claim unless its key is now revoked or gone, or the CLI released it (it was in the file
    /// at our last sync and is not now). Returns true when something was merged (still to be saved).
    /// </summary>
    private bool MergePending(State disk)
    {
        var any = false;
        foreach (var pk in _pendingClaims)
        {
            if (!_s.PilotClaims.TryGetValue(pk, out var mine)) continue;
            var alive = mine.KeyId == LegacyHolder || disk.Keys.Any(x => x.Id == mine.KeyId && !x.Revoked);
            if (!alive) continue;
            if (disk.PilotClaims.TryGetValue(pk, out var d))
            {
                if (d.KeyId == mine.KeyId && d.LastUsedUtc < mine.LastUsedUtc) { d.LastUsedUtc = mine.LastUsedUtc; any = true; }
                continue;   // the file names another holder: the file wins
            }
            if (_syncedClaims.Contains(pk + "|" + mine.KeyId)) continue;   // released by the CLI
            disk.PilotClaims[pk] = new TagPilotClaim { KeyId = mine.KeyId, LastUsedUtc = mine.LastUsedUtc };
            any = true;
        }
        foreach (var id in _pendingSeen)
        {
            var mine = _s.Keys.FirstOrDefault(x => x.Id == id)?.LastSeenUtc;
            var d = disk.Keys.FirstOrDefault(x => x.Id == id);
            if (mine is { } t && d is not null && (d.LastSeenUtc is null || d.LastSeenUtc < t)) { d.LastSeenUtc = t; any = true; }
        }
        foreach (var sid in _pendingLegacyIds)
            if (!disk.LegacyServerIds.Contains(sid)) { disk.LegacyServerIds.Add(sid); any = true; }
        return any;
    }

    private static HashSet<string> SyncedClaims(State s) => s.PilotClaims.Select(kv => kv.Key + "|" + kv.Value.KeyId).ToHashSet();

    private void ClearPending()
    {
        _pendingClaims.Clear();
        _pendingSeen.Clear();
        _pendingLegacyIds.Clear();
    }

    private void SaveNow()
    {
        _dirty = false;
        ClearPending();
        _lastSave = UtcNow();
        if (_path is null) return;
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_s, JsonOpts));
        TryRestrict(tmp);
        File.Move(tmp, _path, overwrite: true);
        _syncedClaims = SyncedClaims(_s);
        { var fi2 = new FileInfo(_path); _fileStamp = fi2.LastWriteTimeUtc; _fileLen = fi2.Length; }
    }

    private static void TryRestrict(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
    }
}

/// <summary>[2026-11-22 tag keys] Which pilot ids a /tag call acts for (its own player, not the other side).</summary>
public static class TagKeyScope
{
    /// <summary>Body properties naming the acting player. Targets (ToPilotId, Others …) are not listed on purpose.</summary>
    public static readonly string[] ActingProperties = { "PilotId", "FromPilotId", "OwnerPilotId", "AmId" };

    public static List<uint> ActingPilots(IEnumerable<KeyValuePair<string, object?>> args)
    {
        var list = new List<uint>();
        foreach (var (name, value) in args)
        {
            if (value is null) continue;
            if (string.Equals(name, "pilotId", StringComparison.OrdinalIgnoreCase))
            {
                if (ToPilot(value) is { } p) list.Add(p);
                continue;
            }
            var t = value.GetType();
            if (t.IsPrimitive || value is string || t.IsEnum || value is CancellationToken) continue;
            foreach (var prop in ActingProperties)
            {
                var pi = t.GetProperty(prop, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (pi is null || !pi.CanRead) continue;
                if (ToPilot(pi.GetValue(value)) is { } p) list.Add(p);
            }
        }
        return list.Where(p => p != 0).Distinct().ToList();
    }

    private static uint? ToPilot(object? v) => v switch
    {
        uint u => u,
        int i when i > 0 => (uint)i,
        long l when l > 0 && l <= uint.MaxValue => (uint)l,
        ulong ul when ul <= uint.MaxValue => (uint)ul,
        string s when uint.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var u2) => u2,
        _ => null,
    };
}
