// [exvs2-lobbies 2026-11-20] Connection-filter scenario simulation against a running matchmaker (local or live).
// Fake players only: pilot ids from --pilot-base (default 3_900_000), names "SIM-...", hidden from /players, and every
// node is cancelled at the end (ends its room). Nothing is written to cards, stats or leaderboards.
//   dotnet run -- --base http://HOST:28090 --secret-file FILE [--probe-host HOST] [--probe-port 28091]
//                 [--scenario mixed|old|teams|rejoin|spoof|loss|load|bars|widen|qteams|policy|all|quality] [--n 100] [--settle 14] [--tag-rps 3.5] [--match-rps 18]
// Links are emulated in the echo (tc netem is not available on every host): stable = instant, jitter = 0..J ms,
// wifi = 0..80 ms + 5% loss, lossy = instant + L% loss, silent = never answers, none = no probe client (old Client).
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using nue.protocol.mms;
using ProtoBuf;

var opt = new Dictionary<string, string>();
for (var i = 0; i + 1 < args.Length; i += 2) opt[args[i].TrimStart('-')] = args[i + 1];
string O(string k, string d) => opt.TryGetValue(k, out var v) ? v : d;
var baseUrl = O("base", "http://127.0.0.1:28390").TrimEnd('/');
var secret = opt.TryGetValue("secret-file", out var sf) ? File.ReadAllText(sf).Trim() : "sim-only-secret";
var probeHost = O("probe-host", new Uri(baseUrl).Host);
var probePort = int.Parse(O("probe-port", "28091"));
var scenario = O("scenario", "all");
var nLoad = int.Parse(O("n", "100"));
var settle = double.Parse(O("settle", "14"));
var pilotBase = uint.Parse(O("pilot-base", "3900000"));
var world1 = uint.Parse(O("world", "20"));
var probeIp = (await Dns.GetHostAddressesAsync(probeHost)).First(a => a.AddressFamily == AddressFamily.InterNetwork);
IPEndPoint probeEp = new IPEndPoint(probeIp, probePort);
var http = new HttpClient { BaseAddress = new Uri(baseUrl + "/"), Timeout = TimeSpan.FromSeconds(15) };
http.DefaultRequestHeaders.Add("X-Tag-Secret", secret);
var tagBucket = new Bucket(double.Parse(O("tag-rps", "3.5")), 20);
var matchBucket = new Bucket(double.Parse(O("match-rps", "18")), 100);
var http429 = 0; var httpErr = 0;
var bugs = new List<string>();
var nextPilot = pilotBase;
uint Now() => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
P NewP(string tag, string conn, string filter, Link link, Kind kind = Kind.New, int jitter = 60, double loss = 0, int delay = 0, int minBars = 0, bool noWiden = false)
    => new() { Pilot = ++nextPilot, Name = $"SIM-{tag}-{nextPilot % 1000}", Conn = conn, Filter = filter, Link = link, Kind = kind, JitterMs = jitter, LossPct = loss, DelayMs = delay, MinBars = minBars, NoWiden = noWiden };

var all = new List<P>();
var results = new List<string>();
var widenSteps = new[] { 60.0, 120.0 };   // read from the presence reply
var scen = scenario == "all" ? new[] { "mixed", "old", "teams", "rejoin", "spoof", "loss", "bars", "widen", "qteams", "policy" }
    : scenario == "quality" ? new[] { "policy", "bars", "widen", "qteams" } : scenario.Split(',');
foreach (var s in scen)
{
    Console.WriteLine($"\n===== scenario {s} =====");
    try
    {
        var ok = s switch
        {
            "mixed" => await Mixed(), "old" => await Old(), "teams" => await Teams(), "rejoin" => await Rejoin(),
            "spoof" => await Spoof(), "loss" => await Loss(), "load" => await Load(),
            "bars" => await BarsScenario(), "widen" => await Widen(), "qteams" => await QTeams(), "policy" => await Policy(),
            "region" => await RegionScenario(), "status" => await StatusScenario(),
            _ => throw new ArgumentException(s),
        };
        results.Add($"{s}: {(ok ? "PASS" : "FAIL")}");
    }
    catch (Exception ex) { results.Add($"{s}: ERROR {ex.GetType().Name} {ex.Message}"); }
}
Console.WriteLine("\n===== summary =====");
foreach (var r in results) Console.WriteLine("  " + r);
Console.WriteLine($"  http 429: {http429}, other http errors: {httpErr}");
foreach (var b in bugs) Console.WriteLine("  FINDING: " + b);
return results.All(r => r.EndsWith("PASS")) ? 0 : 1;

// ---------------- scenarios ----------------

async Task<bool> Mixed()
{
    var ps = new List<P>
    {
        NewP("wo", "wired", "wired-only", Link.Stable), NewP("wo", "wired", "wired-only", Link.Stable),
        NewP("wu", "wired", "wired-or-unknown", Link.Stable), NewP("an", "wifi", "anyone", Link.Wifi),
        NewP("jit", "wired", "anyone", Link.Jitter), NewP("an", "unknown", "anyone", Link.Stable),
        NewP("wu", "wifi", "wired-or-unknown", Link.Wifi), NewP("an", "wired", "anyone", Link.Stable),
    };
    var units = ps.Select(p => new U(p)).ToList();
    var r = await Run(units, world1, 40);
    var expectStable = ps.Where(p => p.Conn == "wired" && p.Link == Link.Stable).All(p => p.Probe == "stable");
    var expectJit = ps.Where(p => p.Link == Link.Jitter).All(p => p.Effective == "unknown");
    if (!expectStable) bugs.Add("mixed: a stable wired fake did not verify as 'stable' over the box->server path: " + string.Join(", ", ps.Where(p => p.Conn == "wired" && p.Link == Link.Stable).Select(p => $"{p.Name} {p.Probe} j={p.Jitter} s={p.Spike} l={p.Loss}")));
    if (!expectJit) bugs.Add("mixed: a jittery 'wired' claim was not downgraded");
    return r && expectStable && expectJit;
}

