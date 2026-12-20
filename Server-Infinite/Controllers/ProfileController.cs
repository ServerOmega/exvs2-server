using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Controllers;

/// <summary>
/// [2026-11-22 profiles] GET /tag/profile/{key}: the profile a player chose to share, by the opaque profile key that
/// player rows (/players), current-room seats and federated seats carry. Under /tag, so card servers only (shared
/// secret, rate limit). Read-only; numbers, master ids and one title text, never card / pilot ids, serials or addresses.
/// Not found here = asked federation peers (briefly cached). 404 = not shared (opted out, hidden, gone or unknown).
/// [2026-12-17 friend id] A profile stored here also carries <c>pilotId</c>, the player's Friend ID (players already share it
/// to add each other), so the Client's profile viewer can show it and offer Add friend.
/// [2026-12-18 cross-server friend id] A peer's profile carries <c>pilotId</c> too when that peer sends it over federation.
/// The stored profile itself still never holds ids.
/// </summary>
[ApiController]
[Route("tag/profile")]
public class ProfileController : ControllerBase
{
    private readonly PlayerProfileStore _store;
    private readonly FederationNode? _fed;

    public ProfileController(PlayerProfileStore store, FederationNode? fed = null)
    {
        _store = store;
        _fed = fed;
    }

    private static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    [HttpGet("{key}")]
    public async Task<IActionResult> Get(string key, CancellationToken ct)
    {
        var k = PlayerProfileStore.CleanKey(key);
        if (k is null) return BadRequest(new { ok = false, error = "key must be 32 hex characters." });
        var now = Now();
        if (_store.Get(k, now) is { } local)
        {
            var pilot = _store.PilotOf(k, now);
            return pilot != 0 ? Ok(new { ok = true, home = "self", profile = local, pilotId = pilot }) : Ok(new { ok = true, home = "self", profile = local });
        }
        if (_fed is not null)
        {
            try
            {
                var (remote, remotePilot) = await _fed.FetchProfileWithPilotAsync(k, ct);
                // [2026-12-18 cross-server friend id] a peer's profile carries its owner's Friend ID when the peer sends it
                // (older peers send none: left out, as before)
                if (remote is not null)
                    return remotePilot != 0
                        ? Ok(new { ok = true, home = "peer", profile = remote, pilotId = remotePilot })
                        : Ok(new { ok = true, home = "peer", profile = remote });
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        return NotFound(new { ok = false, error = "This player isn't sharing a profile." });
    }
}
