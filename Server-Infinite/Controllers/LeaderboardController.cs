using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Controllers;

/// <summary>
/// [exvs2-lobbies 2026-11-16] Global leaderboard API on the matchmaker. Under /tag, so it inherits the /tag shared
/// secret (X-Tag-Secret), the /tag rate limit and the PublicMatchmaker allowlist. Card servers only.
/// POST /tag/leaderboard/submit (snapshot), GET /tag/leaderboard/{board}?limit= (rows for the card-server WebUI).
/// </summary>
[ApiController]
[Route("tag/leaderboard")]
public class LeaderboardTagController : ControllerBase
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 16,
    };

    private readonly LeaderboardStore _store;
    private readonly LeaderboardConfigurations _cfg;
    private readonly bool _sharedActsForKeyed;
    private readonly ServerInfinite.Moderation.ModerationGate? _moderation;

    public LeaderboardTagController(LeaderboardStore store, IOptions<CardServerConfig> options,
        ServerInfinite.Moderation.ModerationGate? moderation = null)
    {
        _store = store;
        _cfg = options.Value.Leaderboard;
        _sharedActsForKeyed = options.Value.OnlineTag.SharedSecretActsForKeyedCardServers;
        _moderation = moderation;
    }

    [HttpPost("submit")]
    public async Task<IActionResult> Submit(CancellationToken ct)
    {
        if (!_cfg.Enabled || !_cfg.AcceptSubmissions) return NotFound();
        var max = Math.Max(1024, _cfg.MaxSubmitBytes);
        if (Request.ContentLength is { } len && len > max) return TooLarge(max);
        var feature = HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = max;

        byte[] body;
        try
        {
            body = await ReadLimited(Request.Body, max, ct);
        }
        catch (InvalidDataException)
        {
            return TooLarge(max);
        }
        catch (BadHttpRequestException)
        {
            return TooLarge(max);
        }

        LeaderboardSubmission? submission;
        try
        {
            submission = JsonSerializer.Deserialize<LeaderboardSubmission>(body, Json);
        }
        catch (JsonException)
        {
            return BadRequest(new { ok = false, error = "snapshot is not valid JSON." });
        }
        // [2026-11-22 tag keys] a card server key submits only its own server id's snapshot (Full = true would
        // otherwise wipe another server's rows); shared-secret submitters mark their id as taken
        if (submission is not null && HttpContext.Items[TagCaller.ItemKey] is TagCaller caller)
        {
            // [2026-11-23 result-fixes] a registered key owns its server id; stamp it on the snapshot so a Client
            // that doesn't store the numeric id can still submit (Full replaces only this key's rows)
            if (caller.Key is { } key)
            {
                // [2026-11-24 leaderboard-fix] an exvs2-client key has no server id of its own (0). Every snapshot it
                // sent was refused here (403 server-id-mismatch, LA 2026-11-24), so its cards never reached the boards.
                // Its cards' rows go under their own pilot ids' prefixes instead: the same (server, key) the result
                // claims already use for the confirm ledger (ResultClaimController: "else the wire prefix of the pilot id").
                if (key.ServerId <= 0)
                {
                    var r0 = SubmitByPilotPrefix(submission, key, caller.Restricted, HttpContext.RequestServices.GetService<TagKeyStore>());
                    return StatusCode(r0.Status, r0);
                }
                submission.ServerId = (uint)key.ServerId;
            }
            if (caller.Key is null && HttpContext.RequestServices.GetService<TagKeyStore>() is { } keys)
            {
                // [2026-11-23 fed-release] the shared secret can't replace (Full = true wipes) a keyed card server's rows
                if (!_sharedActsForKeyed && keys.ServerIdHasKey((int)Math.Min(submission.ServerId, int.MaxValue)))
                    return StatusCode(403, new { ok = false, error = "server-id-has-key",
                        message = "This server id has its own key on this matchmaker; submit with that key." });
                keys.NoteLegacyServerId((int)Math.Min(submission.ServerId, int.MaxValue));
            }
        }
        var skipped = DropBannedEntries(submission);
        var r = _store.Submit(submission);
        if (skipped > 0) r.Rejected += skipped;
        return StatusCode(r.Status, r);
    }

    [HttpGet("{board}")]
    public IActionResult Board(string board, [FromQuery] int? limit)
    {
        if (!_cfg.Enabled) return NotFound();
        var b = LeaderboardBoards.Normalize(board);
        if (b == null) return BadRequest(new { error = "board must be class-solo, class-team or mix." });
        return Ok(_store.Board(b, limit));
    }

    /// <summary>
    /// [2026-11-24 leaderboard-fix] A snapshot from a key without a server id (exvs2-client): each entry is stored under
    /// its pilot id's wire prefix (pilot / <see cref="PilotId.Block"/>), as an update (never Full, so it can't remove
    /// another Client's rows that share a prefix). An entry is skipped when it has no prefixed pilot id, when that
    /// prefix belongs to a card server with its own key here, or (restricted keys) when another key holds that pilot.
    /// </summary>
    /// <summary>
    /// [2026-12-08 board position] POST /tag/leaderboard/position { "key": board key }: the card's place on this matchmaker's
    /// class solo and class team boards, the number the board page shows (0 = not on the ranked board). For a card server
    /// that shows a top-class card its leaderboard position in the card reply. The key goes in the body, not the URL.
    /// Under /tag, so card servers only (tag secret). Read only: nothing is stored or changed.
    /// </summary>
    [HttpPost("position")]
    public IActionResult Position([FromBody] BoardPositionRequest? body)
    {
        if (!_cfg.Enabled) return NotFound();
        var key = (body?.Key ?? "").Trim().ToLowerInvariant();
        if (key.Length is < 16 or > 64 || !key.All(Uri.IsHexDigit))
            return BadRequest(new { ok = false, error = "key must be 16 to 64 hex characters." });
        var (solo, team) = _store.PositionsOf(key);
        return Ok(new { ok = true, solo, team });
    }

    internal LeaderboardSubmitResult SubmitByPilotPrefix(LeaderboardSubmission s, TagKeyRecord key, bool restricted, TagKeyStore? keys)
    {
        var total = new LeaderboardSubmitResult { Ok = true };
        total.Rejected += DropBannedEntries(s);
        var groups = new SortedDictionary<uint, List<LeaderboardEntryIn>>();
        foreach (var e in s.Entries ?? new List<LeaderboardEntryIn>())
        {
            if (e?.PilotId is not uint pid || pid < (uint)PilotId.Block || pid % (uint)PilotId.Block == 0) { total.Rejected++; continue; }
            var prefix = pid / (uint)PilotId.Block;
            if (keys is not null && keys.ServerIdHasKey((int)Math.Min(prefix, int.MaxValue))) { total.Rejected++; continue; }
            if (restricted && keys is not null && keys.CheckPilot(key.Id, pid) != TagPilotCheck.Allowed) { total.Rejected++; continue; }
            if (!groups.TryGetValue(prefix, out var list)) groups[prefix] = list = new List<LeaderboardEntryIn>();
            list.Add(e);
        }
        if (groups.Count == 0)
            return new LeaderboardSubmitResult { Ok = true, Rejected = total.Rejected, Status = 200 };
        LeaderboardSubmitResult? firstFail = null;
        var anyOk = false;
        foreach (var (prefix, list) in groups)
        {
            var r = _store.Submit(new LeaderboardSubmission
            {
                Version = s.Version, ServerId = prefix, GeneratedUnixMs = s.GeneratedUnixMs, Full = false, Entries = list,
            });
            if (r.Status is >= 200 and < 300) { anyOk = true; total.Accepted += r.Accepted; total.Rejected += r.Rejected; total.Stale |= r.Stale; }
            else { firstFail ??= r; total.Rejected += list.Count; }
        }
        if (!anyOk && firstFail is not null) return firstFail;
        total.Status = 200;
        return total;
    }

    /// <summary>Drop snapshot rows whose pilot is banned or timed out. A full snapshot then removes those rows from
    /// the board. The rest of the snapshot is still accepted. Entries with no pilot id cannot be matched here.</summary>
    internal int DropBannedEntries(LeaderboardSubmission? s)
    {
        if (_moderation is null || s?.Entries is null || s.Entries.Count == 0) return 0;
        var kept = new List<LeaderboardEntryIn>(s.Entries.Count);
        var skipped = 0;
        foreach (var e in s.Entries)
        {
            if (e?.PilotId is uint pid && pid > 0 && _moderation.ForCard(pid) is not null)
            {
                skipped++;
                _store.DropPilot(pid);
                continue;
            }
            if (e is not null) kept.Add(e);
        }
        s.Entries = kept;
        return skipped;
    }

    private ObjectResult TooLarge(int max) =>
        StatusCode(StatusCodes.Status413PayloadTooLarge, new { ok = false, error = $"snapshot larger than {max} bytes." });

    internal static async Task<byte[]> ReadLimited(Stream s, int max, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        int n;
        while ((n = await s.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + n > max) throw new InvalidDataException("too large");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }
}

