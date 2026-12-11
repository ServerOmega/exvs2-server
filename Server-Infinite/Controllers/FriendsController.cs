using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.Common.Friends;

namespace ServerInfinite.Controllers;

/// <summary>
/// [exvs2-lobbies 2026-11-15] Shared friend / block API on the matchmaker. Lives under /tag so it inherits the /tag
/// shared secret (X-Tag-Secret), the /tag rate limit and the PublicMatchmaker allowlist without new rules.
/// Card servers call it (RegisterOption forwarding, the Friends page, LoadCard NG list); cabinets never do.
/// Ids are wire pilot ids. Lists are searched, sorted and paged here so big lists never travel whole.
/// </summary>
[ApiController]
[Route("tag/friends")]
public class FriendsController : ControllerBase
{
    private readonly FriendStore _store;
    private readonly FriendsConfigurations _cfg;
    private readonly SharedFriendAuthority? _authority;

    public FriendsController(FriendStore store, IOptions<CardServerConfig> options)
        : this(store, options, null)
    {
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public FriendsController(FriendStore store, IOptions<CardServerConfig> options, SharedFriendAuthority? authority)
    {
        _store = store;
        _cfg = options.Value.Friends;
        _authority = authority;
    }

    [HttpGet("capabilities")]
    public IActionResult Capabilities()
    {
        if (!_cfg.Enabled) return NotFound();
        var shared = _cfg.Shared.Mode != "off";
        return Ok(new { sharedAuthority = shared, autoCreateTagTeam = !shared && _cfg.AutoCreateTagTeam,
            deleteTagTeams = !shared, cardProofRequired = shared });
    }

    public sealed class RequestBody
    {
        public uint FromPilotId { get; set; }
        public string FromName { get; set; } = "";
        public uint ToPilotId { get; set; }
        public string Source { get; set; } = "game";
    }

    public sealed class BulkBody
    {
        public uint PilotId { get; set; }
        public string Name { get; set; } = "";
        public uint[] Others { get; set; } = Array.Empty<uint>();
        public bool DeleteTagTeams { get; set; }
        public string Source { get; set; } = "web";
    }

    [HttpPost("request")]
    public IActionResult SendRequest([FromBody] RequestBody body)
    {
        if (!_cfg.Enabled) return NotFound();
        if (body.FromPilotId == 0 || body.ToPilotId == 0) return BadRequest(new { error = "fromPilotId and toPilotId are required." });
        if ((body.FromName?.Length ?? 0) > 2 * TagInviteStore.MaxNameLength) return BadRequest(new { error = "name is too long." });
        return Run(body.FromPilotId, s => s.Request(body.FromPilotId, body.FromName, body.ToPilotId, Src(body.Source)));
    }

    [HttpPost("accept")]
    public IActionResult Accept([FromBody] BulkBody b) => Bulk(b, (s, o) => s.Accept(b.PilotId, b.Name, o));

    [HttpPost("decline")]
    public IActionResult Decline([FromBody] BulkBody b) => Bulk(b, (s, o) => s.Decline(b.PilotId, o));

    [HttpPost("remove")]
    public IActionResult Remove([FromBody] BulkBody b) => Bulk(b, (s, o) => s.Remove(b.PilotId, o, b.DeleteTagTeams));

    [HttpPost("block")]
    public IActionResult Block([FromBody] BulkBody b) => Bulk(b, (s, o) => s.Block(b.PilotId, o, Src(b.Source), b.DeleteTagTeams));

    [HttpPost("unblock")]
    public IActionResult Unblock([FromBody] BulkBody b) => Bulk(b, (s, o) => s.Unblock(b.PilotId, o));

    public sealed class PlayedRequest
    {
        public uint PilotId { get; set; }
        public uint[] Others { get; set; } = Array.Empty<uint>();
    }

    /// <summary>
    /// A card server saved a versus result (SaveVsmOnResult / SaveVsmResult) for <c>pilotId</c>; <c>others</c> are the
    /// partner and foes from that result (humans only). Stamps last played on their friendships.
    /// </summary>
    [HttpPost("played")]
    public IActionResult Played([FromBody] PlayedRequest body)
    {
        if (!_cfg.Enabled) return NotFound();
        if (body.PilotId == 0) return BadRequest(new { error = "pilotId is required." });
        if ((body.Others?.Length ?? 0) > FriendStore.MaxPlayedOthers) return BadRequest(new { error = $"at most {FriendStore.MaxPlayedOthers} ids per result." });
        return Run(body.PilotId, s => new { ok = true, updated = s.RecordPlayed(body.PilotId, body.Others) });
    }

    /// <summary>
    /// GET /tag/friends/{pilotId}?tab=friends|incoming|outgoing|requests|blocked&amp;q=&amp;sort=name|added|lastPlayed&amp;dir=asc|desc&amp;page=1&amp;pageSize=25
    /// Items may include <c>profileKey</c> when that player is sharing a profile (same rule as GET /tag/profile/{key}).
    /// Older Clients ignore the field.
    /// </summary>
    [HttpGet("{pilotId}")]
    public IActionResult List(uint pilotId, [FromQuery] string? tab, [FromQuery] string? q, [FromQuery] string? sort,
        [FromQuery] string? dir, [FromQuery] int page = 1, [FromQuery] int pageSize = 25)
    {
        if (!_cfg.Enabled) return NotFound();
        if (pilotId == 0) return BadRequest(new { error = "pilotId is required." });
        return Run(pilotId, s => s.List(pilotId, new FriendQuery { Tab = tab ?? "", Q = q, Sort = sort ?? "", Dir = dir, Page = page, PageSize = pageSize }));
    }

    /// <summary>Block list ids, newest first (LoadCard NG list).</summary>
    [HttpGet("{pilotId}/blocked")]
    public IActionResult Blocked(uint pilotId, [FromQuery] int max = 100)
    {
        if (!_cfg.Enabled) return NotFound();
        return Run(pilotId, s => s.BlockedIds(pilotId, Math.Clamp(max, 0, 1000)));
    }

    private IActionResult Bulk(BulkBody b, Func<FriendStore, uint, FriendOutcome> f)
    {
        if (!_cfg.Enabled) return NotFound();
        if (b.PilotId == 0) return BadRequest(new { error = "pilotId is required." });
        if ((b.Others?.Length ?? 0) > FriendLimits.MaxBulk) return BadRequest(new { error = $"at most {FriendLimits.MaxBulk} ids per call." });
        if ((b.Name?.Length ?? 0) > 2 * TagInviteStore.MaxNameLength) return BadRequest(new { error = "name is too long." });
        return Run(b.PilotId, s => new { ok = true, results = FriendLimits.CleanIds(b.Others).Select(o => f(s, o)).ToList() });
    }

    private IActionResult Run(uint pilot, Func<FriendStore, object> action)
    {
        if (_cfg.Shared.Mode == "off") return Ok(action(_store));
        if (_cfg.Shared.Mode != "authority" || _authority is null)
            return StatusCode(503, new { ok = false, error = "friends-authority-required", message = "Shared friends routing is unavailable; no local action was performed." });
        if (HttpContext.Items[PilotProof.VerifiedItem] is not Dictionary<uint, string> proofs || !proofs.TryGetValue(pilot, out var card))
            return StatusCode(403, new { ok = false, error = "friends-proof-required", message = "A verified card proof is required." });
        try
        {
            var proof = Request.Headers[PilotProof.Header].ToString();
            var enrollment = HttpContext.Items[FriendEnrollment.GrantItem] as FriendEnrollmentGrant;
            return Ok(HttpMethods.IsGet(Request.Method)
                ? _authority.Read(pilot, card, proof, action, enrollment)
                : _authority.Execute(pilot, card, proof, action, enrollment));
        }
        catch (SharedFriendsException ex)
        {
            return StatusCode(ex.Status, new { ok = false, error = ex.Error, message = ex.Message });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            HttpContext.RequestServices.GetService<ILogger<FriendsController>>()?
                .LogError("Shared friends durable commit failed ({Failure}); no in-memory action was committed.", ex.GetType().Name);
            return StatusCode(503, new { ok = false, error = "friends-storage-unavailable", message = "The friends authority could not commit its state; no action was committed." });
        }
    }

    private static string Src(string? s) => s == "web" ? "web" : "game";
}
