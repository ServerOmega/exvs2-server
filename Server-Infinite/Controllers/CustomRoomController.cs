using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Controllers;

/// <summary>
/// [exvs2-lobbies 2026-11-17] Shared Custom Match room registry (lives with the matchmaker, next to /tag invites).
/// Card servers call it for the LM's LoadRoom / RegisterRoom and for the card web UI's Rooms page (stand-in for
/// vsmobile). Under /tag, so SecurityGuardMiddleware requires X-Tag-Secret (LAN-only when no secret is set) and rate
/// limits per IP. Room codes are logged masked. No card secrets are accepted.
/// Logical outcomes come back as 200 with {status, room, error}; only missing ids are 400.
/// </summary>
[ApiController]
[Route("tag/rooms")]
public class CustomRoomController : ControllerBase
{
    private readonly CustomRoomStore _store;

    public CustomRoomController(CustomRoomStore store) => _store = store;

    /// <summary>Create body: owner + every <see cref="CustomRoomOptions"/> field (camelCase JSON).</summary>
    public sealed class CreateRequest
    {
        public uint OwnerPilotId { get; set; }
        public string OwnerName { get; set; } = "";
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
        public DateTime? StartUtc { get; set; }
        public DateTime? EndUtc { get; set; }

        public static CreateRequest From(uint ownerPilotId, string ownerName, CustomRoomOptions o) => new()
        {
            OwnerPilotId = ownerPilotId, OwnerName = ownerName ?? "", Name = o.Name ?? "", TagType = o.TagType,
            MatchingType = o.MatchingType, RuleType = o.RuleType, WorldId = o.WorldId, MemberLimit = o.MemberLimit,
            FesRuleType = o.FesRuleType, Comment = o.Comment, ClassIdMin = o.ClassIdMin, ClassIdMax = o.ClassIdMax,
            GradeIdMin = o.GradeIdMin, GradeIdMax = o.GradeIdMax, WinRateUpper = o.WinRateUpper,
            WinRateLower = o.WinRateLower, Timer = o.Timer, RevengeFlag = o.RevengeFlag,
            RandomStageOnly = o.RandomStageOnly, StartUtc = o.StartUtc, EndUtc = o.EndUtc,
        };

        public CustomRoomOptions ToOptions() => new()
        {
            Name = Name ?? "", TagType = TagType, MatchingType = MatchingType, RuleType = RuleType, WorldId = WorldId,
            MemberLimit = MemberLimit, FesRuleType = FesRuleType, Comment = Comment, ClassIdMin = ClassIdMin,
            ClassIdMax = ClassIdMax, GradeIdMin = GradeIdMin, GradeIdMax = GradeIdMax, WinRateUpper = WinRateUpper,
            WinRateLower = WinRateLower, Timer = Timer, RevengeFlag = RevengeFlag, RandomStageOnly = RandomStageOnly,
            StartUtc = StartUtc, EndUtc = EndUtc,
        };
    }

    public sealed class CodeRequest
    {
        public string Code { get; set; } = "";
        public uint PilotId { get; set; }
        public string? Name { get; set; }
    }

    public sealed class RegisterRequest
    {
        public uint PilotId { get; set; }
        public uint RoomId { get; set; }
    }

    [HttpPost("")]
    public IActionResult Create([FromBody] CreateRequest b)
    {
        if (b.OwnerPilotId == 0) return BadRequest(new { error = "ownerPilotId is required." });
        return Ok(_store.Create(b.OwnerPilotId, b.OwnerName ?? "", b.ToOptions()));
    }

    [HttpPost("join")]
    public IActionResult Join([FromBody] CodeRequest b)
    {
        if (b.PilotId == 0 || string.IsNullOrWhiteSpace(b.Code)) return BadRequest(new { error = "code and pilotId are required." });
        return Ok(_store.Join(b.Code, b.PilotId, b.Name));
    }

    [HttpPost("leave")]
    public IActionResult Leave([FromBody] CodeRequest b)
    {
        if (b.PilotId == 0 || string.IsNullOrWhiteSpace(b.Code)) return BadRequest(new { error = "code and pilotId are required." });
        return Ok(_store.Leave(b.Code, b.PilotId));
    }

    [HttpPost("close")]
    public IActionResult Close([FromBody] CodeRequest b)
    {
        if (b.PilotId == 0 || string.IsNullOrWhiteSpace(b.Code)) return BadRequest(new { error = "code and pilotId are required." });
        return Ok(_store.Close(b.Code, b.PilotId));
    }

    [HttpPost("register")]
    public IActionResult Register([FromBody] RegisterRequest b)
    {
        if (b.PilotId == 0 || b.RoomId == 0) return BadRequest(new { error = "pilotId and roomId are required." });
        return Ok(_store.Register(b.PilotId, b.RoomId));
    }

    [HttpGet("pilot/{pilotId}")]
    public IActionResult RoomsFor(uint pilotId) => Ok(_store.RoomsFor(pilotId));

    [HttpGet("pilot/{pilotId}/selected")]
    public IActionResult Selected(uint pilotId)
    {
        var room = _store.SelectedFor(pilotId);
        return room == null ? NoContent() : Ok(room);
    }

    /// <summary>Room summary by code (POST so the code never lands in a URL / request log).</summary>
    [HttpPost("lookup")]
    public IActionResult Lookup([FromBody] CodeRequest b)
    {
        var room = CustomRoomStore.Summary(_store.Get(b.Code ?? ""));
        return room == null ? NotFound(new { status = CustomRoomStatus.NotFound }) : Ok(room);
    }
}
