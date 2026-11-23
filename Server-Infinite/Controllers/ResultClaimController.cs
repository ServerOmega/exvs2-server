using Microsoft.AspNetCore.Mvc;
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

    public ResultClaimController(IOptions<CardServerConfig> options, FederationNode? node = null)
    {
        _node = node;
        _cfg = options.Value.Federation.MatchLog;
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
    }

    [HttpPost("result-claim")]
    [RequestSizeLimit(MaxBodyBytes)]
    public IActionResult Post([FromBody] ResultClaimReport? r)
    {
        if (r is null || r.PilotId == 0 || r.RoomId == 0) return BadRequest(new { ok = false, error = "pilotId and roomId are required" });
        var outcome = r.Outcome is { Length: > 0 } o ? o.Trim().ToLowerInvariant() : r.Win is bool w ? (w ? FedOutcome.Win : FedOutcome.Loss) : "";
        if (!FedOutcome.Valid(outcome)) return BadRequest(new { ok = false, error = "outcome must be win, loss, draw or abandon" });
        var watch = _node?.Watch;
        if (watch is null || !_cfg.AcceptCardServerClaims) return Ok(new { ok = true, watched = false });
        if (!watch.Watches(r.RoomId)) return Ok(new { ok = true, watched = false, reason = "not a cross-server room" });
        // [2026-11-23 fed-release] a pilot who isn't in this room's match record: refused now (400, so a card server drops
        // it), instead of being accepted and turning a good match into a mismatch at the verdict
        if (watch.CheckClaim(r.RoomId, $"{watch.SelfId}/{r.PilotId}") is { } refused)
        {
            System.Threading.Interlocked.Increment(ref watch.ClaimsRejected);
            return BadRequest(new { ok = false, error = refused, message = "This player is not in that match." });
        }
        // the row's card server: the caller's registered server id, else the wire prefix of the pilot id
        var key = (HttpContext?.Items[ServerInfinite.Matchmaking.TagCaller.ItemKey] as ServerInfinite.Matchmaking.TagCaller)?.Key;
        var server = key is { ServerId: > 0 } ? (uint)key.ServerId : r.PilotId / ServerInfinite.Matchmaking.PilotId.Block;
        var row = r.LbKey is { Length: > 0 } ? ServerInfinite.Matchmaking.LeaderboardRowRef.Clean(server, r.LbKey, r.Board) : null;
        var queued = watch.OnLocalResult(r.PilotId, r.RoomId, outcome, r.ResultHash, "card-server", row, r.Seen?.Take(8));
        return Ok(new { ok = true, watched = queued, gated = watch.Gating });
    }
}
