using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Controllers;

/// <summary>
/// [2026-11-22 profiles] GET /tag/profile/{key}: the profile a player chose to share, by the opaque profile key that
/// player rows (/players), current-room seats and federated seats carry. Under /tag, so card servers only (shared
/// secret, rate limit). Read-only; numbers, master ids and one title text, never card / pilot ids, serials or addresses.
/// Not found here = asked federation peers (briefly cached). 404 = not shared (opted out, hidden, gone or unknown).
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
        if (_store.Get(k, Now()) is { } local) return Ok(new { ok = true, home = "self", profile = local });
        if (_fed is not null)
        {
            try
            {
                if (await _fed.FetchProfileAsync(k, ct) is { } remote) return Ok(new { ok = true, home = "peer", profile = remote });
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        return NotFound(new { ok = false, error = "This player isn't sharing a profile." });
    }
}
