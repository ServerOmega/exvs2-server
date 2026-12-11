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
    // [2026-11-23 room federation] FedRooms = this server's store, plus forwarding to a peer for its rooms
    private readonly ServerInfinite.Federation.FedRooms _rooms;

    // A host without the FedRooms singleton (single-server registry, tests) still serves the plain local store.
    public CustomRoomController(CustomRoomStore store, IServiceProvider services) =>
        _rooms = services.GetService(typeof(ServerInfinite.Federation.FedRooms)) as ServerInfinite.Federation.FedRooms
                 ?? new ServerInfinite.Federation.FedRooms(store, null, false);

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
    public async Task<IActionResult> Create([FromBody] CreateRequest b)
    {
        if (b.OwnerPilotId == 0) return BadRequest(new { error = "ownerPilotId is required." });
        return Ok(await _rooms.CreateAsync(b.OwnerPilotId, b.OwnerName ?? "", b.ToOptions(), HttpContext.RequestAborted));
    }

    [HttpPost("join")]
    public async Task<IActionResult> Join([FromBody] CodeRequest b)
    {
        if (b.PilotId == 0 || string.IsNullOrWhiteSpace(b.Code)) return BadRequest(new { error = "code and pilotId are required." });
        return Ok(await _rooms.JoinAsync(b.Code, b.PilotId, b.Name, HttpContext.RequestAborted));
    }

    /// <summary>[2026-12-08 presence] Join body for a public room picked from a player list (no code).</summary>
    public sealed class PublicJoinRequest
    {
        public long RoomId { get; set; }
        public uint PilotId { get; set; }
        public string? Name { get; set; }
    }

    /// <summary>[2026-12-08 presence] Join a PUBLIC room by id (its home may be a federated peer). Private rooms: NotFound.</summary>
    [HttpPost("join-public")]
    public async Task<IActionResult> JoinPublic([FromBody] PublicJoinRequest b)
    {
        if (b.PilotId == 0 || b.RoomId <= 0) return BadRequest(new { error = "roomId and pilotId are required." });
        return Ok(await _rooms.JoinPublicAsync(b.RoomId, b.PilotId, b.Name, HttpContext.RequestAborted));
    }

    [HttpPost("leave")]
    public async Task<IActionResult> Leave([FromBody] CodeRequest b)
    {
        if (b.PilotId == 0 || string.IsNullOrWhiteSpace(b.Code)) return BadRequest(new { error = "code and pilotId are required." });
        return Ok(await _rooms.LeaveAsync(b.Code, b.PilotId, HttpContext.RequestAborted));
    }

    [HttpPost("close")]
    public async Task<IActionResult> Close([FromBody] CodeRequest b)
    {
        if (b.PilotId == 0 || string.IsNullOrWhiteSpace(b.Code)) return BadRequest(new { error = "code and pilotId are required." });
        return Ok(await _rooms.CloseAsync(b.Code, b.PilotId, HttpContext.RequestAborted));
    }

    [HttpPost("register")]
    public async Task<IActionResult> Register([FromBody] RegisterRequest b)
    {
        if (b.PilotId == 0 || b.RoomId == 0) return BadRequest(new { error = "pilotId and roomId are required." });
        return Ok(await _rooms.RegisterAsync(b.PilotId, b.RoomId, HttpContext.RequestAborted));
    }

    [HttpGet("pilot/{pilotId}")]
    public async Task<IActionResult> RoomsFor(uint pilotId) => Ok(await _rooms.RoomsForAsync(pilotId, HttpContext.RequestAborted));

    [HttpGet("pilot/{pilotId}/selected")]
    public async Task<IActionResult> Selected(uint pilotId)
    {
        var room = await _rooms.SelectedForAsync(pilotId, HttpContext.RequestAborted);
        return room == null ? NoContent() : Ok(room);
    }

    /// <summary>Room summary by code (POST so the code never lands in a URL / request log).</summary>
    [HttpPost("lookup")]
    public async Task<IActionResult> Lookup([FromBody] CodeRequest b)
    {
        var (room, unreachable) = await _rooms.LookupAsync(b.Code ?? "", HttpContext.RequestAborted);
        if (room != null) return Ok(room);
        // [room federation] a peer that may keep the room did not answer: 503 {status 8, error}, not "no such room"
        if (unreachable != null) return StatusCode(503, new { status = CustomRoomStatus.HomeUnreachable, error = unreachable });
        return NotFound(new { status = CustomRoomStatus.NotFound });
    }
}
