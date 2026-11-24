using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ServerInfinite.Federation;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Controllers;

/// <summary>
/// [exvs2-lobbies 2026-11-23 federation trust T0] A card server on this matchmaker reports who won a cross-server room
/// for one of its pilots, after it saved the result (POST /tag/result-claim; same /tag secret / per-card-server key
/// rules, and a restricted key may only claim its own pilots). Watch only (docs/FEDERATION-MATCHLOG.md): the claim
/// goes into the signed match log and the host's agree / mismatch / missing count. It changes no card, stat,
/// leaderboard or room. Rooms that are not cross-server are ignored. Off (accepted and ignored) unless
/// Federation.MatchLog is on.
/// [2026-11-23 confirmed leaderboard] With Leaderboard.RequireAllCabsConfirm the claims decide what the boards show (a
/// match is published once every human cab claimed the same result), and with RequireAllCabsConfirmLocal rooms this
/// matchmaker made are watched too. Optional extras: <c>lbKey</c> + <c>board</c> (the card's opaque leaderboard key, so a
/// confirmed match moves the right row; kept on this matchmaker only), <c>seen</c> (pilot ids of the other humans the
/// game reported). Outcome <c>abandon</c> = the game saved no win or loss for this card (it dropped). Retries are
/// idempotent (same pilot + room = one claim).
/// </summary>
[ApiController]
[Route("tag")]
public class ResultClaimController : ControllerBase
{
    public const int MaxBodyBytes = 2048;
    private readonly FederationNode? _node;
    private readonly FedMatchLogConfigurations _cfg;
    private readonly ILogger _log;

    public ResultClaimController(IOptions<CardServerConfig> options, FederationNode? node = null, ILogger<ResultClaimController>? log = null)
    {
        _node = node;
        _cfg = options.Value.Federation.MatchLog;
        _log = log ?? NullLogger<ResultClaimController>.Instance;
    }

    public sealed class ResultClaimReport
    {
        /// <summary>The card's wire pilot id (am_id).</summary>
        public uint PilotId { get; set; }
        /// <summary>room_id of the saved online result.</summary>
        public uint RoomId { get; set; }
        /// <summary>win / loss / draw / abandon. Or leave empty and send <see cref="Win"/>.</summary>
        public string? Outcome { get; set; }
        public bool? Win { get; set; }
        /// <summary>Optional: a hash of the saved result fields (no ids or names), e.g. "sha256:…".</summary>
        public string? ResultHash { get; set; }
        /// <summary>[confirmed leaderboard] Optional: the card's opaque leaderboard key (as in its snapshot) and board.</summary>
        public string? LbKey { get; set; }
        public string? Board { get; set; }
        /// <summary>[confirmed leaderboard] Optional: wire pilot ids of the other human players the game reported.</summary>
        public List<uint>? Seen { get; set; }
        /// <summary>[partner verdict] Optional in-game human partner's wire pilot id. 0 = CPU / none, null = old Client.</summary>
        public uint? Partner { get; set; }
    }

    [HttpPost("result-claim")]
    [RequestSizeLimit(MaxBodyBytes)]
    public IActionResult Post([FromBody] ResultClaimReport? r)
    {
        if (r is null || r.PilotId == 0 || r.RoomId == 0) return ClaimBadRequest("missing_fields", "pilotId and roomId are required", r?.PilotId, r?.RoomId);
        var outcome = r.Outcome is { Length: > 0 } o ? o.Trim().ToLowerInvariant() : r.Win is bool w ? (w ? FedOutcome.Win : FedOutcome.Loss) : "";
        if (!FedOutcome.Valid(outcome)) return ClaimBadRequest("bad_outcome", "outcome must be win, loss, draw or abandon", r.PilotId, r.RoomId);
        var watch = _node?.Watch;
        if (watch is null || !_cfg.AcceptCardServerClaims) return Ok(new { ok = true, watched = false });
        if (!watch.Watches(r.RoomId)) return Ok(new { ok = true, watched = false, reason = "not a cross-server room" });
        // [2026-11-23 fed-release] a pilot who isn't in this room's match record: refused now (400) instead of being
        // accepted and turning a good match into a mismatch at the verdict. [result-fixes] a remapped tag-team seat
        // (same wire pilot, team-home prefix) is accepted in CheckClaim; log every remaining 400 so the Client can retry.
        if (watch.CheckClaim(r.RoomId, $"{watch.SelfId}/{r.PilotId}") is { } refused)
        {
            System.Threading.Interlocked.Increment(ref watch.ClaimsRejected);
            return ClaimBadRequest(refused, "This player is not in that match.", r.PilotId, r.RoomId, $"{watch.SelfId}/{r.PilotId}");
        }
        // the row's card server: the caller's registered server id, else the wire prefix of the pilot id
        var key = (HttpContext?.Items[ServerInfinite.Matchmaking.TagCaller.ItemKey] as ServerInfinite.Matchmaking.TagCaller)?.Key;
        var server = key is { ServerId: > 0 } ? (uint)key.ServerId : r.PilotId / ServerInfinite.Matchmaking.PilotId.Block;
        var row = r.LbKey is { Length: > 0 } ? ServerInfinite.Matchmaking.LeaderboardRowRef.Clean(server, r.LbKey, r.Board) : null;
        var queued = watch.OnLocalResult(r.PilotId, r.RoomId, outcome, r.ResultHash, "card-server", row, r.Seen?.Take(8), r.Partner);
        return Ok(new { ok = true, watched = queued, gated = watch.Gating });
    }

    private BadRequestObjectResult ClaimBadRequest(string error, string message, uint? pilotId = null, uint? roomId = null, string? gid = null)
    {
        // [2026-11-23 result-fixes] 400s used to vanish on the Client; log the body so a remapped or stray claim is visible
        _log.LogWarning("result-claim 400 {Error}: {Message} (pilot={Pilot} room={Room} gid={Gid})",
            error, message, pilotId, roomId, gid);
        return BadRequest(new { ok = false, error, message });
    }
}