async Task<bool> Old()
{
    // old Clients: presence without filter/probe fields, or no presence at all; they must still match (as unknown/anyone)
    var ps = new List<P>
    {
        NewP("old", "wired", null, Link.None, Kind.OldPresence), NewP("old", "unknown", null, Link.None, Kind.OldPresence),
        NewP("old0", null, null, Link.None, Kind.NoPresence), NewP("old0", null, null, Link.None, Kind.NoPresence),
        NewP("an", "wifi", "anyone", Link.Wifi), NewP("wu", "wired", "wired-or-unknown", Link.Stable),
    };
    var units = ps.Select(p => new U(p)).ToList();
    var ok = await Run(units, world1, 40);
    var stranded = units.Where(u => u.Members[0].Kind != Kind.New && u.HumanPeers == 0).ToList();
    if (stranded.Count > 0) { bugs.Add($"old: {stranded.Count} old Client(s) found no human opponent"); ok = false; }
    foreach (var p in ps.Where(p => p.Kind == Kind.OldPresence))
        if (p.Effective != "unknown" || p.Pref != "anyone") { bugs.Add($"old: {p.Name} reported wired without probes counted as {p.Effective}/{p.Pref}"); ok = false; }
    return ok;
}

async Task<bool> Teams()
{
    // two-cab teams (world 23) with mixed members vs teams / solos
    var t1 = new U(NewP("tA", "wired", "wired-only", Link.Stable), NewP("tA", "wifi", "anyone", Link.Wifi));   // worst=wifi, strictest=wired-only
    var t2 = new U(NewP("tB", "wired", "anyone", Link.Stable), NewP("tB", "wired", "anyone", Link.Stable));     // wired, anyone
    var t3 = new U(NewP("tC", "wired", "wired-or-unknown", Link.Stable), NewP("tC", "unknown", "anyone", Link.Stable)); // unknown, w-o-u
    var t4 = new U(NewP("tD", "wifi", "anyone", Link.Wifi), NewP("tD", "wifi", "anyone", Link.Wifi));          // wifi, anyone
    var units = new List<U> { t1, t2, t3, t4 };
    return await Run(units, 23, 45);
}

async Task<bool> Rejoin()
{
    var a = NewP("rj", "wired", "wired-only", Link.Stable); var b = NewP("rj", "wired", "wired-only", Link.Stable);
    var c = NewP("rj", "wifi", "anyone", Link.Wifi);
    var units = new List<U> { new(a), new(b), new(c) };
    await StartPresence(units.SelectMany(u => u.Members).ToList());
    await Task.Delay(TimeSpan.FromSeconds(settle));
    // a: enters, cancels after 2 s mid-queue, re-enters; b: simulated Client restart (new socket + no session) then NAT rebind
    await Issue(units);
    await Enter(units[0], world1); await Task.Delay(2000); await Cancel(units[0]);
    var oldSession = b.Session; b.Session = null; await PresenceOnce(b);
    var newSession = b.Session != oldSession;
    if (!newSession) { bugs.Add("rejoin: a restarted Client sending no session kept the old session"); }
    b.Rebind();   // new UDP source port: probe stats restart
    await PresenceOnce(b);
    Console.WriteLine($"  after rebind: {b.Name} probe={b.Probe} effective={b.Effective}");
    var rebindPending = b.Effective == "unknown";
    await Task.Delay(TimeSpan.FromSeconds(settle));
    await PresenceOnce(b);
    Console.WriteLine($"  {settle}s later: {b.Name} probe={b.Probe} effective={b.Effective}");
    // disconnect mid-queue: c enters and stops polling (and answering probes) -> must leave the queue (StaleAfter)
    var ok = await Run(units, world1, 40, alreadyPresent: true, dropMidQueue: units[2]);
    if (!rebindPending) Console.WriteLine("  note: rebind did not reset the verdict");
    return ok && newSession && b.Effective == "wired";
}

async Task<bool> Spoof()
{
    var ok = true;
    // 1) Wi-Fi link claiming wired, plus an attacker socket on another port flooding forged pongs with random nonces
    var m = NewP("spoof", "wired", "anyone", Link.Wifi);
    // 2) random-token hellos: the server must not ping them
    // 3) malformed datagrams of many sizes
    await StartPresence(new List<P> { m });
    using var atk = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
    var tok = Convert.FromHexString(m.Session);
    var rnd = new Random(7);
    var forgedPings = 0;
    var stop = new CancellationTokenSource();
    var recv = Task.Run(async () => { while (!stop.IsCancellationRequested) { try { var r = await atk.ReceiveAsync(stop.Token); if (r.Buffer.Length == 25 && r.Buffer[4] == 2) forgedPings++; } catch { break; } } });
    var sw = Stopwatch.StartNew();
    while (sw.Elapsed.TotalSeconds < settle)
    {
        for (var i = 0; i < 20; i++) await atk.SendAsync(Wire.Pkt(3, tok, (uint)rnd.Next()), probeEp);             // forged pongs
        var fake = RandomTok(rnd); await atk.SendAsync(Wire.Pkt(1, fake, 0), probeEp);                              // unknown token hello
        var junk = new byte[rnd.Next(0, 600)]; rnd.NextBytes(junk); await atk.SendAsync(junk, probeEp);         // garbage
        await Task.Delay(100);
    }
    await PresenceOnce(m);
    Console.WriteLine($"  wifi-claims-wired with forged pongs: probe={m.Probe} effective={m.Effective} jitter={m.Jitter} loss={m.Loss}");
    if (m.Effective == "wired") { bugs.Add("spoof: forged pongs made a Wi-Fi link verify as wired"); ok = false; }
    if (forgedPings > 0) { bugs.Add($"spoof: server sent {forgedPings} pings to an endpoint that only sent unknown-token hellos"); ok = false; }
    // 4) remote echo: a second endpoint says HELLO with the stolen/shared token and answers instantly (a "wired helper")
    var helper = NewP("spoofhelper", "wired", "anyone", Link.Stable);
    helper.Session = m.Session; helper.StartEcho(probeEp);     // same token, other socket, instant echo
    m.StopEcho();
    await Task.Delay(TimeSpan.FromSeconds(settle));
    await PresenceOnce(m);
    Console.WriteLine($"  same token answered by a stable helper endpoint: probe={m.Probe} effective={m.Effective}");
    if (m.Effective == "wired") bugs.Add("spoof (documented limit): any endpoint holding the token can answer the probes, including one on a different IP than the presence/card server; the Wi-Fi player then counts as wired");
    helper.StopEcho(); stop.Cancel(); await recv;
    // health: server still answers
    var st = await http.GetAsync("status"); Console.WriteLine($"  /status after spoofing: {(int)st.StatusCode}");
    if (!st.IsSuccessStatusCode) ok = false;
    all.Add(m);
    return ok;
}

