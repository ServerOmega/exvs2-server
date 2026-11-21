using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// A shared cross-server online-tag invite. Partners on different card servers
/// cannot look each other up in a local DB, so they exchange this short code.
/// The matchmaker also uses the code as a world-5 pair key (in addition to Attr2).
/// </summary>
public sealed class TagInvite
{
    public string Code { get; set; } = "";
    public uint CreatorPilotId { get; set; }
    public string CreatorName { get; set; } = "";
    public uint PartnerPilotId { get; set; }
    public string PartnerName { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public DateTime? JoinedUtc { get; set; }

    /// <summary>Last create / join / registration / settings save (security hardening: drives code expiry).</summary>
    public DateTime? LastUsedUtc { get; set; }

    [JsonIgnore]
    public bool Joined => PartnerPilotId != 0;

    /// <summary>Shared team cosmetics (name, BGM, effect, …). Null until a partner saves them.</summary>
    public TagTeamSettings? Settings { get; set; }
}

/// <summary>
/// Cross-server team name and presentation. The matchmaker stamps <see cref="UpdatedUtc"/>
/// so the last write wins even if the two card servers' clocks disagree.
/// </summary>
public sealed class TagTeamSettings
{
    public string TeamName { get; set; } = "";
    public uint BackgroundPartsId { get; set; }
    public uint EffectId { get; set; }
    public uint EmblemId { get; set; }
    public uint BgmId { get; set; }
    public uint NameColorId { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public uint UpdatedByPilotId { get; set; }

    /// <summary>True when this payload should replace the last one applied locally (last-write-wins).</summary>
    public bool IsNewerThan(DateTime? localUpdatedUtc) =>
        localUpdatedUtc is null || UpdatedUtc > localUpdatedUtc;
}

/// <summary>
/// In-memory + JSON-backed store for cross-server tag invites and am_id → code
/// registrations. Lives on the shared matchmaker (VPS). Thread-safe.
/// Never stores or logs card access codes / chip ids / passwords.
/// </summary>
public sealed class TagInviteStore
{
    public const int CodeLength = 8;
    // Avoid 0/O/1/I so a partner can read the code aloud or off a screenshot.
    private const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    private readonly string? _path;
    private readonly Dictionary<string, TagInvite> _invites = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, string[]> _codesByAm = new();

