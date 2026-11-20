using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Controllers;

/// <summary>
/// [exvs2-lobbies 2026-11-18] Card servers report a card that is in (POST /tag/presence). Same /tag secret as the
/// rest of /tag. The body may include a wire pilot id for joining; that id is never served on GET /players.
/// [2026-11-20] With the connection filter on, the reply also carries the pilot's link-probe session (UDP port +
/// token) and its connection status (reported / effective / probe verdict). No addresses of any kind.
/// </summary>
[ApiController]
[Route("tag")]
public class PresenceController : ControllerBase
{
    private readonly PlayerPresenceStore _store;
    private readonly ConnectionFilterService? _conn;

    public PresenceController(PlayerPresenceStore store, ConnectionFilterService? conn = null)
    {
        _store = store;
        _conn = conn;
    }

    private static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    [HttpPost("presence")]
    public IActionResult Post([FromBody] PresenceReport? report)
    {
        if (report is null || report.PilotId == 0) return BadRequest();
        var now = Now();
        _store.Upsert(report, now);
        if (_conn is null || !_conn.Options.Enabled) return Ok(new { ok = true });
        var session = _conn.BindSession(report.PilotId, report.ProbeSession, now, HttpContext?.Connection?.RemoteIpAddress);
        var o = _conn.Options.Probe;
        return Ok(new
        {
            ok = true,
            connFilter = new { enabled = true, widenAfterSeconds = _conn.Options.WidenAfterSeconds, requireVerifiedWired = _conn.Options.RequireVerifiedWired },
            probe = session is null ? null : new { port = o.Port, session, intervalMs = o.IntervalMs },
            connection = _conn.Status(report.PilotId, now),
        });
    }
}