async Task<bool> Loss()
{
    var a = NewP("loss1", "wired", "anyone", Link.Lossy, loss: 1); var b = NewP("loss5", "wired", "anyone", Link.Lossy, loss: 5);
    var c = NewP("silent", "wired", "anyone", Link.Silent);
    var ps = new List<P> { a, b, c };
    await StartPresence(ps);
    await Task.Delay(TimeSpan.FromSeconds(settle + 4));
    foreach (var p in ps) { await PresenceOnce(p); Console.WriteLine($"  {p.Name,-14} probe={p.Probe,-13} effective={p.Effective,-7} loss={p.Loss}% samples={p.Samples}"); }
    var ok = b.Effective == "unknown" && c.Effective == "unknown";
    if (a.Effective != "wired") Console.WriteLine("  note: 1% loss did not verify (box path adds loss?)");
    StopAll(ps);
    return ok;
}

async Task<bool> Load()
{
    var ps = new List<P>();
    var rnd = new Random(42);
    for (var i = 0; i < nLoad; i++)
    {
        var x = rnd.NextDouble();
        ps.Add(x switch
        {
            < 0.40 => NewP("ld", "wired", "anyone", Link.Stable),
            < 0.60 => NewP("ld", "wifi", "anyone", Link.Wifi),
            < 0.75 => NewP("ld", "wired", "wired-only", Link.Stable),
            < 0.85 => NewP("ld", "wired", "wired-or-unknown", Link.Stable),
            < 0.95 => NewP("ld", "wired", null, Link.None, Kind.OldPresence),
            _ => NewP("ld", "wired", "anyone", Link.Jitter),
        });
    }
    var units = ps.Select(p => new U(p)).ToList();
    return await Run(units, world1, 90);
}

// ---------------- quality (bars / widening) ----------------

async Task<bool> Policy()
{
    // the presence reply carries the policy; /players shows bars + the measured word only (no raw numbers)
    var p = NewP("pol", "wired", "anyone", Link.Delay, delay: 5, minBars: 3);
    p.Visible = O("visible-policy", "0") == "1";   // local only: show this fake on /players to check its bars
    await StartPresence(new List<P> { p });
    var j = await PresenceRaw(p);
    var cf = j?["connFilter"];
    Console.WriteLine($"  connFilter: {cf?.ToJsonString()}");
    var ok = cf?["enabled"]?.GetValue<bool>() == true;
    if (cf?["widenSteps"] is JsonArray ws) widenSteps = ws.Select(x => x!.GetValue<double>()).ToArray();
    else { bugs.Add("policy: no widenSteps in the presence reply"); ok = false; }
    if (cf?["bars"] is null) { bugs.Add("policy: no bars flag in the presence reply"); ok = false; }
    if (j?["connection"]?["minBars"]?.GetValue<int>() != 3) { bugs.Add("policy: minBars not echoed"); ok = false; }
    await Task.Delay(TimeSpan.FromSeconds(settle));
    await PresenceOnce(p);
    Console.WriteLine($"  {p.Name}: bars={p.Bars} rtt={p.Rtt} probe={p.Probe}");
    // a visible probe: /players has no pilot ids and no raw numbers; our fakes are hidden so we only check the shape
    var pl = JsonNode.Parse(await http.GetStringAsync("players"));
    var text = pl!.ToJsonString();
    foreach (var bad in new[] { "jitter", "rttMs", "lossPercent", "spike", "pilotId", "probeSession" })
        if (text.Contains(bad, StringComparison.OrdinalIgnoreCase)) { bugs.Add($"policy: /players contains '{bad}'"); ok = false; }
    var withBars = (pl["players"] as JsonArray)?.Count(r => r?["bars"] is not null) ?? 0;
    Console.WriteLine($"  /players rows: {(pl["players"] as JsonArray)?.Count ?? 0}, with bars: {withBars}");
    if (p.Visible)
    {
        var row = (pl["players"] as JsonArray)?.FirstOrDefault(r => r?["name"]?.ToString() == p.Name);
        Console.WriteLine($"  visible fake row: {row?.ToJsonString()}");
        if (row?["bars"]?.GetValue<int>() != p.Bars || row?["connection"]?.ToString() != "wired") { bugs.Add("policy: /players row lacks the measured bars / connection"); ok = false; }
    }
    StopAll(new List<P> { p });
    return ok && p.Bars >= 1;
}

async Task<bool> BarsScenario()
{
    // 5-bar picky (5 only), 4-bar, 3-bar (100 ms), 2-bar (170 ms), and a 5-only never-widen. Bars filter must be on.
    var a = NewP("b5only", "wired", "anyone", Link.Delay, delay: 2, minBars: 5);
    var b = NewP("b4", "wired", "anyone", Link.Delay, delay: 60);
    var ps = new List<P> { a, b };
    var units = ps.Select(p => new U(p)).ToList();
    var ok = await Run(units, world1, 90, stopEarly: true);
    var first = widenSteps.FirstOrDefault(60);
    // 5-only vs 4 bars: kept apart until the first widening step (5 only -> 4+)
    var t = units[0].HumanPeers > 0 ? units[0].MatchedAt - units[0].EnteredAt : -1;
    Console.WriteLine($"  5-only vs 4 bars matched after {t:0.0}s (first step {first}s)");
    if (t >= 0 && t < first - 1) { bugs.Add($"bars: 5-only matched a 4-bar player after {t:0.0}s, before widening"); ok = false; }
    var c = NewP("b4min4", "wired", "anyone", Link.Delay, delay: 2, minBars: 4);
    var d = NewP("b4b", "wired", "anyone", Link.Delay, delay: 60);
    var u2 = new List<U> { new(c), new(d) };
    var ok2 = await Run(u2, world1, 25);
    if (u2.Any(u => u.HumanPeers == 0)) { bugs.Add($"bars: 4+ vs a 4-bar player did not match (bars {c.Bars} / {d.Bars})"); ok2 = false; }
    return ok && ok2 && a.Bars == 5 && b.Bars == 4;
}