    /// <summary>Clock (UTC). Tests replace it to check expiry.</summary>
    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>Unjoined codes expire this long after they were created or last re-shown. Null / zero = never.</summary>
    public TimeSpan? OpenCodeTtl { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Joined (team) codes expire after this long with no use by either partner. Null / zero = never.</summary>
    public TimeSpan? JoinedCodeTtl { get; set; } = TimeSpan.FromDays(90);

    public int Count { get { lock (_gate) { PruneExpired(); return _invites.Count; } } }

    public TagInviteStore(string? statePath = null)
    {
        _path = string.IsNullOrWhiteSpace(statePath) ? null : statePath;
        if (_path != null && File.Exists(_path))
        {
            try
            {
                var json = File.ReadAllText(_path);
                var snap = JsonSerializer.Deserialize<Snapshot>(json, JsonOpts);
                if (snap?.Invites != null)
                {
                    foreach (var inv in snap.Invites)
                    {
                        if (string.IsNullOrWhiteSpace(inv.Code)) continue;
                        _invites[Normalize(inv.Code)] = inv;
                    }
                }
                if (snap?.CodesByAm != null)
                {
                    foreach (var kv in snap.CodesByAm)
                        _codesByAm[kv.Key] = kv.Value;
                }
            }
            catch (Exception)
            {
                // corrupt state: start empty; new invites still work this run
            }
        }
    }

    public string Create(uint creatorPilotId, string creatorName)
    {
        if (creatorPilotId == 0) throw new ArgumentOutOfRangeException(nameof(creatorPilotId));
        var name = CleanName(creatorName);
        lock (_gate)
        {
            PruneExpired();
            // Reuse an open invite from the same creator so they can refresh the page
            // and still see the same code.
            foreach (var existing in _invites.Values)
            {
                if (existing.CreatorPilotId == creatorPilotId && !existing.Joined)
                {
                    existing.LastUsedUtc = UtcNow();
                    Persist();
                    return existing.Code;
                }
            }

            string code;
            do { code = NewCode(); } while (_invites.ContainsKey(code));
            _invites[code] = new TagInvite
            {
                Code = code,
                CreatorPilotId = creatorPilotId,
                CreatorName = name,
                CreatedUtc = UtcNow(),
                LastUsedUtc = UtcNow(),
            };
            Persist();
            return code;
        }
    }

    public TagInvite Join(string code, uint partnerPilotId, string partnerName)
    {
        if (partnerPilotId == 0) throw new ArgumentOutOfRangeException(nameof(partnerPilotId));
        var key = Normalize(code);
        if (key.Length != CodeLength) throw new InvalidOperationException("Invalid tag code.");
        lock (_gate)
        {
            PruneExpired();
            if (!_invites.TryGetValue(key, out var inv))
                throw new InvalidOperationException("Tag code not found. Check that you typed it correctly and that the matchmaker is the same one your partner is using.");
            if (inv.CreatorPilotId == partnerPilotId)
                throw new InvalidOperationException("You cannot join your own tag code.");
            if (inv.Joined && inv.PartnerPilotId != partnerPilotId)
                throw new InvalidOperationException("That tag code is already in use by another player.");
            // Idempotent re-join by the same partner (page refresh).
            inv.PartnerPilotId = partnerPilotId;
            var cleaned = CleanName(partnerName);
            if (cleaned.Length > 0) inv.PartnerName = cleaned;
            inv.JoinedUtc ??= UtcNow();
            inv.LastUsedUtc = UtcNow();
            Persist();
            return Clone(inv);
        }
    }

    public TagInvite? Get(string code)
    {
        var key = Normalize(code);
        lock (_gate)
        {
            PruneExpired();
            return _invites.TryGetValue(key, out var inv) ? Clone(inv) : null;
        }
    }

    /// <summary>Invites this pilot created or joined, newest first.</summary>
    public IReadOnlyList<TagInvite> ForPilot(uint wirePilotId)
    {
        if (wirePilotId == 0) return Array.Empty<TagInvite>();
        lock (_gate)
        {
            PruneExpired();
            var mine = _invites.Values
                .Where(i => i.CreatorPilotId == wirePilotId || i.PartnerPilotId == wirePilotId)
                .OrderByDescending(i => i.CreatedUtc)
                .ToList();
            // A LoadCard / Teams tab refresh keeps a team alive; an unjoined code is NOT refreshed by this
            // (only by its creator pressing "Create a code" again), so a forgotten open code still expires.
            var touched = false;
            foreach (var i in mine.Where(i => i.Joined)) { i.LastUsedUtc = UtcNow(); touched = true; }
            if (touched) Persist();
            return mine.Select(Clone).ToList();
        }
    }

    /// <summary>
    /// Save shared team cosmetics for a joined invite. Only the creator or the partner may write.
    /// The store stamps <see cref="TagTeamSettings.UpdatedUtc"/> with its own clock (last request wins).
    /// </summary>
    public TagInvite UpdateSettings(string code, uint byPilotId, TagTeamSettings settings)
    {
        if (byPilotId == 0) throw new ArgumentOutOfRangeException(nameof(byPilotId));
        if (settings is null) throw new ArgumentNullException(nameof(settings));
        var key = Normalize(code);
        if (key.Length != CodeLength) throw new InvalidOperationException("Invalid tag code.");
        lock (_gate)
        {
            PruneExpired();
            if (!_invites.TryGetValue(key, out var inv))
                throw new InvalidOperationException("Tag code not found.");
            if (inv.CreatorPilotId != byPilotId && inv.PartnerPilotId != byPilotId)
                throw new InvalidOperationException("Only the two partners can update this team's settings.");
            var name = (settings.TeamName ?? "").Trim();
            if (name.Length == 0) name = "EXTREME TEAM";
            if (name.Length > 32) name = name[..32];
            inv.Settings = new TagTeamSettings
            {
                TeamName = name,
                BackgroundPartsId = settings.BackgroundPartsId,
                EffectId = settings.EffectId,
                EmblemId = settings.EmblemId,
                BgmId = settings.BgmId,
                NameColorId = settings.NameColorId,
                UpdatedUtc = UtcNow(),
                UpdatedByPilotId = byPilotId,
            };
            inv.LastUsedUtc = UtcNow();
            Persist();
            return Clone(inv);
        }
    }

    /// <summary>Longest player name the store keeps (the game's own limit is shorter; this only bounds abuse).</summary>
    public const int MaxNameLength = 32;

    /// <summary>
    /// Trim a player name, drop control / format characters and cut it to <see cref="MaxNameLength"/>.
    /// Returns "" for null / blank input.
    /// </summary>
    public static string CleanName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var sb = new System.Text.StringBuilder(Math.Min(name.Length, MaxNameLength));
        foreach (var c in name)
        {
            var cat = char.GetUnicodeCategory(c);
            if (cat is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.Surrogate or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator or System.Globalization.UnicodeCategory.OtherNotAssigned)
                continue;
            sb.Append(c);
        }
        var s = sb.ToString().Trim();
        return s.Length > MaxNameLength ? s[..MaxNameLength].TrimEnd() : s;
    }