/// <summary>
/// [exvs2-lobbies 2026-11-16] Read-only public boards on the matchmaker (Leaderboard.PublicPage): GET /leaderboard
/// (HTML page with Class solo / Class team / Mix tabs) and GET /leaderboard/data?board=&amp;limit= (JSON rows: rank,
/// name, class, grade, rate, wins, losses, matches, win rate). Rows never carry card keys or card-server ids.
/// </summary>
[ApiController]
[Route("leaderboard")]
public class PublicLeaderboardController : ControllerBase
{
    private readonly LeaderboardStore _store;
    private readonly LeaderboardConfigurations _cfg;

    public PublicLeaderboardController(LeaderboardStore store, IOptions<CardServerConfig> options)
    {
        _store = store;
        _cfg = options.Value.Leaderboard;
    }

    [HttpGet("data")]
    public IActionResult Data([FromQuery] string? board, [FromQuery] int? limit)
    {
        if (!_cfg.Enabled || !_cfg.PublicPage) return NotFound();
        var b = LeaderboardBoards.Normalize(board ?? LeaderboardBoards.ClassSolo);
        if (b == null) return BadRequest(new { error = "board must be class-solo, class-team or mix." });
        Response.Headers.CacheControl = "public, max-age=15";
        var page = _store.Board(b, limit);
        // [2026-12-17 friend id] this page is readable from the internet without auth: no Friend IDs here (only the tag-secret
        // board and the profile lookup carry them)
        foreach (var row in page.Rows) row.PilotId = 0;
        foreach (var row in page.Provisional) row.PilotId = 0;
        return Ok(page);
    }