// [2026-11-20 player region] players' own region (or None) on /players, and "same region only" for the whole search
async Task<bool> RegionScenario()
{
    var ok = true;
    var visible = O("visible-region", "0") == "1";   // local only: show these fakes on /players
    var jp = NewP("rjp", "wired", "anyone", Link.Stable); jp.Region = "jp";
    var none = NewP("rnone", "wired", "anyone", Link.Stable); none.Region = "none";
    var unset = NewP("runset", "wired", "anyone", Link.Stable); unset.Region = "";
    var bad = NewP("rbad", "wired", "anyone", Link.Stable); bad.Region = "Atlantis";
    var old = NewP("rold", "wired", "anyone", Link.Stable);   // Region null: field not sent
    var four = new List<P> { jp, none, unset, bad, old };
    foreach (var x in four) x.Visible = visible;
    await StartPresence(four);
    await Task.Delay(TimeSpan.FromSeconds(6));   // /players is cached for cacheSeconds (5 s)
    var pl = JsonNode.Parse(await http.GetStringAsync("players"));
    var server = pl?["region"]?.ToString();
    string RowOf(P x) => (pl!["players"] as JsonArray)?.FirstOrDefault(r => r?["name"]?.ToString() == x.Name)?["region"]?.ToString() ?? "(none)";
    Console.WriteLine($"  server region: {server ?? "(unset)"}");
    if (visible)
    {
        foreach (var x in four) Console.WriteLine($"  {x.Name,-14} sent={(x.Region is null ? "(not sent)" : "\"" + x.Region + "\"")} -> /players region={RowOf(x)}");
        if (RowOf(jp) != "JP") { bugs.Add("region: own pick JP not on /players"); ok = false; }
        if (RowOf(none) != "none") { bugs.Add("region: None not carried as \"none\""); ok = false; }
        foreach (var x in new[] { unset, bad, old })
            if (RowOf(x) != (server ?? "(none)")) { bugs.Add($"region: {x.Name} didn't fall back to the server region"); ok = false; }
    }
    StopAll(four);

    var last = widenSteps.LastOrDefault(120);
    // NA same-only vs JP: stay apart through every widening step
    var a = NewP("rsame", "wired", "anyone", Link.Stable); a.Region = "NA"; a.SameRegion = true;
    var b = NewP("rjp2", "wired", "anyone", Link.Stable); b.Region = "JP";
    var us = new List<U> { new(a), new(b) };
    ok &= await Run(us, world1, (int)last + 20, stopEarly: true);
    var t = us[0].HumanPeers > 0 ? us[0].MatchedAt - us[0].EnteredAt : -1;
    Console.WriteLine($"  same-region NA x JP matched after {t:0.0}s (should stay apart past {last}s)");
    if (t >= 0) { bugs.Add($"region: NA same-only vs JP matched at {t:0.0}s"); ok = false; }
    // NA same-only vs NA and vs None: at once
    foreach (var other in new[] { "NA", "none" })
    {
        var c = NewP("rsame", "wired", "anyone", Link.Stable); c.Region = "NA"; c.SameRegion = true;
        var d = NewP("r" + other.ToLowerInvariant(), "wired", "anyone", Link.Stable); d.Region = other;
        var u2 = new List<U> { new(c), new(d) };
        ok &= await Run(u2, world1, 20);
        var t2 = u2[0].HumanPeers > 0 ? u2[0].MatchedAt - u2[0].EnteredAt : -1;
        Console.WriteLine($"  same-region NA x {other} matched after {t2:0.0}s (expected at once)");
        if (t2 < 0 || t2 > 10) { bugs.Add($"region: NA same-only vs {other} did not match at once"); ok = false; }
    }
    return ok;
}

// [2026-11-20 status] /status follows the real state: a cancelled search stops counting at once, a reported result
// ends "in match", and a card whose presence stops leaves the counts after the presence TTL. Deltas against a baseline
// so real players on a live server don't break it.
async Task<bool> StatusScenario()
{
    var ok = true;
    async Task<JsonNode> St() { await Task.Delay(TimeSpan.FromSeconds(6)); return JsonNode.Parse(await http.GetStringAsync("status"))!; }
    int N(JsonNode j, string k) => j[k]!.GetValue<int>();
    var b0 = await St();
    Console.WriteLine($"  baseline online={N(b0, "online")} searching={N(b0, "searching")} inMatch={N(b0, "inMatch")} region={b0["region"]?.ToString() ?? "(none)"}");
    if (b0["region"] is null) { bugs.Add("status: no region on /status"); ok = false; }

    // 1) a search that is cancelled stops counting at once
    var a = NewP("st-cancel", "wired", "anyone", Link.Stable);
    var ua = new U(a);
    await StartPresence(new List<P> { a });
    await Issue(new List<U> { ua });
    await Enter(ua, 23);   // a 2v2 world: alone it stays searching
    var s1 = await St();
    Console.WriteLine($"  searching: online={N(s1, "online")} searching={N(s1, "searching")}");
    if (N(s1, "searching") < N(b0, "searching") + 1) { bugs.Add("status: a search wasn't counted"); ok = false; }
    await Cancel(ua);
    var s2 = await St();
    Console.WriteLine($"  after cancel: online={N(s2, "online")} searching={N(s2, "searching")} (baseline {N(b0, "online")})");
    if (N(s2, "online") > N(b0, "online")) { bugs.Add("status: a cancelled search still counts as online"); ok = false; }
    StopAll(new List<P> { a });

    // 2) a 1v1 match: in match, then the result is reported -> not in match, still online
    var x = NewP("st-x", "wired", "anyone", Link.Stable); var y = NewP("st-y", "wired", "anyone", Link.Stable);
    var us = new List<U> { new(x), new(y) };
    await StartPresence(new List<P> { x, y });
    await Issue(us);
    foreach (var u in us) await Enter(u, world1);
    for (var i = 0; i < 30 && us.Any(u => u.Room == 0); i++)
    {
        foreach (var u in us.Where(u => u.Room == 0))
        {
            var r = await Mms(new Request { Type = MethodType.CheckMatching, RequestId = "c" + u.Nodes[0], check_matching = new Request.CheckMatching { NodeId = u.Nodes[0], CheckAt = Now() } });
            if (r?.Code == ErrorCode.Success && r.check_matching?.RoomId > 0) u.Room = r.check_matching.RoomId;
        }
        await Task.Delay(1000);
    }
    if (us.Any(u => u.Room == 0)) { bugs.Add("status: the 1v1 didn't match"); ok = false; }
    var m1 = await St();
    Console.WriteLine($"  in match: online={N(m1, "online")} inMatch={N(m1, "inMatch")} matches={N(m1, "matches")}");
    if (N(m1, "inMatch") < N(b0, "inMatch") + 2) { bugs.Add("status: the match wasn't counted"); ok = false; }
    x.MatchesDone = 1; y.MatchesDone = 1;
    await PresenceOnce(x); await PresenceOnce(y);
    var m2 = await St();
    Console.WriteLine($"  result reported: online={N(m2, "online")} inMatch={N(m2, "inMatch")} matches={N(m2, "matches")}");
    if (N(m2, "inMatch") > N(b0, "inMatch")) { bugs.Add("status: still in match after the result was reported"); ok = false; }
    if (N(m2, "online") < N(b0, "online") + 2) { bugs.Add("status: players at the results screen dropped from online"); ok = false; }

    // 3) the cards go out (presence stops): gone after the presence TTL
    StopAll(new List<P> { x, y });
    var ttl = double.Parse(O("presence-ttl", "90"));
    Console.WriteLine($"  cards out: waiting {ttl:0}s (presence TTL) ...");
    await Task.Delay(TimeSpan.FromSeconds(ttl + 2));
    var g = await St();
    Console.WriteLine($"  after TTL: online={N(g, "online")} inMatch={N(g, "inMatch")} (baseline {N(b0, "online")})");
    if (N(g, "online") > N(b0, "online")) { bugs.Add("status: players whose cards went out still count as online"); ok = false; }
    foreach (var u in us) await Cancel(u);
    return ok;
}

