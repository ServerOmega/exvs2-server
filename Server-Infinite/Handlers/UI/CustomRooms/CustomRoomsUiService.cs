using System.Globalization;
using Microsoft.Extensions.Options;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Handlers.UI.CustomRooms;

/// <summary>
/// [exvs2-lobbies 2026-11-17] Rooms page backend (stand-in for vsmobile's Custom Match room maker). Checks the card
/// (access code + chip id in the POST body), maps it to its wire pilot id and calls the room registry (in process or
/// the matchmaker's /tag/rooms). Times are "HH:mm" in the room time zone (CustomRooms.TimeZone, day reset
/// CustomRooms.DayResetHour). Room codes are masked in logs.
/// </summary>
public class CustomRoomsUiService
{
    private readonly ServerDbContext _context;
    private readonly ICustomRoomClient _rooms;
    private readonly CustomRoomStore _clock; // zone / day-reset math only (same config as the registry)
    private readonly CustomRoomConfigurations _cfg;
    private readonly ILogger<CustomRoomsUiService> _log;

    public CustomRoomsUiService(ServerDbContext context, ICustomRoomClient rooms, CustomRoomStore clock,
        IOptions<CardServerConfig> options, ILogger<CustomRoomsUiService> log)
    {
        _context = context;
        _rooms = rooms;
        _clock = clock;
        _cfg = options.Value.CustomRooms;
        _log = log;
    }

    public bool Enabled => _cfg.Enabled && _cfg.WebUi;

    private CardProfile? Card(BasicCardRequest r) =>
        string.IsNullOrEmpty(r.AccessCode) || string.IsNullOrEmpty(r.ChipId)
            ? null
            : _context.CardProfiles.FirstOrDefault(x => x.AccessCode == r.AccessCode && x.ChipId == r.ChipId);

    private DateTime Now => _clock.UtcNow();