    /// <summary>
    /// Rename fix 2026-11-15: store this pilot's current player name in every invite it created or joined
    /// (creatorName / partnerName). Card servers call this on each tag-team sync (card insert, Teams tab), so a
    /// rename after joining reaches the partner's server. Blank names are ignored. Returns how many invites changed.
    /// </summary>
    public int UpdateName(uint wirePilotId, string? name)
    {
        if (wirePilotId == 0) return 0;
        var clean = CleanName(name);
        if (clean.Length == 0) return 0;
        lock (_gate)
        {
            PruneExpired();
            var changed = 0;
            foreach (var inv in _invites.Values)
            {
                if (inv.CreatorPilotId == wirePilotId && inv.CreatorName != clean) { inv.CreatorName = clean; changed++; }
                if (inv.PartnerPilotId == wirePilotId && inv.PartnerName != clean) { inv.PartnerName = clean; changed++; }
            }
            if (changed > 0) Persist();
            return changed;
        }
    }

    /// <summary>
    /// Team delete 2026-11-15: either partner (creator or joined partner, by wire pilot id) removes a code. The
    /// invite and every am_id registration of the code are dropped, so the next sync cannot re-create the team.
    /// Returns false when the code does not exist (already deleted / expired: callers treat that as done).
    /// Throws when the caller is not one of the two partners.
    /// </summary>
    public bool Delete(string code, uint byPilotId)
    {
        if (byPilotId == 0) throw new ArgumentOutOfRangeException(nameof(byPilotId));
        var key = Normalize(code);
        if (key.Length != CodeLength) throw new InvalidOperationException("Invalid tag code.");
        lock (_gate)
        {
            PruneExpired();
            if (!_invites.TryGetValue(key, out var inv)) return false;
            if (inv.CreatorPilotId != byPilotId && inv.PartnerPilotId != byPilotId)
                throw new InvalidOperationException("Only the two partners can delete this team.");
            _invites.Remove(key);
            foreach (var am in _codesByAm.Keys.ToList())
            {
                var left = _codesByAm[am].Where(c => !string.Equals(Normalize(c), key, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (left.Length == 0) _codesByAm.Remove(am);
                else if (left.Length != _codesByAm[am].Length) _codesByAm[am] = left;
            }
            Persist();
            return true;
        }
    }

    /// <summary>
    /// Friend requests 2026-11-15: make sure the two pilots share a joined team code. Returns the existing joined
    /// code of the pair if there is one (either direction), otherwise creates a new code that is already joined
    /// (creator = <paramref name="creatorPilotId"/>, partner = <paramref name="partnerPilotId"/>). Card servers pick
    /// it up on their next tag-team sync (card insert / Teams tab). Returns (code, created).
    /// </summary>
    public (string Code, bool Created) EnsureJoinedPair(uint creatorPilotId, string creatorName, uint partnerPilotId, string partnerName)
    {
        if (creatorPilotId == 0) throw new ArgumentOutOfRangeException(nameof(creatorPilotId));
        if (partnerPilotId == 0 || partnerPilotId == creatorPilotId) throw new ArgumentOutOfRangeException(nameof(partnerPilotId));
        lock (_gate)
        {
            PruneExpired();
            var existing = _invites.Values.FirstOrDefault(i => i.Joined && IsPair(i, creatorPilotId, partnerPilotId));
            if (existing != null)
            {
                existing.LastUsedUtc = UtcNow();
                Persist();
                return (existing.Code, false);
            }
            string code;
            do { code = NewCode(); } while (_invites.ContainsKey(code));
            var now = UtcNow();
            _invites[code] = new TagInvite
            {
                Code = code,
                CreatorPilotId = creatorPilotId,
                CreatorName = CleanName(creatorName),
                PartnerPilotId = partnerPilotId,
                PartnerName = CleanName(partnerName),
                CreatedUtc = now,
                JoinedUtc = now,
                LastUsedUtc = now,
            };
            Persist();
            return (code, true);
        }
    }

    /// <summary>Codes (joined or open-and-joined) the two pilots share, in either direction.</summary>
    public IReadOnlyList<string> PairCodes(uint a, uint b)
    {
        if (a == 0 || b == 0) return Array.Empty<string>();
        lock (_gate)
        {
            PruneExpired();
            return _invites.Values.Where(i => i.Joined && IsPair(i, a, b)).Select(i => i.Code).ToList();
        }
    }

    /// <summary>Delete every joined code the two pilots share (explicit choice when removing / blocking a friend).
    /// Returns the deleted codes.</summary>
    public IReadOnlyList<string> DeletePair(uint byPilotId, uint other)
    {
        var codes = PairCodes(byPilotId, other);
        var done = new List<string>();
        foreach (var c in codes)
            if (Delete(c, byPilotId)) done.Add(c);
        return done;
    }

    private static bool IsPair(TagInvite i, uint a, uint b) =>
        (i.CreatorPilotId == a && i.PartnerPilotId == b) || (i.CreatorPilotId == b && i.PartnerPilotId == a);

    /// <summary>
    /// Bind the codes this am_id will search with on world 5. Security hardening: only codes that exist and that
    /// this am_id (= wire pilot id) created or joined are kept, so a leaked code cannot be used to search as
    /// somebody's partner. Returns the codes that were accepted.
    /// </summary>
    public IReadOnlyList<string> RegisterSearch(uint amId, IEnumerable<string> codes)
    {
        if (amId == 0) return Array.Empty<string>();
        var requested = (codes ?? Array.Empty<string>())
            .Select(Normalize)
            .Where(c => c.Length == CodeLength)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        lock (_gate)
        {
            PruneExpired();
            var list = requested
                .Where(c => _invites.TryGetValue(c, out var inv) &&
                            (inv.CreatorPilotId == amId || inv.PartnerPilotId == amId))
                .ToArray();
            foreach (var c in list) _invites[c].LastUsedUtc = UtcNow();
            if (list.Length == 0) _codesByAm.Remove(amId);
            else _codesByAm[amId] = list;
            Persist();
            return list;
        }
    }

    public IReadOnlyList<string> CodesForAm(uint amId)
    {
        lock (_gate)
        {
            PruneExpired();
            return _codesByAm.TryGetValue(amId, out var list) ? list.ToArray() : Array.Empty<string>();
        }
    }

    /// <summary>"ABCD2345" -> "AB******" for logs.</summary>
    public static string MaskCode(string? code)
    {
        var c = (code ?? "").Trim();
        return c.Length <= 2 ? new string('*', c.Length) : c[..2] + new string('*', c.Length - 2);
    }

    public static string Normalize(string? code) =>
        (code ?? "").Trim().ToUpperInvariant();

    /// <summary>Remove expired codes (and their am_id registrations). Lock held. Returns how many were removed.</summary>
    private int PruneExpired()
    {
        var now = UtcNow();
        var dead = _invites.Values.Where(i => IsExpired(i, now)).Select(i => Normalize(i.Code)).ToList();
        if (dead.Count == 0) return 0;
        foreach (var c in dead) _invites.Remove(c);
        foreach (var am in _codesByAm.Keys.ToList())
        {
            var left = _codesByAm[am].Where(c => _invites.ContainsKey(c)).ToArray();
            if (left.Length == 0) _codesByAm.Remove(am);
            else _codesByAm[am] = left;
        }
        Persist();
        return dead.Count;
    }

    private bool IsExpired(TagInvite i, DateTime now)
    {
        var ttl = i.Joined ? JoinedCodeTtl : OpenCodeTtl;
        if (ttl is null || ttl.Value <= TimeSpan.Zero) return false;
        var last = i.LastUsedUtc ?? i.JoinedUtc ?? i.CreatedUtc;
        if (i.JoinedUtc > last) last = i.JoinedUtc.Value;
        return now - last > ttl.Value;
    }

    /// <summary>Codes come from a CSPRNG (an attacker who saw some codes must not predict the next one).</summary>
    private static string NewCode()
    {
        Span<char> chars = stackalloc char[CodeLength];
        for (var i = 0; i < CodeLength; i++)
            chars[i] = Alphabet[System.Security.Cryptography.RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(chars);
    }

    private void Persist()
    {
        if (_path == null) return;
        var snap = new Snapshot
        {
            Invites = _invites.Values.ToList(),
            CodesByAm = _codesByAm.ToDictionary(kv => kv.Key, kv => kv.Value),
        };
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(snap, JsonOpts));
        File.Move(tmp, _path, overwrite: true);
    }

    private static TagInvite Clone(TagInvite i) => new()
    {
        Code = i.Code,
        CreatorPilotId = i.CreatorPilotId,
        CreatorName = i.CreatorName,
        PartnerPilotId = i.PartnerPilotId,
        PartnerName = i.PartnerName,
        CreatedUtc = i.CreatedUtc,
        JoinedUtc = i.JoinedUtc,
        LastUsedUtc = i.LastUsedUtc,
        Settings = CloneSettings(i.Settings),
    };

    internal static TagTeamSettings? CloneSettings(TagTeamSettings? s) =>
        s is null ? null : new TagTeamSettings
        {
            TeamName = s.TeamName,
            BackgroundPartsId = s.BackgroundPartsId,
            EffectId = s.EffectId,
            EmblemId = s.EmblemId,
            BgmId = s.BgmId,
            NameColorId = s.NameColorId,
            UpdatedUtc = s.UpdatedUtc,
            UpdatedByPilotId = s.UpdatedByPilotId,
        };

    private sealed class Snapshot
    {
        public List<TagInvite> Invites { get; set; } = new();
        public Dictionary<uint, string[]> CodesByAm { get; set; } = new();
    }
}
