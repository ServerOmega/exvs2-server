using Microsoft.AspNetCore.Mvc;
using ServerInfinite.HubPass;
using ServerInfinite.Matchmaking;
using ServerInfinite.PartnerStore;

namespace ServerInfinite.Controllers;

/// <summary>
/// [2026-12-16 partner store] POST /tag/partner-store/{pilotId} (ask to play together, or ask again while waiting) and
/// DELETE /tag/partner-store/{pilotId} (stop). Same /tag secret and card proof rules as /tag/room. The body carries the
/// card's signed hub-pass request so the pair's hub passes can name the store (docs/PARTNER-STORE.md).
/// </summary>
[ApiController]
[Route("tag/partner-store")]
public class PartnerStoreController : ControllerBase
{
    public sealed record Body(
        [property: System.Text.Json.Serialization.JsonPropertyName("partner")] uint Partner,
        [property: System.Text.Json.Serialization.JsonPropertyName("cabId")] uint CabId,
        [property: System.Text.Json.Serialization.JsonPropertyName("seat")] int Seat,
        [property: System.Text.Json.Serialization.JsonPropertyName("card")] HubPassCrypto.PassRequest? Card);

    private readonly PartnerStoreService _svc;
    private readonly HubPassService _pass;
    public PartnerStoreController(PartnerStoreService svc, HubPassService pass) { _svc = svc; _pass = pass; }

    private static bool Pilot(string s, out uint id) =>
        uint.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out id) && id != 0;

    private string? VerifiedProof(uint pilotId) =>
        HttpContext?.Items[PilotProof.VerifiedItem] is Dictionary<uint, string> proofs && proofs.TryGetValue(pilotId, out var card) ? card : null;

    [HttpPost("{pilotId}")]
    [RequestSizeLimit(4096)]
    public IActionResult Ask(string pilotId, [FromBody] Body? body)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Pilot(pilotId, out var id) || body is null) return BadRequest(new { ok = false, error = "bad request" });
        if (!_svc.Enabled || !_pass.Enabled) return NotFound(new { ok = false, error = "Playing together across homes is off on this server." });
        if (VerifiedProof(id) is not { } proofPassId)
            return StatusCode(403, new { ok = false, error = "A verified card proof is required." });
        var passId = _pass.CheckCard(body.Card, out var why);
        if (passId is null) return StatusCode(why == "clock" ? 400 : 403, new { ok = false, error = why == "clock" ? "Your PC's clock is more than 2 minutes off; fix the time and try again." : "The card's signature didn't check out." });
        if (!string.Equals(passId, proofPassId, StringComparison.Ordinal))
            return StatusCode(403, new { ok = false, error = "The card in this request doesn't match the pilot's signed card proof." });
        var a = _svc.Request(id, body.Partner, body.CabId, body.Seat, passId);
        if (a.Status != 200) return StatusCode(a.Status, new { ok = false, error = a.Error });
        if (a.State == "waiting") return Ok(new { ok = true, state = a.State, retryMs = a.RetryMs });
        return Ok(new
        {
            ok = true, state = a.State, store = a.Store, lm = a.Lm, seat = a.Seat, cabId = a.CabId, roomId = a.RoomId,
            partner = new { pilotId = a.PartnerPilotId, seat = a.PartnerSeat, cabId = a.PartnerCabId },
            hub = new { host = a.HubHost, port = a.HubPort, keyPin = a.HubKeyPin },
            grant = a.Grant, expires = a.ExpiresUnix,
        });
    }

    [HttpDelete("{pilotId}")]
    public IActionResult Stop(string pilotId)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Pilot(pilotId, out var id)) return BadRequest();
        if (VerifiedProof(id) is null)
            return StatusCode(403, new { ok = false, error = "A verified card proof is required." });
        return Ok(new { ok = true, stopped = _svc.Cancel(id) });
    }
}