async Task<bool> Widen()
{
    // wired-only vs unknown (old presence): match after the first step; wired-only vs wifi: after the last; never-widen: never
    var wo = NewP("wo", "wired", "wired-only", Link.Stable); var old = NewP("old", "wired", null, Link.None, Kind.OldPresence);
    var wo2 = NewP("wo", "wired", "wired-only", Link.Stable); var wf = NewP("wifi", "wifi", "anyone", Link.Wifi);
    var nw = NewP("nw", "wired", "wired-only", Link.Stable, noWiden: true); var wf2 = NewP("wifi", "wifi", "anyone", Link.Wifi);
    var last = widenSteps.Length == 0 ? 0 : widenSteps.Max();
    var ok = true;
    var times = new Dictionary<P, double>();
    foreach (var (x, y) in new[] { (wo, old), (wo2, wf), (nw, wf2) })
    {
        var us = new List<U> { new(x), new(y) };
        ok &= await Run(us, world1, (int)last + 20);
        times[x] = us[0].HumanPeers > 0 ? us[0].MatchedAt - us[0].EnteredAt : -1;
    }
    double T(P p) => times[p];
    Console.WriteLine($"  wired-only x unknown matched after {T(wo):0.0}s (step 1 = {widenSteps.FirstOrDefault()}s)");
    Console.WriteLine($"  wired-only x wifi   matched after {T(wo2):0.0}s (last step = {last}s)");
    Console.WriteLine($"  never-widen x wifi  matched after {T(nw):0.0}s (expected never)");
    if (widenSteps.Length > 0 && !(T(wo) >= widenSteps[0] - 1 && T(wo) < widenSteps[0] + 10)) { bugs.Add($"widen: wired-only x unknown at {T(wo):0.0}s"); ok = false; }
    if (widenSteps.Length > 0 && !(T(wo2) >= last - 1 && T(wo2) < last + 10)) { bugs.Add($"widen: wired-only x wifi at {T(wo2):0.0}s"); ok = false; }
    if (T(nw) >= 0) { bugs.Add("widen: a never-widen wired-only player matched a Wi-Fi player"); ok = false; }
    return ok;
}

async Task<bool> QTeams()
{
    // world 23 duos: picky duo (min 4, members 5 + 5 bars) vs low duo (5 + 3 bars): apart, then together after step 1
    var t1 = new U(NewP("qA", "wired", "anyone", Link.Delay, delay: 2, minBars: 4), NewP("qA", "wired", "anyone", Link.Delay, delay: 2));
    var t2 = new U(NewP("qB", "wired", "anyone", Link.Delay, delay: 2), NewP("qB", "wired", "anyone", Link.Delay, delay: 100));
    var units = new List<U> { t1, t2 };
    var first = widenSteps.FirstOrDefault(60);
    var ok = await Run(units, 23, (int)first + 25);
    var t = t1.HumanPeers > 0 ? t1.MatchedAt - t1.EnteredAt : -1;
    Console.WriteLine($"  min-4 duo x (5+3 bars) duo matched after {t:0.0}s; bars {string.Join(",", t2.Members.Select(m => m.Bars))}");
    if (!(t >= first - 1 && t < first + 15)) { bugs.Add($"qteams: duos matched at {t:0.0}s (expected ~{first}s)"); ok = false; }
    return ok;
}

async Task<JsonNode> PresenceRaw(P p)
{
    await tagBucket.Take();
    var resp = await http.PostAsJsonAsync("tag/presence", new { pilotId = p.Pilot, name = p.Name, hidden = !p.Visible, connection = p.Conn, quality = "unknown", connFilter = p.Filter, probeSession = p.Session, minBars = p.MinBars, noWiden = p.NoWiden, region = p.Region, regionFilter = p.SameRegion ? "same" : "any" });
    return JsonNode.Parse(await resp.Content.ReadAsStringAsync());
}

// ---------------- engine ----------------