    private string LocalHm(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), _clock.Zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>"HH:mm" in the room zone → UTC inside the current room day (a time before the day start is the next
    /// calendar day, so 01:00 works with a 05:00 reset). Empty → null. "24:00" / the reset time as an end → day end.</summary>
    public DateTime? ParseHm(string? hm, bool isEnd)
    {
        if (string.IsNullOrWhiteSpace(hm)) return null;
        if (!TryParseClock(hm, out var h, out var m)) throw new FormatException("Times must be HH:mm.");
        var dayEndUtc = _clock.EndOfDayUtc(Now);
        var dayEndLocal = TimeZoneInfo.ConvertTimeFromUtc(dayEndUtc, _clock.Zone);
        var dayStartLocal = dayEndLocal.AddDays(-1);
        var t = dayStartLocal.Date.AddHours(h).AddMinutes(m);
        if (t < dayStartLocal) t = t.AddDays(1);
        if (isEnd && t == dayStartLocal) t = dayEndLocal;
        if (t > dayEndLocal) t = dayEndLocal;
        try { return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(t, DateTimeKind.Unspecified), _clock.Zone); }
        catch (ArgumentException) { return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(t.AddHours(1), DateTimeKind.Unspecified), _clock.Zone); }
    }

    /// <summary>Clock time from a time box: "H:mm", "HH:mm", "HH:mm:ss" (seconds ignored), "h:mm AM/PM",
    /// "h:mm:ss PM" (invariant AM/PM, with or without a space) and "24:00". Returns hour 0-24 (24 only with :00).</summary>
    public static bool TryParseClock(string? text, out int hour, out int minute)
    {
        hour = minute = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim().ToUpperInvariant().Replace('\u00A0', ' ').Replace('\u202F', ' ');
        int? half = null; // 0 = AM, 12 = PM
        if (t.EndsWith("AM") || t.EndsWith("PM"))
        {
            half = t.EndsWith("PM") ? 12 : 0;
            t = t[..^2].TrimEnd(' ', '.');
        }
        else if (t.EndsWith("A.M.") || t.EndsWith("P.M."))
        {
            half = t.EndsWith("P.M.") ? 12 : 0;
            t = t[..^4].TrimEnd();
        }
        var parts = t.Split(':');
        if (parts.Length is < 2 or > 3) return false;
        foreach (var part in parts)
            if (part.Length is < 1 or > 2 || !part.All(char.IsAsciiDigit)) return false;
        if (parts[1].Length != 2 || (parts.Length == 3 && parts[2].Length != 2)) return false;
        var h = int.Parse(parts[0], CultureInfo.InvariantCulture);
        var m = int.Parse(parts[1], CultureInfo.InvariantCulture);
        var sec = parts.Length == 3 ? int.Parse(parts[2], CultureInfo.InvariantCulture) : 0;
        if (m > 59 || sec > 59) return false;
        if (half is int hf)
        {
            if (h is < 1 or > 12) return false;
            h = h % 12 + hf;
        }
        else if (h > 24 || (h == 24 && (m != 0 || sec != 0))) return false;
        hour = h; minute = m;
        return true;
    }

    private (uint solo, uint team) Classes(CardProfile card)
    {
        var solo = _context.SoloClassMatchRecordDbSet.Where(x => x.CardId == card.Id).Select(x => x.ClassId).FirstOrDefault();
        var team = _context.TeamClassMatchRecordDbSet.Where(x => x.CardId == card.Id).Select(x => x.ClassId).FirstOrDefault();
        return (solo, team);
    }

    /// <summary>Class the room range is checked against: solo class (solo rooms), team class (team rooms), the higher
    /// of the two (mix). 0 (no class record yet) counts as Pilot (1).</summary>
    public static uint ClassFor(uint matchingType, uint solo, uint team)
    {
        solo = Math.Max(1, solo); team = Math.Max(1, team);
        return matchingType switch { 1 => solo, 2 => team, _ => Math.Max(solo, team) };
    }

    private RoomItem Item(CustomRoom r, uint self, uint selectedRoomId)
    {
        var now = Now;
        return new RoomItem
        {
            RoomId = r.RoomId, Code = r.Code, Name = r.Name, OwnerName = r.OwnerName, OwnerPilotId = r.OwnerPilotId,
            IsOwner = r.OwnerPilotId == self, TagType = r.TagType, MatchingType = r.MatchingType,
            MemberCount = Math.Max(r.Members.Count, r.MemberCount), MemberLimit = r.MemberLimit,
            Start = LocalHm(r.OpensUtc), End = LocalHm(r.ExpiresUtc), OpenNow = r.IsOpenAt(now),
            Selected = selectedRoomId != 0 && selectedRoomId == r.RoomId,
            ClassIdMin = r.ClassIdMin, ClassIdMax = r.ClassIdMax, GradeIdMin = r.GradeIdMin, GradeIdMax = r.GradeIdMax,
            WinRateUpper = r.WinRateUpper, WinRateLower = r.WinRateLower, RuleType = r.RuleType,
            FesRuleType = r.FesRuleType, Comment = r.Comment, Timer = r.Timer, RevengeFlag = r.RevengeFlag,
            RandomStageOnly = r.RandomStageOnly,
            Members = r.Members.Select(id => new RoomMemberItem
            {
                PilotId = id, Name = r.MemberNames.TryGetValue(id, out var n) ? n : (id == r.OwnerPilotId ? r.OwnerName : ""),
                IsOwner = id == r.OwnerPilotId, IsYou = id == self,
            }).ToList(),
        };
    }

    private static RoomActionResponse Fail(string status, string message) => new() { Success = false, Status = status, Message = message };

    private RoomActionResponse From(CustomRoomResult res, uint self)
    {
        var resp = new RoomActionResponse { Success = res.Ok, Status = res.Status.ToString() };
        if (res.Room != null) resp.Room = Item(res.Room, self, 0);
        resp.Message = res.Status switch
        {
            CustomRoomStatus.Ok => null,
            CustomRoomStatus.NotFound => "No open room with that code.",
            CustomRoomStatus.Full => "That room is full.",
            CustomRoomStatus.NotMember => "You are not in that room.",
            CustomRoomStatus.TooManyRooms => res.Error ?? "Room limit reached (rooms you own or are in).",
            CustomRoomStatus.Invalid => res.Error ?? "Invalid room settings.",
            CustomRoomStatus.NotOwner => "Only the room owner can do that.",
            CustomRoomStatus.NotAllowed => res.Error ?? "Your class is outside this room's class range.",
            _ => res.Error ?? res.Status.ToString(),
        };
        return resp;
    }

    public async Task<RoomsListResponse> List(RoomsListRequest r, CancellationToken ct)
    {
        var card = Card(r);
        if (card is null) return new RoomsListResponse { Success = false, Message = "Card Profile is invalid" };
        var self = PilotId.Wire(card.Id);
        var (solo, team) = Classes(card);
        var now = Now;
        var resp = new RoomsListResponse
        {
            YourPilotId = self, YourName = card.UserName ?? "", TimeZone = _clock.Zone.Id,
            Now = LocalHm(now), DayEnd = LocalHm(_clock.EndOfDayUtc(now)),
            MaxRoomsPerOwner = Math.Max(1, _cfg.MaxRoomsPerOwner), MaxMembers = _cfg.MaxMembers,
            DefaultClassIdMin = _clock.DefaultClassIdMin, DefaultClassIdMax = _clock.DefaultClassIdMax,
            YourSoloClass = solo, YourTeamClass = team,
        };
        try
        {
            var rooms = await _rooms.RoomsForAsync(self, ct);
            var sel = await _rooms.SelectedForAsync(self, ct);
            resp.Rooms = rooms.OrderByDescending(x => x.OwnerPilotId == self).ThenBy(x => x.OpensUtc)
                .Select(x => Item(x, self, sel?.RoomId ?? 0)).ToList();
            resp.Success = true;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Rooms: list failed: {Error}", ex.Message);
            resp.Success = false;
            resp.Message = "Room server is unreachable.";
        }
        return resp;
    }

    public async Task<RoomActionResponse> Create(RoomCreateRequest r, CancellationToken ct)
    {
        var card = Card(r);
        if (card is null) return Fail("Invalid", "Card Profile is invalid");
        var self = PilotId.Wire(card.Id);
        DateTime? start, end;
        try { start = ParseHm(r.Start, false); end = ParseHm(r.End, true); }
        catch (FormatException ex) { return Fail("Invalid", ex.Message); }
        var opts = new CustomRoomOptions
        {
            Name = r.Name ?? "", TagType = r.TagType, MatchingType = r.MatchingType, RuleType = r.RuleType,
            MemberLimit = r.MemberLimit, FesRuleType = r.FesRuleType, Comment = r.Comment,
            ClassIdMin = r.ClassIdMin, ClassIdMax = r.ClassIdMax, GradeIdMin = r.GradeIdMin, GradeIdMax = r.GradeIdMax,
            WinRateUpper = r.WinRateUpper, WinRateLower = r.WinRateLower, Timer = r.Timer,
            RevengeFlag = r.RevengeFlag, RandomStageOnly = r.RandomStageOnly, StartUtc = start, EndUtc = end,
        };
        // web UI only offers private / public rooms (event rooms use a cabinet-side world and are config-only)
        if (opts.TagType != 2 && opts.TagType != 4) return Fail("Invalid", "Room kind must be private or public.");
        try
        {
            var res = await _rooms.CreateAsync(self, card.UserName ?? "", opts, ct);
            if (res.Ok) _log.LogInformation("Rooms: pilot {Pilot} created room {Code}", self, CustomRoomStore.MaskCode(res.Room?.Code));
            var resp = From(res, self);
            if (res.Ok && res.Room != null) resp.Selected = await AutoSelect(self, res.Room, ct);
            return resp;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Rooms: create failed: {Error}", ex.Message);
            return Fail("Error", "Room server is unreachable.");
        }
    }

    public async Task<RoomActionResponse> Join(RoomCodeRequest r, CancellationToken ct)
    {
        var card = Card(r);
        if (card is null) return Fail("Invalid", "Card Profile is invalid");
        var self = PilotId.Wire(card.Id);
        var code = CustomRoomStore.Normalize(r.Code);
        if (code.Length != CustomRoomStore.CodeLength) return Fail("NotFound", "Room codes are 6 letters / digits.");
        try
        {
            var room = await _rooms.GetAsync(code, ct);
            if (room == null) return Fail("NotFound", "No open room with that code.");
            if (_cfg.EnforceClassRange && room.OwnerPilotId != self)
            {
                var (solo, team) = Classes(card);
                var cls = ClassFor(room.MatchingType, solo, team);
                if (cls < room.ClassIdMin || cls > room.ClassIdMax)
                    return Fail("NotAllowed", "Your class is outside this room's class range.");
            }
            var res = await _rooms.JoinAsync(code, self, card.UserName ?? "", ct);
            _log.LogInformation("Rooms: pilot {Pilot} join {Code}: {Status}", self, CustomRoomStore.MaskCode(code), res.Status);
            var resp = From(res, self);
            if (res.Ok && res.Room != null) resp.Selected = await AutoSelect(self, res.Room, ct);
            return resp;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Rooms: join failed: {Error}", ex.Message);
            return Fail("Error", "Room server is unreachable.");
        }
    }

    /// <summary>Web create / join also picks the room for the cab (same as the LM's RegisterRoom), so the next
    /// PreLoadCard carries matching_tag without an LM visit. Uses the registry's existing /register call, so the
    /// matchmaker needs no update. A later LM RegisterRoom (or "Use this room") overrides it.</summary>
    private async Task<bool> AutoSelect(uint self, CustomRoom room, CancellationToken ct)
    {
        if (!_cfg.WebSelectsRoom) return false;
        try
        {
            var reg = await _rooms.RegisterAsync(self, room.RoomId, ct);
            if (reg.Ok) _log.LogInformation("Rooms: pilot {Pilot} selected room {Room} (web)", self, room.RoomId);
            else _log.LogWarning("Rooms: pilot {Pilot} auto-select room {Room} failed: {Status}", self, room.RoomId, reg.Status);
            return reg.Ok;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Rooms: auto-select failed: {Error}", ex.Message);
            return false;
        }
    }

    /// <summary>"Use this room": pick one of the card's rooms for the cab (like RegisterRoom on the LM).</summary>
    public async Task<RoomActionResponse> Select(RoomCodeRequest r, CancellationToken ct)
    {
        var card = Card(r);
        if (card is null) return Fail("Invalid", "Card Profile is invalid");
        var self = PilotId.Wire(card.Id);
        var code = CustomRoomStore.Normalize(r.Code);
        if (code.Length == 0) return Fail("NotFound", "Room code is required.");
        try
        {
            var room = (await _rooms.RoomsForAsync(self, ct)).FirstOrDefault(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase));
            if (room == null) return Fail("NotMember", "You are not in that room.");
            var res = await _rooms.RegisterAsync(self, room.RoomId, ct);
            _log.LogInformation("Rooms: pilot {Pilot} select room {Room}: {Status}", self, room.RoomId, res.Status);
            var resp = From(res, self);
            resp.Selected = res.Ok;
            return resp;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Rooms: select failed: {Error}", ex.Message);
            return Fail("Error", "Room server is unreachable.");
        }
    }

    public async Task<RoomActionResponse> Leave(RoomCodeRequest r, CancellationToken ct) =>
        await Simple(r, "leave", (code, self) => _rooms.LeaveAsync(code, self, ct));

    public async Task<RoomActionResponse> Close(RoomCodeRequest r, CancellationToken ct) =>
        await Simple(r, "close", (code, self) => _rooms.CloseAsync(code, self, ct));

    private async Task<RoomActionResponse> Simple(RoomCodeRequest r, string what, Func<string, uint, Task<CustomRoomResult>> call)
    {
        var card = Card(r);
        if (card is null) return Fail("Invalid", "Card Profile is invalid");
        var self = PilotId.Wire(card.Id);
        var code = CustomRoomStore.Normalize(r.Code);
        if (code.Length == 0) return Fail("NotFound", "Room code is required.");
        try
        {
            var res = await call(code, self);
            _log.LogInformation("Rooms: pilot {Pilot} {What} {Code}: {Status}", self, what, CustomRoomStore.MaskCode(code), res.Status);
            return From(res, self);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Rooms: {What} failed: {Error}", what, ex.Message);
            return Fail("Error", "Room server is unreachable.");
        }
    }
}
