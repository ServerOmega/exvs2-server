using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [exvs2-lobbies 2026-11-17] A Custom Match room (カスタムマッチ). Made from the launcher / card server web UI (stand-in
/// for vsmobile), joined with its room code, listed on the LM by LoadRoom and picked there with RegisterRoom. Pilot ids
/// are wire ids (<see cref="PilotId.Wire"/>), so one registry can serve several card servers. No card secrets are stored.
/// What each option does on the LM and the cabinet: CUSTOM_ROOM_OPTIONS.md.
/// </summary>
public sealed class CustomRoom
{
    /// <summary>LoadRoom.RoomGroup.tag_id, RegisterRoom.room_id, PreLoadCard.matching_tag.id and the cabinet's MMS attr2
    /// in the tag worlds (6-9, 24, 26-33), so the matchmaker's hard bucket already keeps rooms apart.</summary>
    public uint RoomId { get; set; }
    /// <summary>Room code (LoadRoom.RoomGroup.registration_code; not shown by the LM).</summary>
    public string Code { get; set; } = "";
    /// <summary>PreLoadCard.matching_tag.tag_name: line 2 of the cabinet's card-touch "custom set" panel.</summary>
    public string Name { get; set; } = "";
    public uint OwnerPilotId { get; set; }
    public string OwnerName { get; set; } = "";
    /// <summary>2 = private room (LM list, up to 7), 4 = public room (LM's single public slot), 1 = event room (skipped
    /// by the LM list, emitted as 2 there; the cabinet only honours matching_tag.world_id for type 1).</summary>
    public uint TagType { get; set; } = 2;
    /// <summary>1 = solo (shuffle), 2 = team, 3 = mix. The cabinet checks the sortie against 1 / 2.</summary>
    public uint MatchingType { get; set; } = 1;
    /// <summary>Unit setting rule (LM "Rule_Limited": 0 = off / なし, non-zero = on / あり). On the cabinet a non-zero
    /// rule adds matching_tag.selectable_ms_id to the usable units (we send no list, so on = display only).</summary>
    public uint RuleType { get; set; } = 1;
    /// <summary>Fes / Xross rule (RoomGroup.fes_rule_type and matching_tag.fes_rule_type): 0 none, 1-7, 10-14, 20-24.</summary>
    public uint FesRuleType { get; set; }
    /// <summary>Preset comment CUSTOM_MTCH_MSG_n (RoomGroup.policy), 0 = none, 1-11.</summary>
    public uint Comment { get; set; }
    /// <summary>Class range shown on the LM (1 Pilot … 4 Over) and checked by the card server on join.</summary>
    public uint ClassIdMin { get; set; } = 1;
    public uint ClassIdMax { get; set; } = 4;
    /// <summary>Grade range shown with the class (1 … 11).</summary>
    public uint GradeIdMin { get; set; } = 1;
    public uint GradeIdMax { get; set; } = 11;
    /// <summary>Win-rate range shown on the LM as "upper%~lower%" (display only).</summary>
    public uint WinRateUpper { get; set; } = 100;
    public uint WinRateLower { get; set; }
    /// <summary>matching_tag.timer (0 = not sent, game default). EXPERIMENTAL: the cabinet uses it as the battle timer.</summary>
    public uint Timer { get; set; }
    /// <summary>matching_tag.revenge_flag (rematch allowed). EXPERIMENTAL.</summary>
    public bool RevengeFlag { get; set; }
    /// <summary>matching_tag.randomstage_only_flag (random stage only). EXPERIMENTAL.</summary>
    public bool RandomStageOnly { get; set; }
    /// <summary>World sent in PreLoadCard.matching_tag.world_id (0 = the configured default for the matching type).</summary>
    public uint WorldId { get; set; }
    public uint MemberLimit { get; set; } = 32;
    public List<uint> Members { get; set; } = new();
    /// <summary>Member count (also set when <see cref="Members"/> is withheld in a code lookup).</summary>
    public int MemberCount { get; set; }
    /// <summary>Display names of members (pilot id → name) for the web UI.</summary>
    public Dictionary<uint, string> MemberNames { get; set; } = new();
    public DateTime CreatedUtc { get; set; }
    /// <summary>Opening time (LoadRoom start_date). Default = creation time.</summary>
    public DateTime StartUtc { get; set; }
    /// <summary>Closing time (LoadRoom end_date, matching_tag.end_date). The room is removed then.</summary>
    public DateTime ExpiresUtc { get; set; }

    /// <summary>[2026-11-23 room federation] Display name of the server that keeps this room (its "home"). Null on a
    /// single-server registry. Rooms made with federation on carry the home's wire block in <see cref="RoomId"/>
    /// (<see cref="CustomRoomStore.BlockOfRoom"/>), so any peer can tell where to send a search for it.</summary>
    public string? HomeServer { get; set; }
    /// <summary>[room federation] Federation id ("srv1-...") of the home server; null on a single-server registry.</summary>
    public string? HomeServerId { get; set; }

    [JsonIgnore] public DateTime OpensUtc => StartUtc == default ? CreatedUtc : StartUtc;
    public bool IsOpenAt(DateTime utc) => OpensUtc <= utc && utc < ExpiresUtc;
}

/// <summary>Options for a new room. Null = default. See <see cref="CustomRoomStore.Validate"/>.</summary>
public sealed class CustomRoomOptions
{
    public string Name { get; set; } = "";
    public uint TagType { get; set; } = 2;
    public uint MatchingType { get; set; } = 1;
    public uint RuleType { get; set; } = 1;
    public uint WorldId { get; set; }
    public uint MemberLimit { get; set; }
    public uint FesRuleType { get; set; }
    public uint Comment { get; set; }
    public uint? ClassIdMin { get; set; }
    public uint? ClassIdMax { get; set; }
    public uint? GradeIdMin { get; set; }
    public uint? GradeIdMax { get; set; }
    public uint? WinRateUpper { get; set; }
    public uint? WinRateLower { get; set; }
    public uint Timer { get; set; }
    public bool RevengeFlag { get; set; }
    public bool RandomStageOnly { get; set; }
    /// <summary>Opening time; null or in the past = now.</summary>
    public DateTime? StartUtc { get; set; }
    /// <summary>Closing time; null = the end of the room day. Never after the day reset.</summary>
    public DateTime? EndUtc { get; set; }
}

/// <summary>Valid values for the room options (shared by the store, the web UI and the docs).</summary>
public static class CustomRoomLimits
{
    public const uint ClassMin = 1, ClassMax = 4;          // Pilot, Valiant, Ace, Over
    public const uint GradeMin = 1, GradeMax = 11;
    public const uint CommentMax = 11;                     // CUSTOM_MTCH_MSG_1..11
    public const uint MaxTimer = 999;
    public const int MaxNameBytes = 36;                    // the cabinet copies 0x24 bytes of tag_name
    public static readonly uint[] TagTypes = { 1, 2, 4 };
    public static readonly uint[] MatchingTypes = { 1, 2, 3 };
    /// <summary>LM [exe addr]: 1-7 → kinds DUAL..MUGEN, 10-14 → ONE_0..4, 20-24 → ONEXU_0..4; anything else shows none.</summary>
    public static readonly uint[] FesRuleTypes = { 0, 1, 2, 3, 4, 5, 6, 7, 10, 11, 12, 13, 14, 20, 21, 22, 23, 24 };
    public static bool IsFesRule(uint v) => Array.IndexOf(FesRuleTypes, v) >= 0;
    /// <summary>Fes rules that are a real 1on1 (ONE_0..4 = 10-14, ONEXU_0..4 = 20-24): one human per side.
    /// Dual Select (1) and the other 1-7 rules are normal 2v2 battles (Dual Select = each player picks two MS and
    /// chooses one just before the VS screen), so a solo still needs a partner there.</summary>
    public static bool IsOneOnOneFes(uint v) => v is >= 10 and <= 14 or >= 20 and <= 24;
}

public enum CustomRoomStatus
{
    Ok = 0,
    NotFound = 1,
    Full = 2,
    NotMember = 3,
    TooManyRooms = 4,
    Invalid = 5,
    NotOwner = 6,
    /// <summary>The card is outside the room's class range (card-server check on join).</summary>
    NotAllowed = 7,
    /// <summary>[room federation] The room lives on another server that did not answer (down or unreachable).
    /// <see cref="CustomRoomResult.Error"/> says which. Older Clients show the error text.</summary>
    HomeUnreachable = 8,
}

/// <summary>[room federation] This registry's membership of a room kept by another server (so the pilot's room list
/// and LM pick still work here). The home stays the authority: this is a cache plus the home's id.</summary>
public sealed class RemoteRoomRef
{
    public uint PilotId { get; set; }
    public string Home { get; set; } = "";
    public uint RoomId { get; set; }
    public string Code { get; set; } = "";
    public DateTime ExpiresUtc { get; set; }
    /// <summary>Last copy the home sent (settings, members, hours).</summary>
    public CustomRoom? Copy { get; set; }
}

/// <summary>Outcome of create / join / leave / register. <see cref="Room"/> is a copy. <see cref="Error"/> explains Invalid.</summary>
public sealed record CustomRoomResult(CustomRoomStatus Status, CustomRoom? Room = null, string? Error = null)
{
    [JsonIgnore] public bool Ok => Status == CustomRoomStatus.Ok;
}

/// <summary>One person in an operator room row. No room code.</summary>
public readonly record struct OperatorRoomPerson(uint PilotId, string Name);

/// <summary>A custom room as the operator page shows it. <see cref="CustomRoom.Code"/> is not a field here.</summary>
public sealed record OperatorRoomInfo(
    uint RoomId, string Name, string Kind, string Mode, string Place, int Members, bool Open,
    IReadOnlyList<OperatorRoomPerson> People);

/// <summary>
/// In-memory + JSON-backed Custom Match room registry. Rooms expire at the end of the day (the configured reset hour
/// in the configured zone); a pilot's LM pick (RegisterRoom) is kept until its room expires. Thread-safe.
/// </summary>
public sealed class CustomRoomStore
{
    public const int CodeLength = 6;
    // Same alphabet as online-tag codes: no 0/O/1/I, so a code can be read aloud or off a screenshot.
    private const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    public const uint MaxMemberLimit = 64;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    private readonly string? _path;
    private readonly Dictionary<string, CustomRoom> _byCode = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, uint> _selected = new(); // pilot -> room id (LM RegisterRoom)
    private uint _nextRoomId = 1;
    private readonly List<RemoteRoomRef> _remote = new();

    /// <summary>[room federation] Room id = wire block (12 bits) &lt;&lt; 19 | a 19-bit sequence, always below 2^31 (a signed
    /// 32-bit id on the cabinet stays positive). Ids below 2^19 are single-server rooms (block 0, the pre-federation ids).</summary>
    public const int RoomSeqBits = 19;
    public const uint RoomSeqMask = (1u << RoomSeqBits) - 1;
    /// <summary>The home block a room id names (0 = single-server / older room id).</summary>
    public static uint BlockOfRoom(long roomId) => roomId is > 0 and <= 0x7FFFFFFF ? (uint)(roomId >> RoomSeqBits) & 0xFFFu : 0;
    /// <summary>[room federation] Wire block (OnlineTag.ServerId) put into new room ids; 0 = single-server ids (1, 2, 3 ...).
    /// Read on every create, so it follows the server id once it is known.</summary>
    public Func<uint> HomeBlock { get; set; } = () => 0;
    /// <summary>[room federation] This server's name and federation id, stamped on room copies it hands out (null = off).</summary>
    public Func<(string Id, string Name)?> HomeInfo { get; set; } = () => null;

    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;
    public TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Local;
    public int DayResetHour { get; set; }
    public uint DefaultMemberLimit { get; set; } = 32;
    public int MaxRoomsPerOwner { get; set; } = 3;
    public int MaxRoomsPerPilot { get; set; } = 10;
    /// <summary>Class range for rooms made without one (CustomRooms.ClassIdMin / ClassIdMax).</summary>
    public uint DefaultClassIdMin { get; set; } = CustomRoomLimits.ClassMin;
    public uint DefaultClassIdMax { get; set; } = CustomRoomLimits.ClassMax;
    public Action<string>? Log { get; set; }

    public CustomRoomStore(string? statePath = null)
    {
        _path = string.IsNullOrWhiteSpace(statePath) ? null : statePath;
        if (_path == null || !File.Exists(_path)) return;
        try
        {
            var snap = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(_path), JsonOpts);
            if (snap == null) return;
            foreach (var r in snap.Rooms ?? new())
                if (!string.IsNullOrWhiteSpace(r.Code) && r.RoomId != 0)
                {
                    r.MemberNames ??= new();
                    _byCode[Normalize(r.Code)] = r;
                }
            foreach (var kv in snap.Selected ?? new()) _selected[kv.Key] = kv.Value;
            foreach (var x in snap.RemoteRooms ?? new())
                if (x.PilotId != 0 && x.RoomId != 0 && x.Home.Length > 0) _remote.Add(x);
            _nextRoomId = Math.Max(snap.NextRoomId, _byCode.Values.Select(r => r.RoomId & RoomSeqMask).DefaultIfEmpty(0u).Max() + 1);
        }
        catch (Exception)
        {
            // corrupt state: start empty
        }
    }

    public int Count { get { lock (_gate) { Prune(); return _byCode.Count; } } }

    public static string Normalize(string? code) => (code ?? "").Trim().Replace("-", "").ToUpperInvariant();

    /// <summary>Public-ish view of a room copy for a code lookup: settings and member count, no member ids or names.</summary>
    public static CustomRoom? Summary(CustomRoom? r)
    {
        if (r == null) return null;
        r.MemberCount = r.Members.Count;
        r.Members = new List<uint>();
        r.MemberNames = new Dictionary<uint, string>();
        return r;
    }

    /// <summary>Masked code for logs (AB****).</summary>
    public static string MaskCode(string? code)
    {
        var c = Normalize(code);
        return c.Length <= 2 ? new string('*', c.Length) : c[..2] + new string('*', c.Length - 2);
    }

    /// <summary>End of the room day for <paramref name="utc"/>: the next DayResetHour in <see cref="Zone"/>.</summary>
    public DateTime EndOfDayUtc(DateTime utc)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);
        var reset = local.Date.AddHours(Math.Clamp(DayResetHour, 0, 23));
        if (reset <= local) reset = reset.AddDays(1);
        try
        {
            return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(reset, DateTimeKind.Unspecified), Zone);
        }
        catch (ArgumentException)
        {
            // reset hour falls in a DST gap: use one hour later
            return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(reset.AddHours(1), DateTimeKind.Unspecified), Zone);
        }
    }

    /// <summary>Checks <paramref name="o"/>; null = valid. <paramref name="now"/> / <paramref name="endOfDay"/> bound the hours.</summary>
    public static string? Validate(CustomRoomOptions o, DateTime now, DateTime endOfDay)
    {
        if (Array.IndexOf(CustomRoomLimits.TagTypes, o.TagType) < 0) return "Room kind must be private (2) or public (4).";
        if (Array.IndexOf(CustomRoomLimits.MatchingTypes, o.MatchingType) < 0) return "Mode must be solo (1), team (2) or mix (3).";
        if (o.MemberLimit != 0 && (o.MemberLimit < 2 || o.MemberLimit > MaxMemberLimit)) return $"Member limit must be 2-{MaxMemberLimit}.";
        if (o.RuleType > 3) return "Unit setting rule must be 0 (off) or 1 (on).";
        if (!CustomRoomLimits.IsFesRule(o.FesRuleType)) return "Unknown fes rule.";
        if (o.Comment > CustomRoomLimits.CommentMax) return $"Comment must be 0-{CustomRoomLimits.CommentMax}.";
        if (o.Timer > CustomRoomLimits.MaxTimer) return $"Timer must be 0-{CustomRoomLimits.MaxTimer}.";
        uint cMin = o.ClassIdMin ?? CustomRoomLimits.ClassMin, cMax = o.ClassIdMax ?? CustomRoomLimits.ClassMax;
        if (cMin < CustomRoomLimits.ClassMin || cMax > CustomRoomLimits.ClassMax || cMin > cMax) return "Class range must be 1-4 with min <= max.";
        uint gMin = o.GradeIdMin ?? CustomRoomLimits.GradeMin, gMax = o.GradeIdMax ?? CustomRoomLimits.GradeMax;
        if (gMin < CustomRoomLimits.GradeMin || gMax > CustomRoomLimits.GradeMax) return "Grade range must be 1-11.";
        if (cMin == cMax && gMin > gMax) return "Grade min must not be above grade max in a single class.";
        uint wUp = o.WinRateUpper ?? 100, wLow = o.WinRateLower ?? 0;
        if (wUp > 100 || wLow > wUp) return "Win rate must be 0-100% with lower <= upper.";
        if (Encoding.UTF8.GetByteCount(TagInviteStore.CleanName(o.Name)) > CustomRoomLimits.MaxNameBytes)
            return $"Name is too long (max {CustomRoomLimits.MaxNameBytes} bytes, about 12 Japanese or 36 Latin characters).";
        var start = o.StartUtc is DateTime st && Utc(st) > now ? Utc(st) : now;
        var end = o.EndUtc is DateTime en ? Utc(en) : endOfDay;
        if (start >= endOfDay) return "Opening time must be before today's reset.";
        if (end > endOfDay) return "Closing time must not be after today's reset.";
        if (end <= start || end <= now) return "Closing time must be after the opening time and in the future.";
        return null;
    }

    private static DateTime Utc(DateTime t) => t.Kind switch
    {
        DateTimeKind.Utc => t,
        DateTimeKind.Local => t.ToUniversalTime(),
        _ => DateTime.SpecifyKind(t, DateTimeKind.Utc),
    };

    public CustomRoomResult Create(uint ownerPilotId, string ownerName, CustomRoomOptions? options = null)
    {
        if (ownerPilotId == 0) return new(CustomRoomStatus.Invalid, null, "Owner pilot id is required.");
        var o = options ?? new CustomRoomOptions();
        lock (_gate)
        {
            Prune();
            var now = UtcNow();
            var eod = EndOfDayUtc(now);
            var err = Validate(o, now, eod);
            if (err != null) return new(CustomRoomStatus.Invalid, null, err);
            if (_byCode.Values.Count(r => r.OwnerPilotId == ownerPilotId) >= Math.Max(1, MaxRoomsPerOwner))
                return new(CustomRoomStatus.TooManyRooms);
            if (_byCode.Values.Count(r => r.Members.Contains(ownerPilotId)) >= Math.Max(1, MaxRoomsPerPilot))
                return new(CustomRoomStatus.TooManyRooms);
            string code;
            do { code = NewCode(); } while (_byCode.ContainsKey(code));
            var limit = o.MemberLimit == 0 ? DefaultMemberLimit : o.MemberLimit;
            var owner = TagInviteStore.CleanName(ownerName);
            var room = new CustomRoom
            {
                RoomId = NextId(),
                Code = code,
                Name = TagInviteStore.CleanName(o.Name),
                OwnerPilotId = ownerPilotId,
                OwnerName = owner,
                TagType = o.TagType,
                MatchingType = o.MatchingType,
                RuleType = o.RuleType,
                FesRuleType = o.FesRuleType,
                Comment = o.Comment,
                ClassIdMin = o.ClassIdMin ?? DefaultClassIdMin,
                ClassIdMax = o.ClassIdMax ?? DefaultClassIdMax,
                GradeIdMin = o.GradeIdMin ?? CustomRoomLimits.GradeMin,
                GradeIdMax = o.GradeIdMax ?? CustomRoomLimits.GradeMax,
                WinRateUpper = o.WinRateUpper ?? 100,
                WinRateLower = o.WinRateLower ?? 0,
                Timer = o.Timer,
                RevengeFlag = o.RevengeFlag,
                RandomStageOnly = o.RandomStageOnly,
                WorldId = o.WorldId,
                MemberLimit = Math.Clamp(limit, 2u, MaxMemberLimit),
                Members = new List<uint> { ownerPilotId },
                MemberNames = string.IsNullOrEmpty(owner) ? new() : new() { [ownerPilotId] = owner },
                CreatedUtc = now,
                StartUtc = o.StartUtc is DateTime st && Utc(st) > now ? Utc(st) : now,
                ExpiresUtc = o.EndUtc is DateTime en ? Utc(en) : eod,
            };
            if (room.ClassIdMin > room.ClassIdMax) (room.ClassIdMin, room.ClassIdMax) = (CustomRoomLimits.ClassMin, CustomRoomLimits.ClassMax);
            _byCode[code] = room;
            Persist();
            Log?.Invoke($"ROOM-CREATE id={room.RoomId} code={MaskCode(code)} owner={ownerPilotId} matching={room.MatchingType} " +
                        $"tag={room.TagType} limit={room.MemberLimit} fes={room.FesRuleType} rule={room.RuleType}");
            return new(CustomRoomStatus.Ok, Own(room));
        }
    }

    /// <summary>Next free room id: the plain counter on a single-server registry, block + 19-bit sequence with federation.</summary>
    private uint NextId()
    {
        var block = HomeBlock() & 0xFFFu;
        if (block == 0) return _nextRoomId++;
        for (var i = 0u; i <= RoomSeqMask; i++)
        {
            var seq = (_nextRoomId - 1) % RoomSeqMask + 1;   // 1 .. 2^19-1
            _nextRoomId = seq + 1;
            var id = (block << RoomSeqBits) | seq;
            if (!_byCode.Values.Any(r => r.RoomId == id)) return id;
        }
        throw new InvalidOperationException("no free room id");
    }

    public CustomRoomResult Join(string code, uint pilotId, string? name = null)
    {
        if (pilotId == 0) return new(CustomRoomStatus.Invalid, null, "Pilot id is required.");
        lock (_gate)
        {
            Prune();
            if (!_byCode.TryGetValue(Normalize(code), out var room)) return new(CustomRoomStatus.NotFound);
            var clean = TagInviteStore.CleanName(name);
            if (room.Members.Contains(pilotId))
            {
                if (clean.Length > 0 && (!room.MemberNames.TryGetValue(pilotId, out var had) || had != clean))
                {
                    room.MemberNames[pilotId] = clean;
                    Persist();
                }
                return new(CustomRoomStatus.Ok, Own(room));
            }
            if (room.Members.Count >= room.MemberLimit) return new(CustomRoomStatus.Full, Own(room));
            if (_byCode.Values.Count(r => r.Members.Contains(pilotId)) >= Math.Max(1, MaxRoomsPerPilot))
                return new(CustomRoomStatus.TooManyRooms);
            room.Members.Add(pilotId);
            if (clean.Length > 0) room.MemberNames[pilotId] = clean;
            Persist();
            Log?.Invoke($"ROOM-JOIN id={room.RoomId} pilot={pilotId} members={room.Members.Count}");
            return new(CustomRoomStatus.Ok, Own(room));
        }
    }

    /// <summary>Leave a room. The owner leaving closes it.</summary>
    public CustomRoomResult Leave(string code, uint pilotId)
    {
        lock (_gate)
        {
            Prune();
            if (!_byCode.TryGetValue(Normalize(code), out var room)) return new(CustomRoomStatus.NotFound);
            if (!room.Members.Contains(pilotId)) return new(CustomRoomStatus.NotMember);
            if (room.OwnerPilotId == pilotId)
            {
                RemoveRoom(room);
                Log?.Invoke($"ROOM-CLOSE id={room.RoomId} by owner");
            }
            else
            {
                room.Members.Remove(pilotId);
                room.MemberNames.Remove(pilotId);
                if (_selected.TryGetValue(pilotId, out var sel) && sel == room.RoomId) _selected.Remove(pilotId);
                Log?.Invoke($"ROOM-LEAVE id={room.RoomId} pilot={pilotId}");
            }
            Persist();
            return new(CustomRoomStatus.Ok, Own(room));
        }
    }

    /// <summary>Owner-only: close the room for everyone.</summary>
    public CustomRoomResult Close(string code, uint pilotId)
    {
        lock (_gate)
        {
            Prune();
            if (!_byCode.TryGetValue(Normalize(code), out var room)) return new(CustomRoomStatus.NotFound);
            if (room.OwnerPilotId != pilotId) return new(CustomRoomStatus.NotOwner);
            RemoveRoom(room);
            Persist();
            Log?.Invoke($"ROOM-CLOSE id={room.RoomId} by owner");
            return new(CustomRoomStatus.Ok, Own(room));
        }
    }

    /// <summary>Room by registry id (matchmaker: MMS attr2 of a Custom Match entry), or null if gone.</summary>
    public CustomRoom? GetById(long roomId)
    {
        lock (_gate)
        {
            Prune();
            var r = _byCode.Values.FirstOrDefault(x => x.RoomId == roomId);
            return r == null ? null : Own(r);
        }
    }

    public CustomRoom? Get(string code)
    {
        lock (_gate)
        {
            Prune();
            return _byCode.TryGetValue(Normalize(code), out var r) ? Own(r) : null;
        }
    }

    /// <summary>Rooms <paramref name="pilotId"/> can enter today (LoadRoom), oldest first.</summary>
    public IReadOnlyList<CustomRoom> RoomsFor(uint pilotId)
    {
        lock (_gate)
        {
            Prune();
            return _byCode.Values.Where(r => r.Members.Contains(pilotId)).OrderBy(r => r.RoomId).Select(Own).ToList();
        }
    }

    /// <summary>LM RegisterRoom: the pilot picks one of its rooms for today's credits.</summary>
    public CustomRoomResult Register(uint pilotId, uint roomId)
    {
        lock (_gate)
        {
            Prune();
            var room = _byCode.Values.FirstOrDefault(r => r.RoomId == roomId);
            if (room == null) return new(CustomRoomStatus.NotFound);
            if (!room.Members.Contains(pilotId)) return new(CustomRoomStatus.NotMember);
            _selected[pilotId] = roomId;
            Persist();
            Log?.Invoke($"ROOM-REGISTER id={roomId} pilot={pilotId}");
            return new(CustomRoomStatus.Ok, Own(room));
        }
    }

    /// <summary>The room picked on the LM today, if it is still open and the pilot is still a member.</summary>
    public CustomRoom? SelectedFor(uint pilotId)
    {
        lock (_gate)
        {
            Prune();
            if (!_selected.TryGetValue(pilotId, out var id)) return null;
            var room = _byCode.Values.FirstOrDefault(r => r.RoomId == id && r.Members.Contains(pilotId));
            // not open yet (start time in the future): no matching_tag, the credit plays normally
            return room == null || !room.IsOpenAt(UtcNow()) ? null : Own(room);
        }
    }

    // ---------------- [2026-12-08 presence] public rooms on the player list ----------------

    /// <summary>A room by id for the player list: this server's own, else a copy of another server's room one of this
    /// server's pilots joined. Null when not known here.</summary>
    public CustomRoom? FindAnyById(long roomId)
    {
        if (roomId <= 0) return null;
        if (GetById(roomId) is { } own) return own;
        lock (_gate)
        {
            PruneRemote();
            var x = _remote.FirstOrDefault(r => r.RoomId == roomId && r.Copy != null);
            return x?.Copy is { } c ? Clone(c) : null;
        }
    }

    /// <summary>Rooms for the operator page. Names and pilot ids only. The room code is never copied out.</summary>
    public IReadOnlyList<OperatorRoomInfo> ForOperator(int max = 100)
    {
        lock (_gate)
        {
            Prune();
            var now = UtcNow();
            return _byCode.Values.OrderBy(r => r.RoomId).Take(Math.Clamp(max, 1, 200)).Select(r =>
            {
                var people = new List<OperatorRoomPerson>();
                if (r.MemberNames is { Count: > 0 })
                    foreach (var kv in r.MemberNames) people.Add(new OperatorRoomPerson(kv.Key, kv.Value ?? ""));
                else
                    foreach (var id in r.Members) people.Add(new OperatorRoomPerson(id, ""));
                return new OperatorRoomInfo(
                    r.RoomId,
                    r.Name ?? "",
                    r.TagType == 4 ? "Public" : r.TagType == 1 ? "Event" : "Private",
                    r.MatchingType == 2 ? "Team" : r.MatchingType == 3 ? "Mix" : "Solo",
                    r.HomeServer ?? "",
                    r.Members.Count > 0 ? r.Members.Count : r.MemberCount,
                    r.IsOpenAt(now),
                    people);
            }).ToList();
        }
    }

    /// <summary>Today's public rooms kept by this server (open now or opening later), oldest first, as summaries: no code,
    /// member ids or names.</summary>
    public IReadOnlyList<CustomRoom> PublicToday(int max = 50)
    {
        lock (_gate)
        {
            Prune();
            return _byCode.Values.Where(r => r.TagType == 4).OrderBy(r => r.RoomId).Take(Math.Max(1, max))
                .Select(r => Summary(Own(r))!).ToList();
        }
    }

    /// <summary>[2026-12-08 private rooms] Today's private rooms kept by this server (open now or opening later), oldest first,
    /// as summaries: no code, member ids or names. Event rooms (tag type 1) aren't listed.</summary>
    public IReadOnlyList<CustomRoom> PrivateToday(int max = 50)
    {
        lock (_gate)
        {
            Prune();
            return _byCode.Values.Where(r => r.TagType == 2).OrderBy(r => r.RoomId).Take(Math.Max(1, max))
                .Select(r => { var c = Summary(Own(r))!; c.Code = ""; return c; }).ToList();
        }
    }

    /// <summary>Join a PUBLIC room by its id (a player list's join link). Private rooms answer NotFound: they still need their code.</summary>
    public CustomRoomResult JoinPublic(long roomId, uint pilotId, string? name = null)
    {
        string code;
        lock (_gate)
        {
            Prune();
            var room = _byCode.Values.FirstOrDefault(r => r.RoomId == roomId);
            if (room == null || room.TagType != 4) return new(CustomRoomStatus.NotFound);
            code = room.Code;
        }
        return Join(code, pilotId, name);
    }

    // ---------------- [room federation] this registry's pilots in rooms kept by other servers ----------------

    /// <summary>Remember that <paramref name="pilotId"/> is in another server's room (after the home said Ok).</summary>
    public void AddRemote(uint pilotId, string home, CustomRoom room)
    {
        lock (_gate)
        {
            PruneRemote();
            _remote.RemoveAll(x => x.PilotId == pilotId && x.RoomId == room.RoomId);
            _remote.Add(new RemoteRoomRef { PilotId = pilotId, Home = home, RoomId = room.RoomId, Code = Normalize(room.Code), ExpiresUtc = room.ExpiresUtc, Copy = Clone(room) });
            // keep the newest MaxRoomsPerPilot per pilot
            var mine = _remote.Where(x => x.PilotId == pilotId).ToList();
            foreach (var old in mine.Take(Math.Max(0, mine.Count - Math.Max(1, MaxRoomsPerPilot)))) _remote.Remove(old);
            Persist();
        }
    }

    /// <summary>Forget a remote membership (left, closed, or the home says it is gone). Also drops it as the LM pick.</summary>
    public bool RemoveRemote(uint pilotId, uint roomId)
    {
        lock (_gate)
        {
            var n = _remote.RemoveAll(x => x.PilotId == pilotId && x.RoomId == roomId);
            if (_selected.TryGetValue(pilotId, out var sel) && sel == roomId && !_byCode.Values.Any(r => r.RoomId == roomId)) { _selected.Remove(pilotId); n++; }
            if (n > 0) Persist();
            return n > 0;
        }
    }

    /// <summary>The home's fresh list of this pilot's rooms there: refresh the copies, drop the ones it no longer lists.</summary>
    public void ReplaceRemote(uint pilotId, string home, IReadOnlyList<CustomRoom> rooms)
    {
        lock (_gate)
        {
            var had = _remote.Where(x => x.PilotId == pilotId && x.Home == home).ToList();
            foreach (var x in had.Where(x => rooms.All(r => r.RoomId != x.RoomId)))
            {
                _remote.Remove(x);
                if (_selected.TryGetValue(pilotId, out var sel) && sel == x.RoomId) _selected.Remove(pilotId);
            }
            foreach (var r in rooms)
            {
                var x = _remote.FirstOrDefault(y => y.PilotId == pilotId && y.RoomId == r.RoomId);
                if (x == null) continue;   // only rooms joined through this registry are mirrored here
                x.Copy = Clone(r); x.ExpiresUtc = r.ExpiresUtc; x.Code = Normalize(r.Code);
            }
            Persist();
        }
    }

    /// <summary>Copies of the pilot's open (not expired) memberships of other servers' rooms.</summary>
    public IReadOnlyList<RemoteRoomRef> RemoteFor(uint pilotId)
    {
        lock (_gate)
        {
            PruneRemote();
            return _remote.Where(x => x.PilotId == pilotId).Select(x => new RemoteRoomRef
            {
                PilotId = x.PilotId, Home = x.Home, RoomId = x.RoomId, Code = x.Code, ExpiresUtc = x.ExpiresUtc,
                Copy = x.Copy == null ? null : Clone(x.Copy),
            }).ToList();
        }
    }

    public RemoteRoomRef? RemoteByCode(uint pilotId, string code) =>
        RemoteFor(pilotId).FirstOrDefault(x => x.Code == Normalize(code));

    public RemoteRoomRef? RemoteById(uint pilotId, uint roomId) =>
        RemoteFor(pilotId).FirstOrDefault(x => x.RoomId == roomId);

    /// <summary>The pilot's pick (local or another server's room id), or null.</summary>
    public uint? SelectedId(uint pilotId)
    {
        lock (_gate) { Prune(); return _selected.TryGetValue(pilotId, out var id) ? id : null; }
    }

    /// <summary>LM / web pick of another server's room (after its home confirmed the membership). Last pick wins.</summary>
    public void SelectRemote(uint pilotId, uint roomId)
    {
        lock (_gate) { _selected[pilotId] = roomId; Persist(); Log?.Invoke($"ROOM-REGISTER id={roomId} pilot={pilotId} (remote room)"); }
    }

    public int RemoteCount { get { lock (_gate) { PruneRemote(); return _remote.Count; } } }

    private void PruneRemote()
    {
        var now = UtcNow();
        var dead = _remote.Where(x => x.ExpiresUtc <= now).ToList();
        if (dead.Count == 0) return;
        foreach (var x in dead)
        {
            _remote.Remove(x);
            if (_selected.TryGetValue(x.PilotId, out var sel) && sel == x.RoomId) _selected.Remove(x.PilotId);
        }
        Persist();
    }

    private void RemoveRoom(CustomRoom room)
    {
        _byCode.Remove(Normalize(room.Code));
        foreach (var p in _selected.Where(kv => kv.Value == room.RoomId).Select(kv => kv.Key).ToList()) _selected.Remove(p);
    }

    private void Prune()
    {
        var now = UtcNow();
        PruneRemote();
        var dead = _byCode.Values.Where(r => r.ExpiresUtc <= now).ToList();
        if (dead.Count == 0) return;
        foreach (var r in dead) RemoveRoom(r);
        Log?.Invoke($"ROOM-EXPIRE {dead.Count} room(s)");
        Persist();
    }

    private static string NewCode()
    {
        Span<char> chars = stackalloc char[CodeLength];
        for (var i = 0; i < CodeLength; i++)
            chars[i] = Alphabet[System.Security.Cryptography.RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(chars);
    }

    private static CustomRoom Clone(CustomRoom r) => new()
    {
        RoomId = r.RoomId, Code = r.Code, Name = r.Name, OwnerPilotId = r.OwnerPilotId, OwnerName = r.OwnerName,
        TagType = r.TagType, MatchingType = r.MatchingType, RuleType = r.RuleType, FesRuleType = r.FesRuleType,
        Comment = r.Comment, ClassIdMin = r.ClassIdMin, ClassIdMax = r.ClassIdMax, GradeIdMin = r.GradeIdMin,
        GradeIdMax = r.GradeIdMax, WinRateUpper = r.WinRateUpper, WinRateLower = r.WinRateLower, Timer = r.Timer,
        RevengeFlag = r.RevengeFlag, RandomStageOnly = r.RandomStageOnly, WorldId = r.WorldId,
        MemberLimit = r.MemberLimit, Members = r.Members.ToList(), MemberCount = r.Members.Count > 0 ? r.Members.Count : r.MemberCount,
        MemberNames = new Dictionary<uint, string>(r.MemberNames ?? new()),
        CreatedUtc = r.CreatedUtc, StartUtc = r.OpensUtc, ExpiresUtc = r.ExpiresUtc,
        HomeServer = r.HomeServer, HomeServerId = r.HomeServerId,
    };

    /// <summary>A copy of one of this registry's own rooms, stamped with this server as its home when federation is on.</summary>
    private CustomRoom Own(CustomRoom r)
    {
        var c = Clone(r);
        if (HomeInfo() is { } h && BlockOfRoom(r.RoomId) != 0) { c.HomeServerId = h.Id; c.HomeServer = h.Name; }
        return c;
    }

    /// <summary>Deep copy for callers outside the store (remote copies are never handed out by reference).</summary>
    public static CustomRoom Copy(CustomRoom r) => Clone(r);

    private void Persist()
    {
        if (_path == null) return;
        try
        {
            var snap = new Snapshot
            {
                NextRoomId = _nextRoomId,
                Rooms = _byCode.Values.ToList(),
                Selected = _selected.ToDictionary(kv => kv.Key, kv => kv.Value),
                RemoteRooms = _remote.Count == 0 ? null : _remote.ToList(),
            };
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snap, JsonOpts));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception e)
        {
            Log?.Invoke("ROOM-PERSIST failed: " + e.GetBaseException().Message);
        }
    }

    private sealed class Snapshot
    {
        public uint NextRoomId { get; set; } = 1;
        public List<CustomRoom>? Rooms { get; set; }
        public Dictionary<uint, uint>? Selected { get; set; }
        public List<RemoteRoomRef>? RemoteRooms { get; set; }
    }
}