async Task<bool> Run(List<U> units, uint world, int timeoutS, bool alreadyPresent = false, U dropMidQueue = null, bool stopEarly = false)
{
    var ps = units.SelectMany(u => u.Members).ToList();
    if (!alreadyPresent) { await StartPresence(ps); await Task.Delay(TimeSpan.FromSeconds(settle)); }
    foreach (var p in ps) await PresenceOnce(p);   // snapshot the server's view right before entering
    foreach (var p in ps) Console.WriteLine($"  {p.Name,-14} {p.Conn ?? "-",-7} {p.Filter ?? "(old)",-17} link={p.Link,-6} -> probe={p.Probe,-13} effective={p.Effective,-7} pref={p.Pref,-16} j={p.Jitter} s={p.Spike} loss={p.Loss}");
    if (units.Any(u => u.Nodes.Count == 0)) await Issue(units);
    var sw = Stopwatch.StartNew();
    foreach (var u in units) { await Enter(u, world); u.EnteredAt = sw.Elapsed.TotalSeconds; }
    var byNode = units.SelectMany(u => u.Nodes.Select(n => (n, u))).ToDictionary(x => x.n, x => x.u);
    var rooms = new Dictionary<uint, List<uint>>();
    while (sw.Elapsed.TotalSeconds < timeoutS && units.Any(u => u.Room == 0 && u != dropMidQueue))
    {
        foreach (var u in units.Where(u => u.Room == 0))
        {
            if (u == dropMidQueue && sw.Elapsed.TotalSeconds > 2) { foreach (var p in u.Members) p.StopEcho(); continue; }
            var r = await Mms(new Request { Type = MethodType.CheckMatching, RequestId = "c" + u.Nodes[0], check_matching = new Request.CheckMatching { NodeId = u.Nodes[0], CheckAt = Now() } });
            if (r is null) continue;
            if (r.Code == ErrorCode.Success && r.check_matching?.RoomId > 0)
            {
                u.Room = r.check_matching.RoomId; u.MatchedAt = sw.Elapsed.TotalSeconds;
                rooms[u.Room] = r.check_matching.Clients.Select(c => c.Client.NodeId).ToList();
            }
            else if (r.Code != ErrorCode.Success && u != dropMidQueue) { Console.WriteLine($"  {u.Label}: check {r.Code} (stops searching; the game would re-enter)"); u.Room = uint.MaxValue; }
        }
        await Task.Delay(units.Count > 20 ? 200 : 1000);
    }
    var ok = true;
    Console.WriteLine($"  rooms ({rooms.Count}):");
    foreach (var (id, nodes) in rooms)
    {
        var us = nodes.Select(n => byNode.GetValueOrDefault(n)).Where(x => x != null).Distinct().ToList();
        foreach (var u in us) u.HumanPeers = us.Count - 1;
        var bad = new List<string>();
        for (var i = 0; i < us.Count; i++) for (var j = i + 1; j < us.Count; j++)
            if (!Rules.PairAllowed(us[i].Conn(), us[j].Conn()) && !Rules.Widened(us[i], us[j], widenSteps)) bad.Add($"{us[i].Label}x{us[j].Label}");
            else if (!Rules.BarsOk(us[i], us[j], widenSteps)) bad.Add($"{us[i].Label}x{us[j].Label}(bars)");
        var foreign = nodes.Count(n => !byNode.ContainsKey(n));
        Console.WriteLine($"    room {id}: {string.Join(" vs ", us.Select(u => $"{u.Label}[{u.Conn().Kind}/{u.Conn().Pref}]"))}{(foreign > 0 ? $" +{foreign} non-sim/CPU" : "")}{(bad.Count > 0 ? "  VIOLATION " + string.Join(",", bad) : "")}");
        if (bad.Count > 0) { ok = false; bugs.Add($"filter violation in room {id}: {string.Join(",", bad)}"); }
        if (foreign > 0 && nodes.Any(n => !byNode.ContainsKey(n) && n < 4000000000)) Console.WriteLine("    (note: room includes a node not created by this sim)");
    }
    // unmatched units: was an allowed human opponent available (also unmatched / CPU-roomed)?
    var lonely = units.Where(u => u != dropMidQueue && (u.Room == 0 || u.Room == uint.MaxValue || u.HumanPeers == 0)).ToList();
    foreach (var u in lonely)
    {
        var could = lonely.Where(v => v != u && Rules.PairAllowed(u.Conn(), v.Conn())).Select(v => v.Label).ToList();
        Console.WriteLine($"  no human opponent: {u.Label} [{u.Conn().Kind}/{u.Conn().Pref}]{(u.Room == uint.MaxValue ? " (server ended the search, e.g. team vs CPU)" : u.Room > 0 ? " (got a solo/CPU room)" : "")}{(could.Count > 0 ? " — compatible but also alone: " + string.Join(",", could.Take(5)) : "")}");
    }
    var matched = units.Where(u => u.HumanPeers > 0).ToList();
    if (matched.Count > 0) Console.WriteLine($"  matched {matched.Count}/{units.Count} units, time to room p50 {Pct(matched.Select(u => u.MatchedAt - u.EnteredAt), 0.5):0.0}s p95 {Pct(matched.Select(u => u.MatchedAt - u.EnteredAt), 0.95):0.0}s");
    if (dropMidQueue != null)
    {
        await Task.Delay(TimeSpan.FromSeconds(25));
        var r = await Mms(new Request { Type = MethodType.CheckMatching, RequestId = "d", check_matching = new Request.CheckMatching { NodeId = dropMidQueue.Nodes[0], CheckAt = Now() } });
        Console.WriteLine($"  dropped-out unit after 25 s silence: check -> {r?.Code} room={r?.check_matching?.RoomId}");
        if (r?.Code == ErrorCode.Success && r.check_matching?.RoomId > 0 && dropMidQueue.Room == 0) { bugs.Add("rejoin: a cab that went silent mid-queue was still placed in a room"); ok = false; }
    }
    foreach (var u in units) await Cancel(u);
    StopAll(ps);
    return ok;
}

double Pct(IEnumerable<double> xs, double q) { var s = xs.OrderBy(x => x).ToList(); return s.Count == 0 ? 0 : s[(int)Math.Min(s.Count - 1, Math.Round(q * (s.Count - 1)))]; }

async Task StartPresence(List<P> ps)
{
    foreach (var p in ps)
    {
        all.Add(p);
        if (p.Kind == Kind.NoPresence) continue;
        await PresenceOnce(p);
        if (p.Kind == Kind.New && p.Link != Link.None && p.Session != null) p.StartEcho(probeEp);
        else if (p.Kind == Kind.New && p.Session == null) Console.WriteLine($"  {p.Name}: no probe session in the presence reply (filter off?)");
        p.Refresh = Task.Run(async () => { while (!p.Stop.IsCancellationRequested) { try { await Task.Delay(30000, p.Stop.Token); await PresenceOnce(p); } catch { break; } } });
    }
}