    /// <summary>
    /// [2026-12-13 suit usage] GET /leaderboard/usage: this server's suit and burst usage, summed over the cards that shared it
    /// (counts only: no names, keys or ids). 200 with <c>available:false</c> and a one-line reason when too few cards shared it.
    /// An older matchmaker answers 404 here, which a Client reads as "this server doesn't have suit usage yet".
    /// </summary>
    [HttpGet("usage")]
    public IActionResult Usage()
    {
        if (!_cfg.Enabled || !_cfg.PublicPage) return NotFound();
        Response.Headers.CacheControl = "public, max-age=30";
        return Ok(_store.Usage());
    }

    [HttpGet("")]
    public IActionResult Page()
    {
        if (!_cfg.Enabled || !_cfg.PublicPage) return NotFound();
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'";
        var region = System.Net.WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(_cfg.RegionName) ? "" : " — " + _cfg.RegionName.Trim());
        return Content(LeaderboardPageHtml.Render(region), "text/html; charset=utf-8");
    }
}

internal static class LeaderboardPageHtml
{
    public static string Render(string regionHtml) => """
<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>EXVS2 IB leaderboards</title>
<style>
body{font-family:system-ui,Segoe UI,Arial,sans-serif;margin:0;background:#14161c;color:#e8e8ea}
header{padding:16px 20px;background:#1f2330}h1{margin:0;font-size:22px}
.tabs{display:flex;gap:8px;padding:12px 20px}.tabs button{background:#2a3042;color:#e8e8ea;border:0;padding:8px 14px;border-radius:6px;cursor:pointer}
.tabs button.on{background:#4a6cf7}main{padding:0 20px 24px}
table{border-collapse:collapse;width:100%;max-width:980px}th,td{padding:6px 10px;border-bottom:1px solid #2a3042;text-align:center}
th{color:#aab;font-weight:600}td.n{text-align:left}.muted{color:#889;font-size:13px;margin:8px 0}
</style></head><body>
<header><h1>EXVS2 Infinite Boost — online leaderboards__REGION__</h1></header>
<div class="tabs"><button data-b="class-solo" class="on">Class (solo)</button><button data-b="class-team">Class (team)</button><button data-b="mix">Mix</button></div>
<main><div class="muted" id="meta"></div><table><thead id="h"></thead><tbody id="rows"></tbody></table></main>
<script>
const CLASSES={1:"Pilot",2:"Valiant",3:"Ace",4:"Extreme"};
let board="class-solo";
function td(t,cls){const e=document.createElement("td");e.textContent=t;if(cls)e.className=cls;return e;}
function head(cols){const tr=document.createElement("tr");for(const c of cols){const th=document.createElement("th");th.textContent=c;tr.appendChild(th);}const h=document.getElementById("h");h.replaceChildren(tr);}
async function load(){
  const cls=board!=="mix";
  head(cls?["#","Player","Class","Grade","Rate","Wins","Losses","Win rate","Matches"]:["#","Player","Wins","Losses","Win rate","Matches"]);
  const body=document.getElementById("rows");body.replaceChildren();
  let p;try{const r=await fetch("/leaderboard/data?board="+board);p=await r.json();}catch(e){document.getElementById("meta").textContent="Could not load the board.";return;}
  document.getElementById("meta").textContent=(p.ranked||0)+" ranked players (at least "+p.minMatches+" matches)"+(p.updatedUtc?" · updated "+new Date(p.updatedUtc).toLocaleString():"");
  for(const r of p.rows||[]){
    const tr=document.createElement("tr");
    tr.appendChild(td(r.rank));tr.appendChild(td(r.name||"(hidden)","n"));   // [2026-12-13 show names] "(hidden)" only when there is no name
    if(cls){tr.appendChild(td(CLASSES[r.classId]||"-"));tr.appendChild(td(r.grade?r.grade:"-"));tr.appendChild(td(Math.round(r.rate)));}
    tr.appendChild(td(r.wins));tr.appendChild(td(r.losses));tr.appendChild(td(r.winRate.toFixed(1)+"%"));tr.appendChild(td(r.matches));
    body.appendChild(tr);
  }
  if(!(p.rows||[]).length){const tr=document.createElement("tr");const c=td("Nobody has enough matches on this board yet.");c.colSpan=9;tr.appendChild(c);body.appendChild(tr);}
}
for(const b of document.querySelectorAll(".tabs button")){b.onclick=()=>{board=b.dataset.b;for(const o of document.querySelectorAll(".tabs button"))o.classList.toggle("on",o===b);load();};}
load();
</script></body></html>
""".Replace("__REGION__", regionHtml);
}

public sealed class BoardPositionRequest
{
    public string? Key { get; set; }
}
