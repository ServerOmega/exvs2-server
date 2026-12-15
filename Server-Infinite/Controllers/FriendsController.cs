using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.Common.Friends;
using ServerInfinite.Common.Friends.Federated;
using System.Text.Json.Nodes;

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
        if (FedLayer() is { } fed) return Ok(fed.Capabilities(!shared && _cfg.AutoCreateTagTeam));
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
    public async Task<IActionResult> SendRequest([FromBody] RequestBody body)
    {
        if (!_cfg.Enabled) return NotFound();
        if (body.FromPilotId == 0 || body.ToPilotId == 0) return BadRequest(new { error = "fromPilotId and toPilotId are required." });
        if ((body.FromName?.Length ?? 0) > 2 * TagInviteStore.MaxNameLength) return BadRequest(new { error = "name is too long." });
        return await Fed("request", body.FromPilotId, null,
            () => Run(body.FromPilotId, s => s.Request(body.FromPilotId, body.FromName, body.ToPilotId, Src(body.Source))));
    }

    [HttpPost("accept")]
    public Task<IActionResult> Accept([FromBody] BulkBody b) => Bulk("accept", b, (s, o) => s.Accept(b.PilotId, b.Name, o));

    [HttpPost("decline")]
    public Task<IActionResult> Decline([FromBody] BulkBody b) => Bulk("decline", b, (s, o) => s.Decline(b.PilotId, o));

    [HttpPost("remove")]
    public Task<IActionResult> Remove([FromBody] BulkBody b) => Bulk("remove", b, (s, o) => s.Remove(b.PilotId, o, b.DeleteTagTeams));

    [HttpPost("block")]
    public Task<IActionResult> Block([FromBody] BulkBody b) => Bulk("block", b, (s, o) => s.Block(b.PilotId, o, Src(b.Source), b.DeleteTagTeams));

    [HttpPost("unblock")]
    public Task<IActionResult> Unblock([FromBody] BulkBody b) => Bulk("unblock", b, (s, o) => s.Unblock(b.PilotId, o));

    public sealed class HomeBody
    {
        public uint PilotId { get; set; }
        public string ServerId { get; set; } = "";
    }

    /// <summary>[2026-12-14 federated friends] The player (card-signed) makes this server their friends home. The old home
    /// hands the list over; accepted friendships and blocks move with it.</summary>
    [HttpPost("home")]
    public async Task<IActionResult> SetHome([FromBody] HomeBody b)
    {
        if (!_cfg.Enabled) return NotFound();
        if (FedLayer() is not { } fed) return NotFound(new { ok = false, error = "friends-cross-server-off" });
        if (b.PilotId == 0 || !fed.Eligible(b.PilotId)) return BadRequest(new { ok = false, error = "friends-home-not-eligible" });
        var bundle = await Bundle(b.PilotId);
        if (bundle is null) return StatusCode(403, new { ok = false, error = "friends-proof-required", message = "A verified card proof is required." });
        var (status, body) = await fed.SetHomeAsync(b.PilotId, bundle.Value.Bundle, HttpContext.RequestAborted);
        return StatusCode(status, body);
    }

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
    public async Task<IActionResult> Played([FromBody] PlayedRequest body)
    {
        if (!_cfg.Enabled) return NotFound();
        if (body.PilotId == 0) return BadRequest(new { error = "pilotId is required." });
        if ((body.Others?.Length ?? 0) > FriendStore.MaxPlayedOthers) return BadRequest(new { error = $"at most {FriendStore.MaxPlayedOthers} ids per result." });
        return await Fed("played", body.PilotId, null, () => Run(body.PilotId, s => new { ok = true, updated = s.RecordPlayed(body.PilotId, body.Others) }));
    }

    /// <summary>
    /// GET /tag/friends/{pilotId}?tab=friends|incoming|outgoing|requests|blocked&amp;q=&amp;sort=name|added|lastPlayed&amp;dir=asc|desc&amp;page=1&amp;pageSize=25
    /// Items may include <c>profileKey</c> when that player is sharing a profile (same rule as GET /tag/profile/{key}).
    /// Older Clients ignore the field.
    /// </summary>
    [HttpGet("{pilotId}")]
    public async Task<IActionResult> List(uint pilotId, [FromQuery] string? tab, [FromQuery] string? q, [FromQuery] string? sort,
        [FromQuery] string? dir, [FromQuery] int page = 1, [FromQuery] int pageSize = 25)
    {
        if (!_cfg.Enabled) return NotFound();
        if (pilotId == 0) return BadRequest(new { error = "pilotId is required." });
        var args = new JsonObject { ["tab"] = tab ?? "", ["q"] = q, ["sort"] = sort ?? "", ["dir"] = dir, ["page"] = page, ["pageSize"] = pageSize };
        return await Fed("list", pilotId, args,
            () => Run(pilotId, s => s.List(pilotId, new FriendQuery { Tab = tab ?? "", Q = q, Sort = sort ?? "", Dir = dir, Page = page, PageSize = pageSize })));
    }

    /// <summary>Block list ids, newest first (LoadCard NG list).</summary>
    [HttpGet("{pilotId}/blocked")]
    public async Task<IActionResult> Blocked(uint pilotId, [FromQuery] int max = 100)
    {
        if (!_cfg.Enabled) return NotFound();
        return await Fed("blocked", pilotId, new JsonObject { ["max"] = max }, () => Run(pilotId, s => s.BlockedIds(pilotId, Math.Clamp(max, 0, 1000))));
    }

    private async Task<IActionResult> Bulk(string kind, BulkBody b, Func<FriendStore, uint, FriendOutcome> f)
    {
        if (!_cfg.Enabled) return NotFound();
        if (b.PilotId == 0) return BadRequest(new { error = "pilotId is required." });
        if ((b.Others?.Length ?? 0) > FriendLimits.MaxBulk) return BadRequest(new { error = $"at most {FriendLimits.MaxBulk} ids per call." });
        if ((b.Name?.Length ?? 0) > 2 * TagInviteStore.MaxNameLength) return BadRequest(new { error = "name is too long." });
        return await Fed(kind, b.PilotId, null,
            () => Run(b.PilotId, s => new { ok = true, results = FriendLimits.CleanIds(b.Others).Select(o => f(s, o)).ToList() }));
    }

    // ---------------------------------------------------------------- [2026-12-14] federated friends

    private FederatedFriends? FedLayer() =>
        HttpContext?.RequestServices?.GetService<FederatedFriendsHolder>()?.Value is { Enabled: true } f && _cfg.Shared.Mode == "off" ? f : null;

    /// <summary>The player's verified card proof plus the exact request it signed (null = no proof for this pilot).</summary>
    private async Task<(ProofBundle Bundle, string Card)?> Bundle(uint pilot)
    {
        if (HttpContext?.Items[PilotProof.VerifiedItem] is not Dictionary<uint, string> proofs || !proofs.TryGetValue(pilot, out var card)) return null;
        var item = ProofBundle.ItemFor(Request.Headers[PilotProof.Header].ToString(), pilot);
        if (item is null) return null;
        byte[] raw = Array.Empty<byte>();
        if (Request.Body.CanSeek)
        {
            Request.Body.Position = 0;
            using var ms = new MemoryStream();
            await Request.Body.CopyToAsync(ms, HttpContext.RequestAborted);
            raw = ms.ToArray();
            Request.Body.Position = 0;
        }
        return (ProofBundle.Of(Request.Method, Request.Path.Value ?? "", raw, item), card);
    }

    /// <summary>Eligible players with a verified card proof use their friends home (here, or forwarded to it). Everyone
    /// else (older Clients without proofs, cabinet calls, legacy and test ids) keeps the single-server path.</summary>
    private async Task<IActionResult> Fed(string kind, uint pilot, JsonObject? args, Func<IActionResult> legacy)
    {
        if (FedLayer() is not { } fed || !fed.Eligible(pilot)) return legacy();
        var b = await Bundle(pilot);
        if (b is null) return legacy();
        var (bundle, card) = b.Value;
        if (args is null)
        {
            try { args = JsonNode.Parse(bundle.Body) as JsonObject; } catch (System.Text.Json.JsonException) { args = null; }
            if (args is null) return BadRequest(new { error = "body is required." });
        }
        var ct = HttpContext.RequestAborted;
        var home = await fed.HomeForAsync(pilot, card, bundle, ct);
        if (home == fed.SelfId)
        {
            var (status, body) = await fed.ExecuteAsync(kind, pilot, args, bundle, ct);
            return StatusCode(status, body);
        }
        var (st, reply) = await fed.ProxyAsync(home, kind, pilot, args, bundle, ct);
        return StatusCode(st, reply);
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