async Task PresenceOnce(P p)
{
    if (p.Kind == Kind.NoPresence) return;
    object body = p.Kind == Kind.OldPresence
        ? new { pilotId = p.Pilot, name = p.Name, hidden = true, connection = p.Conn, quality = "unknown" }
        : new { pilotId = p.Pilot, name = p.Name, hidden = !p.Visible, connection = p.Conn, quality = "unknown", connFilter = p.Filter, probeSession = p.Session, minBars = p.MinBars, noWiden = p.NoWiden, region = p.Region, regionFilter = p.SameRegion ? "same" : "any", matchesDone = p.MatchesDone };
    for (var attempt = 0; attempt < 4; attempt++)
    {
        await tagBucket.Take();
        try
        {
            var resp = await http.PostAsJsonAsync("tag/presence", body);
            if ((int)resp.StatusCode == 429) { Interlocked.Increment(ref http429); await Task.Delay(5000); continue; }
            if (!resp.IsSuccessStatusCode) { Interlocked.Increment(ref httpErr); Console.WriteLine($"  presence {p.Name}: HTTP {(int)resp.StatusCode}"); return; }
            var j = JsonNode.Parse(await resp.Content.ReadAsStringAsync());
            if (p.Kind == Kind.New) p.Session = j?["probe"]?["session"]?.GetValue<string>() ?? p.Session;
            // like the Client: the probe port comes from the presence reply (--probe-port is only the fallback)
            if (j?["probe"]?["port"] is JsonValue pv && pv.TryGetValue<int>(out var pp) && pp > 0 && pp != probeEp.Port) { probeEp = new IPEndPoint(probeEp.Address, pp); Console.WriteLine($"  probe port from presence reply: {pp}"); }
            if (j?["connFilter"]?["widenSteps"] is JsonArray wsa) widenSteps = wsa.Select(x => x!.GetValue<double>()).ToArray();
            var c = j?["connection"];
            p.Effective = c?["effective"]?.ToString() ?? "unknown"; p.Pref = c?["pref"]?.ToString() ?? "anyone"; p.Probe = c?["probe"]?.ToString() ?? "-";
            p.Jitter = c?["jitterMs"]?.ToString(); p.Spike = c?["spikeMs"]?.ToString(); p.Loss = c?["lossPercent"]?.ToString(); p.Samples = c?["samples"]?.ToString();
            p.Rtt = c?["rttMs"]?.ToString(); p.Bars = c?["bars"] is JsonValue bv && bv.TryGetValue<int>(out var bi) ? bi : 0;
            return;
        }
        catch (Exception ex) { Interlocked.Increment(ref httpErr); Console.WriteLine($"  presence {p.Name}: {ex.GetType().Name}"); return; }
    }
}

async Task Issue(List<U> units)
{
    foreach (var u in units)
    {
        u.Nodes.Clear();
        foreach (var p in u.Members)
        {
            var r = await Mms(new Request { Type = MethodType.IssueNodeId, RequestId = "i" + p.Pilot, issue_node_id = new Request.IssueNodeId { PcbSerial = "SIMCF" + p.Pilot, LocId = "SIMCF" + p.Pilot, IssueAt = Now() } });
            u.Nodes.Add(r.issue_node_id.NodeIds[0]);
        }
    }
}

Client Cl(uint node, P p)
{
    var cl = new Client { NodeId = node, PcbSerial = "SIMCF" + p.Pilot, LocId = "SIMCF" + p.Pilot, PrefCode = 13, NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent };
    cl.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
    return cl;
}

async Task Enter(U u, uint world)
{
    u.ApplyId++;
    var lead = u.Members[0];
    var pl = new Player { BanapassportAmId = lead.Pilot };
    pl.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
    pl.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
    var e = new Request.EntryMatching { ApplyId = u.ApplyId, Myclient = Cl(u.Nodes[0], lead), Myplayer = pl, MatchingTimeout = 120, EntryAt = Now(), World = new World { MuchaGameId = "SBZ1", Version = 1, WorldId = world } };
    for (var i = 1; i < u.Members.Count; i++)
        e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(u.Nodes[i], u.Members[i]), Player = new Player { BanapassportAmId = u.Members[i].Pilot } });
    var r = await Mms(new Request { Type = MethodType.EntryMatching, RequestId = "e" + u.Nodes[0], entry_matching = e });
    if (r?.Code != ErrorCode.Success) Console.WriteLine($"  {u.Label}: entry {r?.Code}");
}

async Task Cancel(U u)
{
    foreach (var n in u.Nodes.Take(1))
        await Mms(new Request { Type = MethodType.CancelMatching, RequestId = "x" + n, cancel_matching = new Request.CancelMatching { NodeId = n, ApplyId = u.ApplyId, CancelAt = Now() } });
}

async Task<Response> Mms(Request req)
{
    using var ms = new MemoryStream();
    Serializer.Serialize(ms, req);
    for (var attempt = 0; attempt < 4; attempt++)
    {
        await matchBucket.Take();
        try
        {
            using var content = new ByteArrayContent(ms.ToArray());
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/protobuf");
            using var resp = await http.PostAsync("match", content);
            if ((int)resp.StatusCode == 429) { Interlocked.Increment(ref http429); await Task.Delay(5000); continue; }
            if (!resp.IsSuccessStatusCode) { Interlocked.Increment(ref httpErr); return null; }
            return Serializer.Deserialize<Response>(await resp.Content.ReadAsStreamAsync());
        }
        catch (Exception) { Interlocked.Increment(ref httpErr); return null; }
    }
    return null;
}

void StopAll(List<P> ps) { foreach (var p in ps) { p.Stop.Cancel(); p.StopEcho(); } }

static byte[] RandomTok(Random r) { var t = new byte[16]; r.NextBytes(t); return t; }

enum Link { Stable, Jitter, Wifi, Lossy, Silent, None, Delay }
enum Kind { New, OldPresence, NoPresence }

