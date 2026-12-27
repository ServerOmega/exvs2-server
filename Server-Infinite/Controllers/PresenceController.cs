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
    private readonly Matchmaker? _mm;
    private readonly PlayerProfileStore? _profiles;
    private readonly LeaderboardStore? _boards;
    private readonly ILogger<PresenceController>? _log;

    /// <summary>[2026-11-22 profiles] Presence bodies are small; the optional profile summary keeps them well under this.</summary>
    public const int MaxBodyBytes = 32 * 1024;

    public PresenceController(PlayerPresenceStore store, ConnectionFilterService? conn = null, Matchmaker? mm = null, PlayerProfileStore? profiles = null,
        ILogger<PresenceController>? log = null, LeaderboardStore? boards = null)
    {
        _boards = boards;
        _log = log;
        _store = store;
        _profiles = profiles;
        _conn = conn;
        _mm = mm;
    }

    private static string Word(bool? v) => v is null ? "unknown" : v.Value ? "ok" : "off";

    private static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    private double[] Steps() => _conn?.Options.Steps() ?? Array.Empty<double>();

    private double? Next(double waited) => Steps().Where(x => x > waited).Select(x => (double?)x).FirstOrDefault();

    /// <summary>[2026-12-18 max P2P ping] Capability block for the Client (absent on older servers): whether the choice is honored, the
    /// widen steps, whether post-battle peer RTT reports are accepted and their bounds, and this card's limit while it searches.</summary>
    private object? P2pPing(uint pilotId, double now)
    {
        if (_mm is null) return null;
        var s = _mm.SearchMaxP2p(pilotId, now);
        return new
        {
            v = 1,
            enabled = _mm.MaxP2pPing,
            choicesMs = ConnectionFilter.MaxP2pChoices,   // kept for older test Clients; the limit now follows minimum bars
            widenSteps = _mm.ConnFilterWidenSteps.Where(x => x > 0).ToArray(),   // [2026-12-20] the bars widening steps
            pastQualityFallback = true,   // [2026-12-20] the fallback follows the bars rule: never-widen players keep their limit
            fromBars = true,              // [2026-12-20] the cab-to-cab limit follows the player's minimum bars
            barsMs = new { b5 = ConnectionFilter.BarsP2pLimitMs(5, _mm.PairBarsRttMs), b4 = ConnectionFilter.BarsP2pLimitMs(4, _mm.PairBarsRttMs),
                           b3 = ConnectionFilter.BarsP2pLimitMs(3, _mm.PairBarsRttMs), b2 = ConnectionFilter.BarsP2pLimitMs(2, _mm.PairBarsRttMs) },
            peerRtt = _mm.PingAwarePeerTtlSeconds > 0,
            minSamples = Math.Max(1, _mm.PeerRttMinSamples),
            maxAgeSeconds = _mm.PeerRttMaxAgeSeconds,
            // [2026-12-19 lag separation] "Avoid laggy players" choices and how the server applies them
            avoidLag = new
            {
                choices = _mm.PairSeparateAllowAlways ? new[] { "off", "on", "always" } : new[] { "off", "on" },
                enabled = _mm.PairSeparateRttMs > 0 && _mm.PairSeparateCooldownSeconds > 0,
                thresholdMs = _mm.PairSeparateRttMs,
                metric = string.Equals(_mm.PairSeparateMetric, "p95", StringComparison.OrdinalIgnoreCase) ? "p95" : "p50",
                holdSeconds = Math.Max(_mm.PairSeparateHoldSeconds, _mm.QualityFallbackSeconds),
                cooldownMinutes = Math.Round(_mm.PairSeparateCooldownSeconds / 60, 1),
            },
            search = s is { } x ? new { chosenMs = x.Chosen, nowMs = x.Now } : null,
        };
    }

    [HttpPost("presence")]
    [RequestSizeLimit(MaxBodyBytes)]
    public IActionResult Post([FromBody] PresenceReport? report)
    {
        if (HttpContext?.Request.ContentLength is > MaxBodyBytes) return StatusCode(StatusCodes.Status413PayloadTooLarge);
        if (report is null || report.PilotId == 0) return BadRequest();
        var now = Now();
        if (report.Leave)
        {
            _store.Leave(report.PilotId, now);
            return Ok(new { ok = true, left = true });
        }
        // [2026-12-06] netcode settings fingerprint: the body value, else the Client-wide header; malformed = missing
        report.NetcodeProfile = NetcodeFingerprint.Clean(report.NetcodeProfile)
            ?? NetcodeFingerprint.Clean(HttpContext?.Request.Headers[NetcodeFingerprint.Header].ToString());
        var netBefore = _store.LastNetcodeOf(report.PilotId);
        var netStatusBefore = _store.LastNetStatusOf(report.PilotId);
        // Use the TCP peer only (never X-Forwarded-For): a spoofed header must not change Auto region.
        _store.Upsert(report, now, HttpContext?.Connection?.RemoteIpAddress);
        // [2026-12-14 federated friends] tell a player's friends home (on another server) they're online here
        try { HttpContext?.RequestServices?.GetService<ServerInfinite.Common.Friends.Federated.FederatedFriendsHolder>()?.Value?.NoteSeen(report.PilotId); } catch (Exception) { }
        // [2026-12-14 unhide] remember the pilot's real name (presence carries it even for a card whose owner turned off
        // "Show player level") so the leaderboards can name a row whose snapshot came from an older Client without a name
        try { _boards?.RememberPilot(report.PilotId, report.Name, report.FavMsId ?? 0); } catch (Exception) { }
        if (!string.Equals(netBefore, report.NetcodeProfile, StringComparison.Ordinal))
            _log?.LogInformation("netcode-profile: a player's Client reported {Profile} (was {Before}; client {Client})",
                report.NetcodeProfile ?? "none", netBefore ?? "none", BuildInfo.CleanVersion(report.ClientVersion) ?? "unknown");
        // [2026-12-06 netcode active] log only a change that involves a refusal (no player or card id; the exe hash is cut to 8 characters)
        var before = (netStatusBefore?.ExeOk, netStatusBefore?.NetActive, netStatusBefore?.HookOk, netStatusBefore?.ReaderOk);
        var now4 = (report.ExeOk, report.NetActive, report.HookOk, report.ReaderOk);
        static bool AnyFalse((bool? A, bool? B, bool? C, bool? D) t) => t.A == false || t.B == false || t.C == false || t.D == false;
        if (before != now4 && (AnyFalse(now4) || AnyFalse(before)))
            _log?.LogInformation("netcode-check: a player's Client reported exe={Exe} hook={Hook} bngrw={Reader} netcode={Net} (exe {Key}; was exe={ExeBefore} hook={HookBefore} bngrw={ReaderBefore} netcode={NetBefore}; client {Client})",
                Word(report.ExeOk), Word(report.HookOk), Word(report.ReaderOk), Word(report.NetActive), NetcodeGate.Short(NetcodeGate.CleanKey(report.ExeKey)),
                Word(before.Item1), Word(before.Item3), Word(before.Item4), Word(before.Item2),
                BuildInfo.CleanVersion(report.ClientVersion) ?? "unknown");
        // [2026-11-22 profiles] a (validated) summary in the report is stored.
        // [2026-12-08] The share flag is ignored too: every profile is shared, so an older Client's shareProfile: false
        // no longer drops it.
        // [2026-12-07] The Client hide flag is ignored, so a hidden report no longer drops a shared profile.
        _profiles?.Apply(report.PilotId, hidden: false, report.ShareProfile, report.Profile, now);
        var playerRegion = _store.ShownOf(report.PilotId, now, PlayerPresenceStore.DefaultTtl);
        // [2026-12-06 netcode active] the verdict on what this report said: { state "ok" | "refused", reason, message }. A refused card is never
        // queued or matched; the Client can show the message as one plain line. Older Clients ignore the field.
        var gate = NetcodeGate.Verdict(new NetcodeStatus(NetcodeGate.CleanKey(report.ExeKey), report.ExeOk, report.NetActive, report.HookOk, report.ReaderOk,
                BuildInfo.CleanVersion(report.ClientVersion)),
            _mm?.RequireNetcodeActive ?? false, _mm?.RequireFileChecks ?? false, _mm?.MinClientVersion);
        var outdated = gate == NetcodeRefusal.ClientOutdated;   // [2026-12-13] below NetcodeCheck.MinClientVersion: the reply also asks for an update
        var netcodeCheck = gate == NetcodeRefusal.None
            ? new { state = "ok", reason = (string?)null, message = (string?)null }
            : new { state = "refused", reason = (string?)NetcodeGate.Code(gate), message = (string?)NetcodeGate.Message(gate) };
        // [2026-11-20 quality] say so explicitly, so a Client can tell "this server doesn't use filters" from "not checked yet"
        if (_conn is null || !_conn.Options.Enabled)
        {
            // [2026-12-10 bars] Filter off, bars shown: still hand out a probe session so the Client answers this server's
            // probes and its bars can be measured. connFilter stays enabled: false, so older Clients ignore the probe and
            // every Client keeps treating the filter as off. Only this card's own measured word, bars and ping.
            if (_conn is not null && _conn.BarsOnly && _conn.BindSession(report.PilotId, report.ProbeSession, now, HttpContext?.Connection?.RemoteIpAddress) is { } barsSession)
            {
                var po = _conn.Options.Probe;
                var b = _conn.BarsStatus(report.PilotId, now);
                return Reply(new
                {
                    ok = true, playerRegion, netcodeCheck, connFilter = new { enabled = false }, p2pPing = P2pPing(report.PilotId, now),
                    probe = new { port = po.Port, session = barsSession, intervalMs = po.IntervalMs },
                    barsMeasured = true,
                    connection = new { shown = b.Shown, bars = b.Bars, rttMs = b.Bars > 0 ? Math.Round(b.RttMs, 1) : 0 },
                }, report.PilotId, now, outdated);
            }
            return Reply(new { ok = true, playerRegion, netcodeCheck, connFilter = new { enabled = false }, p2pPing = P2pPing(report.PilotId, now) }, report.PilotId, now, outdated);
        }
        var session = _conn.BindSession(report.PilotId, report.ProbeSession, now, HttpContext?.Connection?.RemoteIpAddress);
        var o = _conn.Options.Probe;
        return Reply(new
        {
            ok = true,
            playerRegion,
            netcodeCheck,
            p2pPing = P2pPing(report.PilotId, now),
            connFilter = new
            {
                enabled = true,
                widenAfterSeconds = _conn.Options.WidenAfterSeconds,
                requireVerifiedWired = _conn.Options.RequireVerifiedWired,
                // [2026-11-20 quality]
                widenSteps = Steps(),
                allowNeverWiden = _conn.Options.AllowNeverWiden,
                strictWired = _conn.Options.AllowNeverWiden,   // [2026-11-22] honors "Wired only, no Wi-Fi ever" (older servers: absent)
                bars = _conn.Options.Bars.FilterEnabled,
                regionFilter = _conn.Options.RegionFilter,   // [2026-11-20 player region]
            },
            probe = session is null ? null : new { port = o.Port, session, intervalMs = o.IntervalMs },
            connection = _conn.Status(report.PilotId, now),
            search = _mm?.SearchState(report.PilotId, now) is { } s
                ? new { waitedSeconds = s.Waited, level = s.Level, steps = s.Steps, nextStepSeconds = Next(s.Waited) }
                : null,
        }, report.PilotId, now, outdated);
    }

    private static readonly System.Text.Json.JsonSerializerOptions WebJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>
    /// [2026-12-10 team-up status] Both reply paths: the body plus the two optional top-level words the Client shows as one line, each only
    /// when it applies (older Clients ignore them): <c>teamUp: { state }</c> (partner_not_searching / partner_in_team_up /
    /// partner_other_mode / paired; only while the card's unit is a team-up pair, see <see cref="Matchmaker.TeamUpState"/>) and
    /// <c>updateNeeded: { reason: "relay_unsupported" }</c> (the card's cab has no relay support and is kept out of rooms that need it).
    /// [2026-12-13] <c>updateNeeded: { reason: "client_outdated" }</c> when the Client is below NetcodeCheck.MinClientVersion.
    /// Words only: no ids, codes or addresses.
    /// </summary>
    private IActionResult Reply(object body, uint pilotId, double now, bool clientOutdated = false)
    {
        string? team = null;
        var update = false;
        (int Humans, int Needed)? queue = null;
        (uint RoomId, string EndReason)? last = null;
        try
        {
            team = _mm?.TeamUpState(pilotId, now); update = _mm?.UpdateNeeded(pilotId, now) == true;
            queue = _mm?.QueueCount(pilotId, now); last = _mm?.LastRoomOutcome(pilotId);   // [2026-12-10 room outcome]
        }
        catch (Exception) { /* a status line must never break presence */ }
        var recall = _mm?.ShuffleRecallFor(pilotId, now);
        if (team == null && !update && !clientOutdated && queue == null && last == null && recall == null) return Ok(body);
        var node = System.Text.Json.JsonSerializer.SerializeToNode(body, WebJson) as System.Text.Json.Nodes.JsonObject;
        if (node == null) return Ok(body);
        if (team != null) node["teamUp"] = new System.Text.Json.Nodes.JsonObject { ["state"] = team };
        // [2026-12-13] Clients that know updateNeeded show their own "please update" line with an Update button for any reason
        if (clientOutdated) node["updateNeeded"] = new System.Text.Json.Nodes.JsonObject { ["reason"] = NetcodeGate.ClientOutdatedCode };
        else if (update) node["updateNeeded"] = new System.Text.Json.Nodes.JsonObject { ["reason"] = "relay_unsupported" };
        // [2026-12-10 room outcome] counts only (never who), and why this card's last room ended
        if (queue is { } q) node["queue"] = new System.Text.Json.Nodes.JsonObject { ["humans"] = q.Humans, ["needed"] = q.Needed };
        if (last is { } l) node["lastRoom"] = new System.Text.Json.Nodes.JsonObject { ["roomId"] = l.RoomId, ["endReason"] = l.EndReason };
        // Mix in-session recall: older Clients ignore the field. Present only while a recall is pending for this card.
        if (recall is { } pending)
            node["shuffleRecall"] = new System.Text.Json.Nodes.JsonObject
            {
                ["v"] = 1, ["action"] = pending.Action, ["roomId"] = pending.RoomId, ["world"] = pending.World, ["reason"] = pending.Reason,
            };
        return Ok(node);
    }
}