sealed class P
{
    public string Name, Conn, Filter, Session, Effective = "unknown", Pref = "anyone", Probe = "-", Jitter, Spike, Loss, Samples;
    public uint Pilot; public Link Link; public Kind Kind; public int JitterMs; public double LossPct;
    public int DelayMs, MinBars, Bars; public bool NoWiden, Visible; public string Rtt;
    public string Region; public bool SameRegion;
    public int MatchesDone;   // [2026-11-20 status] online results "saved" (rising = the match ended)   // [2026-11-20 player region] null = old Client (field not sent)
    public CancellationTokenSource Stop = new();
    public Task Refresh;
    private CancellationTokenSource _echo; private UdpClient _udp; private IPEndPoint _to;
    public void StartEcho(IPEndPoint to)
    {
        _to = to; _echo = new CancellationTokenSource(); var ct = _echo.Token;
        _udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)); var udp = _udp;
        var token = Convert.FromHexString(Session);
        var rnd = new Random((int)Pilot);
        _ = Task.Run(async () => { while (!ct.IsCancellationRequested) { try { await udp.SendAsync(Wire.Pkt(1, token, 0), to, ct); await Task.Delay(2000, ct); } catch { break; } } });
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult r;
                try { r = await udp.ReceiveAsync(ct); } catch { break; }
                if (r.Buffer.Length != 25 || r.Buffer[4] != 2 || Link == Link.Silent) continue;
                var nonce = BinaryPrimitives.ReadUInt32BigEndian(r.Buffer.AsSpan(21));
                int delay; bool drop;
                lock (rnd)
                {
                    delay = Link switch { Link.Jitter => rnd.Next(0, JitterMs), Link.Wifi => rnd.Next(0, 80), Link.Delay => DelayMs, _ => 0 };
                    drop = (Link == Link.Wifi && rnd.NextDouble() < 0.05) || (Link == Link.Lossy && rnd.NextDouble() < LossPct / 100);
                }
                if (drop) continue;
                var pong = Wire.Pkt(3, token, nonce);
                if (delay == 0) { try { await udp.SendAsync(pong, to); } catch { } }
                else _ = Task.Run(async () => { await Task.Delay(delay); try { await udp.SendAsync(pong, to); } catch { } });
            }
        });
    }
    public void StopEcho() { try { _echo?.Cancel(); _udp?.Dispose(); } catch { } _echo = null; _udp = null; }
    public void Rebind() { if (_to is null) return; StopEcho(); StartEcho(_to); }
}

sealed class U
{
    public U(params P[] m) { Members = m.ToList(); }
    public List<P> Members; public List<uint> Nodes = new(); public uint Room, ApplyId; public int HumanPeers; public double EnteredAt, MatchedAt;
    public string Label => string.Join("+", Members.Select(m => m.Name));
    public (int Kind, int Pref) Conn() => Rules.Combine(Members.Select(m => (Rules.Kind(m.Effective), Rules.Pref(m.Pref))));
}

static class Rules
{
    // mirrors ServerInfinite.Matchmaking.ConnectionFilter: kind wifi 0 < unknown 1 < wired 2; pref anyone 0 < w-o-u 1 < wired-only 2
    public static int Kind(string s) => s == "wired" ? 2 : s == "wifi" ? 0 : 1;
    public static int Pref(string s) => s == "wired-only" ? 2 : s == "wired-or-unknown" ? 1 : 0;
    static bool Allows(int pref, int kind) => pref switch { 1 => kind != 0, 2 => kind == 2, _ => true };
    public static bool PairAllowed((int Kind, int Pref) a, (int Kind, int Pref) b) => Allows(a.Pref, b.Kind) && Allows(b.Pref, a.Kind);
    public static (int, int) Combine(IEnumerable<(int Kind, int Pref)> ms) { int k = 2, p = 0; foreach (var m in ms) { k = Math.Min(k, m.Kind); p = Math.Max(p, m.Pref); } return (k, p); }
    public static int Level(U u, double[] steps) => steps.Count(s => u.MatchedAt - u.EnteredAt >= s - 0.5);
    // a pair the plain rule refuses is fine once both sides' filters widened enough (approximation: last step drops all)
    public static bool Widened(U a, U b, double[] steps)
    {
        if (steps.Length == 0) return false;
        // [2026-11-22 batch] never widen keeps bars only; the type widens for everyone (no strictWired here). Same region only never widens.
        bool Dropped(U u) => Level(u, steps) >= steps.Length;
        int WPref(U u) => u.Members.Max(m => Math.Max(0, Pref(m.Pref) - Level(u, steps)));
        static bool Allows(int pref, int kind) => pref switch { 1 => kind != 0, 2 => kind == 2, _ => true };
        return Dropped(a) && Dropped(b) || Allows(WPref(a), b.Conn().Kind) && Allows(WPref(b), a.Conn().Kind);
    }
    public static bool BarsOk(U a, U b, double[] steps)
    {
        int Min(U u) => u.Members.Max(m => { var l = m.NoWiden ? 0 : Level(u, steps); if (steps.Length > 0 && l >= steps.Length) return 0; var x = m.MinBars <= 0 ? 0 : Math.Max(1, m.MinBars - l); return x == 1 ? 0 : x; });
        int Bars(U u) => u.Members.Min(m => m.Bars);
        return (Min(a) == 0 || Bars(b) >= Min(a)) && (Min(b) == 0 || Bars(a) >= Min(b));
    }
}

sealed class Bucket(double rps, double burst)
{
    private double _tokens = burst; private readonly Stopwatch _sw = Stopwatch.StartNew(); private double _last; private readonly SemaphoreSlim _g = new(1, 1);
    public async Task Take()
    {
        await _g.WaitAsync();
        try
        {
            while (true)
            {
                var t = _sw.Elapsed.TotalSeconds; _tokens = Math.Min(burst, _tokens + (t - _last) * rps); _last = t;
                if (_tokens >= 1) { _tokens -= 1; return; }
                await Task.Delay(TimeSpan.FromSeconds((1 - _tokens) / rps));
            }
        }
        finally { _g.Release(); }
    }
}

static class Wire { public static byte[] Pkt(byte type, byte[] token, uint nonce) { var b = new byte[25]; "XLP1"u8.CopyTo(b); b[4] = type; token.CopyTo(b, 5); BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(21), nonce); return b; } }
