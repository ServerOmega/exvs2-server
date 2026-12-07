// [exvs2-lobbies 2026-11-20] Federation F2/F3 multi-server simulation (docs/FEDERATION.md 13.9).
// Everything runs on 127.0.0.1 from a scratch run directory: 3 masters (2 new, 1 old build), 3 new matchmakers
// (LA / FR / SG) + 1 old-build matchmaker, TCP delay proxies between every pair of matchmakers (LA<->FR 75 ms each
// way, like the real link), and fake cabinets that do presence + UDP probe echo + IssueNodeId / EntryMatching /
// CheckMatching like a game cab. Nothing touches a live server.
//   dotnet run -c Release -- [--bin /workspace/build/fed-sim] [--scenarios all|a,b,..] [--n 150] [--cross-after 8] [--keep 1]
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using nue.protocol.mms;

var opt = new Dictionary<string, string>();
for (var i = 0; i + 1 < args.Length; i += 2) opt[args[i].TrimStart('-')] = args[i + 1];
string O(string k, string d) => opt.TryGetValue(k, out var v) ? v : d;
var bin = O("bin", "/workspace/build/fed-sim");
var runDir = O("run", Path.Combine(bin, "run"));
var crossAfter = double.Parse(O("cross-after", "8"));
var loadN = int.Parse(O("n", "150"));
var steps = new[] { 30.0, 60.0 };   // shorter than production (60/120) so the sim runs in minutes; the unit tests use 60/120
var only = O("scenarios", "all");
var clock = Stopwatch.StartNew();
var checks = new List<(string Scen, string Name, bool Ok, string Detail)>();
var findings = new List<string>();
var scen = "setup";
void Check(string name, bool ok, string detail = "")
{
    checks.Add((scen, name, ok, detail));
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? " - " + detail : "")}");
}

// ---------------- topology ----------------
var m1 = new Mst { Name = "m1", Kind = "new", Port = 28500, Bin = Path.Combine(bin, "master") };
var m0 = new Mst { Name = "m0-old", Kind = "old", Port = 28501, Bin = Path.Combine(bin, "master-old") };
var m2 = new Mst { Name = "m2", Kind = "new", Port = 28502, Bin = Path.Combine(bin, "master") };
var masters = new[] { m1, m0, m2 };
var la = new Srv { Name = "LA", Kind = "new", Region = "NA", Port = 28510, Probe = 28511, Block = 101, Bin = Path.Combine(bin, "server-new") };
var fr = new Srv { Name = "FR", Kind = "new", Region = "EU", Port = 28520, Probe = 28521, Block = 202, Bin = Path.Combine(bin, "server-new") };
var sg = new Srv { Name = "SG", Kind = "new", Region = "SEA", Port = 28530, Probe = 28531, Block = 303, Bin = Path.Combine(bin, "server-new") };
var old = new Srv { Name = "OLD", Kind = "old", Region = "NA", Port = 28540, Probe = 28541, Block = 404, Bin = Path.Combine(bin, "server-old") };
var servers = new[] { la, fr, sg, old };
var news = new[] { la, fr, sg };
int Idx(Srv s) => Array.IndexOf(servers, s) + 1;
var delays = new Dictionary<(Srv, Srv), int> { [(la, fr)] = 75, [(la, sg)] = 85, [(fr, sg)] = 80, [(la, old)] = 5 };
var proxies = new Dictionary<(Srv From, Srv To), DelayProxy>();
var oldPeerKey = FedKey.Create();
var nextPilot = new Dictionary<Srv, uint>();   // an id the operator typed for a peer that still runs the old build

Console.WriteLine($"federation sim: run dir {runDir}, cross-after {crossAfter}s, widen steps {string.Join("/", steps)}s");
var exit = 1;
try
{
    await Setup();
    var all = new (string Name, Func<Task> Run)[]
    {
        ("topology", Topology), ("singles", Singles), ("localfirst", LocalFirst), ("tag", TagAndTeams), ("rooms", Rooms), ("filters", Filters),
        ("bars", Bars), ("regions", Regions), ("oldclient", OldClient), ("oldserver", OldServer), ("peerdrop", PeerDrop),
        ("masterdown", MasterDown), ("race", Race), ("load", Load),
    };
    foreach (var (name, run) in all)
    {
        if (only != "all" && !only.Split(',').Contains(name)) continue;
        scen = name;
        Console.WriteLine($"\n===== {name} (t={clock.Elapsed.TotalSeconds:0}s) =====");
        try { await run(); }
        catch (Exception ex) { Check("scenario ran", false, ex.GetType().Name + ": " + ex.Message); }
    }
    exit = checks.All(c => c.Ok) ? 0 : 1;
}
finally
{
    Console.WriteLine("\n===== summary =====");
    foreach (var g in checks.GroupBy(c => c.Scen))
        Console.WriteLine($"  {g.Key,-11} {g.Count(c => c.Ok),3} pass {g.Count(c => !c.Ok),3} fail{(g.Any(c => !c.Ok) ? "   <- " + string.Join("; ", g.Where(c => !c.Ok).Select(c => c.Name)) : "")}");
    Console.WriteLine($"  TOTAL       {checks.Count(c => c.Ok),3} pass {checks.Count(c => !c.Ok),3} fail   (http errors seen by cabs: {Mms.HttpErrors})");
    foreach (var f in findings) Console.WriteLine("  FINDING: " + f);
    foreach (var p in proxies.Values) p.Stop();
    if (O("keep", "0") != "1") Procs.KillAll();
}
return exit;

// =====================================================================================================
async Task Setup()
{
    Procs.KillAll();
    if (Directory.Exists(runDir)) Directory.Delete(runDir, true);
    Directory.CreateDirectory(runDir);
    foreach (var m in masters)
    {
        m.Dir = Path.Combine(runDir, m.Name);
        Procs.CloneBuild(m.Bin, m.Dir);
        var settings = JsonNode.Parse(Configs.MasterSettings(m.Port, Path.Combine(m.Dir, "data")))!;
        if (m == m2) { settings["Master"]!["GossipPeers"] = new JsonArray(m1.Url); settings["Master"]!["GossipEverySeconds"] = 5; }
        Procs.WriteFresh(Path.Combine(m.Dir, "appsettings.json"), settings.ToJsonString());
    }
    foreach (var s in servers)
    {
        s.Dir = Path.Combine(runDir, s.Name);
        Procs.CloneBuild(s.Bin, s.Dir);
        s.Http = Mms.ClientFor(s.Url);
        if (s.Kind == "new")
        {
            s.Key = FedKey.Create();
            Procs.WriteFresh(Path.Combine(s.Dir, "Data", "federation", "identity.key"), Convert.ToBase64String(s.Key.ExportPkcs8()));
        }
    }
    // a delay proxy for every direction between matchmakers (each server reaches each peer through its own link)
    foreach (var ((a, b), d) in delays)
    {
        proxies[(a, b)] = new DelayProxy($"{a.Name}->{b.Name}", 28600 + Idx(a) * 10 + Idx(b), b.Port, d);
        proxies[(b, a)] = new DelayProxy($"{b.Name}->{a.Name}", 28600 + Idx(b) * 10 + Idx(a), a.Port, d);
    }
    // master credentials (issued with each master's own CLI, like an operator would)
    foreach (var s in servers)
        Procs.Run("dotnet", $"\"{Path.Combine(m1.Dir, "Exvs2MasterServer.dll")}\" keys add {s.Name} --out \"{Path.Combine(s.Dir, "master_server.key")}\"", m1.Dir);
    Procs.Run("dotnet", $"\"{Path.Combine(m0.Dir, "Exvs2MasterServer.dll")}\" keys add LA --out \"{Path.Combine(la.Dir, "master_server.1.key")}\"", m0.Dir);
    foreach (var s in servers) WriteServerConfig(s);
    foreach (var m in masters) StartMaster(m);
    foreach (var m in masters) await Procs.WaitHttp(m.Url + "/api/v1/servers");
    foreach (var s in servers) StartServer(s);
    foreach (var s in servers) await Procs.WaitHttp(s.Url + "/status", 90);
    Console.WriteLine("  up: " + string.Join(", ", servers.Select(s => $"{s.Name}={s.Id}")) + $"; masters {string.Join(",", masters.Select(m => m.Url))}");
    var host = news.OrderBy(s => s.Id, StringComparer.Ordinal).First();
    Console.WriteLine($"  lowest server id (hosts with everyone it can reach): {host.Name}");
}

void WriteServerConfig(Srv s)
{
    JsonObject Peer(Srv p, bool withUrl) => new()
    {
        ["ServerId"] = p.Id, ["Name"] = p.Name, ["Url"] = withUrl ? proxies[(s, p)].Url : "", ["Enabled"] = true,
    };
    JsonObject fed = null;
    if (s.Kind == "new")
    {
        var peers = new JsonArray();
        foreach (var p in news.Where(p => p != s))
            peers.Add(Peer(p, withUrl: !(s == fr && p == la)));   // FR knows LA only by id: the endpoint comes from a master
        if (s == la) peers.Add(new JsonObject { ["ServerId"] = oldPeerKey.ServerId, ["Name"] = "OLD", ["Url"] = proxies[(la, old)].Url });
        fed = new JsonObject
        {
            ["Enabled"] = true, ["SharedQueues"] = true, ["Name"] = "SIM " + s.Name, ["AllowHttpPeers"] = true,
            // the endpoint other servers learn from the descriptor: FR reaches LA through its own delayed link
            ["PublicUrl"] = s == la ? proxies[(fr, la)].Url : s.Url,
            ["CrossServerAfterSeconds"] = crossAfter, ["PushIntervalMs"] = 1000, ["Peers"] = peers,
            // [2026-11-23 room federation] shared rooms (the default) + the signed match log, so the rooms scenario can
            // check that result claims land once on the room's host
            ["SharedRooms"] = true, ["MatchLog"] = new JsonObject { ["Enabled"] = true },
        };
    }
    var master = new JsonObject
    {
        ["Enabled"] = true, ["Url"] = m1.Url, ["KeyFile"] = "master_server.key", ["PublicName"] = "SIM " + s.Name, ["Region"] = s.Region,
        ["PublicEndpoint"] = s.Url, ["Listed"] = true, ["HeartbeatSeconds"] = 30,
    };
    if (s == la) { master["Urls"] = new JsonArray(m0.Url); master["KeyFiles"] = new JsonArray("master_server.1.key"); }
    var json = Configs.ServerJson(s.Bin, s, crossAfter, steps, fed, master);
    Procs.WriteFresh(Path.Combine(s.Dir, "Configurations", "server.json"), json.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    Procs.WriteFresh(Path.Combine(s.Dir, "Configurations", "kestrel.json"), Configs.Kestrel(s.Port));
}

void StartMaster(Mst m) => m.Proc = Procs.Start(m.Dir, "Exvs2MasterServer.dll", "stdout.log");
void StartServer(Srv s) => s.Proc = Procs.Start(s.Dir, "Server-Infinite.dll", "stdout.log");

async Task<JsonObject> FedStatus(Srv s)
{
    try { return JsonNode.Parse(await s.Http.GetStringAsync("fed/v1/status"))!.AsObject(); } catch { return null; }
}

JsonObject PeerOf(JsonObject st, Srv p) =>
    (st?["peers"] as JsonArray)?.Select(x => x!.AsObject()).FirstOrDefault(x => (string)x["serverId"] == (p == old ? oldPeerKey.ServerId : p.Id));

async Task<bool> WaitFor(Func<Task<bool>> cond, double timeoutS, int pollMs = 500)
{
    var sw = Stopwatch.StartNew();
    while (sw.Elapsed.TotalSeconds < timeoutS) { if (await cond()) return true; await Task.Delay(pollMs); }
    return await cond();
}

async Task<bool> PeersUp(Srv a, Srv b)
{
    var x = PeerOf(await FedStatus(a), b);
    var y = PeerOf(await FedStatus(b), a);
    return x?["up"]?.GetValue<bool>() == true && y?["up"]?.GetValue<bool>() == true &&
           x["compatible"]?.GetValue<bool>() == true && y["compatible"]?.GetValue<bool>() == true;
}

async Task<bool> MeshUp() { foreach (var a in news) foreach (var b in news) if (a != b && !await PeersUp(a, b)) return false; return true; }

// ---------------- cabs ----------------
Cab NewCab(Srv s, string tag, string conn = "wired", string filter = "anyone", int minBars = 0, bool noWiden = false, string region = null,
    bool same = false, Link link = Link.Stable, int delay = 20, uint world = 20, bool noPresence = false, uint pilot = 0)
{
    if (!nextPilot.ContainsKey(s)) nextPilot[s] = (uint)s.Block * 1_000_000u + 500_000u;
    var p = pilot != 0 ? pilot : ++nextPilot[s];
    return new Cab
    {
        S = s, Pilot = p, Name = $"SIM-{tag}-{p % 10000}", Conn = conn, Filter = filter, MinBars = minBars, NoWiden = noWiden,
        Region = region, SameRegion = same, Link = link, DelayMs = delay, World = world, NoPresence = noPresence,
    };
}

async Task Prepare(List<Cab> cabs, double settle = 6)
{
    await Mms.StartPresence(cabs);
    await Task.WhenAll(cabs.Select(async c => { if (c.Node == 0 && !await Mms.Issue(c)) Console.WriteLine($"  {c.Label}: IssueNodeId failed"); }));
    if (cabs.Any(c => !c.NoPresence)) await Task.Delay(TimeSpan.FromSeconds(settle));
    foreach (var c in cabs) await Mms.Presence(c);   // the server's view right before entering
}

async Task Enter(IEnumerable<Cab> cabs)
{
    foreach (var c in cabs)
    {
        var code = await Mms.Enter(c, clock);
        if (code != ErrorCode.Success) Console.WriteLine($"  {c.Label}: entry {code?.ToString() ?? "no answer"}");
    }
}

async Task Poll(List<Cab> cabs, double untilS, Func<bool> stop = null)
{
    var end = clock.Elapsed.TotalSeconds + untilS;
    while (clock.Elapsed.TotalSeconds < end)
    {
        var open = cabs.Where(c => !c.Done && c.EnterT >= 0).ToList();
        if (open.Count == 0 && (stop == null || cabs.All(c => c.EnterT >= 0))) break;   // (cabs may still be entering, e.g. the load round)
        if (stop?.Invoke() == true) break;
        await Task.WhenAll(open.Select(c => Mms.Check(c, clock)));
        await Task.Delay(cabs.Count > 40 ? 700 : 400);
    }
}

async Task Finish(List<Cab> cabs)
{
    await Task.WhenAll(cabs.Select(Mms.Cancel));
    foreach (var c in cabs) { c.Stop.Cancel(); c.StopEcho(); }
}

void Describe(List<Cab> cabs)
{
    foreach (var c in cabs)
        Console.WriteLine($"    {c.Label,-22} w{c.World} {c.Effective,-7} {c.Pref,-16} bars={c.Bars} min={c.MinBars} rg={c.Region ?? "-"}{(c.SameRegion ? "*" : "")}" +
                          $"{(c.NoWiden ? " never-widen" : "")} node={c.Node} -> {(c.Room == 0 ? (c.Done ? c.LastCode.ToString() : "searching") : $"room {c.Room}{(c.Cross ? " (cross)" : "")} after {c.Waited:0.0}s")}");
}

/// <summary>Invariants over every room the cabs saw: no node in two rooms, every member sees the same room and roster,
/// node ids unique across servers, filter / region rules hold. Returns the number of violations.</summary>
int RoomInvariants(List<Cab> cabs, bool rules = true)
{
    var v = new List<string>();
    var byNode = new Dictionary<uint, Cab>();
    foreach (var c in cabs.Where(c => c.Node != 0))
        if (!byNode.TryAdd(c.Node, c)) v.Add($"node id {c.Node} issued to {byNode[c.Node].Label} and {c.Label}");
    foreach (var c in cabs.Where(c => c.Room != 0))
    {
        foreach (var n in c.RoomNodes)
        {
            if (!byNode.TryGetValue(n, out var o) || o == c) continue;
            if (o.Room != c.Room) v.Add($"{c.Label} is in room {c.Room} with {o.Label}, which has {(o.Room == 0 ? "no room" : "room " + o.Room)} (partial / duplicate room)");
            else if (!o.RoomNodes.SequenceEqual(c.RoomNodes) || !o.RoomGroups.SequenceEqual(c.RoomGroups)) v.Add($"{c.Label} and {o.Label}: same room {c.Room}, different rosters");
            else if (rules && o.Pilot > c.Pilot && o.World != 5)
            {
                // the same team (group) is never filtered against itself in team worlds; check opponents only
                var gi = c.RoomGroups[c.RoomNodes.IndexOf(c.Node)];
                var go = c.RoomGroups[c.RoomNodes.IndexOf(o.Node)];
                if (gi != go || c.World == 20)
                {
                    if (!Rules.PairOk(c, o, steps)) v.Add($"filter: {c.Label}[{c.Effective}/{c.Pref}{(c.NoWiden ? "/nw" : "")}] x {o.Label}[{o.Effective}/{o.Pref}] at {c.Waited:0}s/{o.Waited:0}s");
                    if (!Rules.RegionOk(c, o, steps)) v.Add($"region: {c.Label}[{c.Region}{(c.SameRegion ? "*" : "")}] x {o.Label}[{o.Region}{(o.SameRegion ? "*" : "")}] at {c.Waited:0}s/{o.Waited:0}s");
                }
            }
        }
        if (c.RoomNodes.Count(n => n == c.Node) != 1) v.Add($"{c.Label} appears {c.RoomNodes.Count(n => n == c.Node)}x in its own room");
        if (c.RoomNodes.Distinct().Count() != c.RoomNodes.Count) v.Add($"room {c.Room}: a node id twice");
    }
    foreach (var x in v.Distinct().Take(15)) Console.WriteLine("    VIOLATION " + x);
    return v.Distinct().Count();
}

// =====================================================================================================
async Task Topology()
{
    var mesh = await WaitFor(MeshUp, 60);
    Check("LA, FR, SG see each other up + compatible (signed /tickets both ways)", mesh);
    var st = await FedStatus(la);
    var hop = PeerOf(st, fr)?["hopRttMs"]?.GetValue<double>() ?? -1;
    Check("LA->FR hop RTT measured through the 75 ms/way link", hop is >= 145 and < 260, $"{hop} ms");
    var fst = await FedStatus(fr);
    Check("FR found LA's endpoint through the master (FR's config has LA's id only)", PeerOf(fst, la)?["up"]?.GetValue<bool>() == true);
    var op = await WaitFor(async () => PeerOf(await FedStatus(la), old)?["incompatible"]?.ToString() is { Length: > 0 }, 20);
    var opText = PeerOf(await FedStatus(la), old)?["incompatible"]?.ToString();
    Check("old-build peer is marked incompatible, not attacked or spammed", op && opText.Contains("old version"), opText ?? "-");
    var descs = await GetJson(m1.Url + "/api/v1/descriptors");
    var ids = (descs?["descriptors"] as JsonArray)?.Select(d => (string)d!["serverId"]).ToHashSet() ?? new();
    Check("master m1 holds LA/FR/SG descriptors from heartbeats", news.All(s => ids.Contains(s.Id)), $"{ids.Count} stored");
    var ok2 = await WaitFor(async () =>
    {
        var d2 = await GetJson(m2.Url + "/api/v1/descriptors");
        var i2 = (d2?["descriptors"] as JsonArray)?.Select(d => (string)d!["serverId"]).ToHashSet() ?? new();
        return news.All(s => i2.Contains(s.Id));
    }, 30);
    Check("master m2 got them by gossip from m1 (no server talks to m2)", ok2);
    var oldList = await GetJson(m0.Url + "/api/v1/servers");
    Check("old-build master accepts LA's heartbeat with the new descriptor field", (oldList?["servers"] as JsonArray)?.Any(x => ((string)x!["name"] ?? "").Contains("LA")) == true);
    var newList = await GetJson(m1.Url + "/api/v1/servers");
    Check("new master lists the old-build server (no descriptor)", (newList?["servers"] as JsonArray)?.Any(x => ((string)x!["name"] ?? "").Contains("OLD")) == true);
    // auth from the outside: an unsigned / forged request through the public port is refused
    using var h = new HttpClient();
    var forged = new HttpRequestMessage(HttpMethod.Post, la.Url + "/fed/v1/tickets") { Content = new StringContent("{\"seq\":1,\"tickets\":[]}") };
    forged.Headers.Add("X-Fed-Server", fr.Id); forged.Headers.Add("X-Fed-Audience", la.Id);
    forged.Headers.Add("X-Fed-Timestamp", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()); forged.Headers.Add("X-Fed-Nonce", Guid.NewGuid().ToString("N"));
    forged.Headers.Add("X-Fed-Signature", "AAAA"); forged.Headers.Add("X-Forwarded-For", "127.0.0.1");
    var fres = await h.SendAsync(forged);
    Check("forged peer request (bad signature + forwarding header) refused", (int)fres.StatusCode == 401, ((int)fres.StatusCode).ToString());
    var st2 = await h.GetAsync(proxies[(fr, la)].Url + "/fed/v1/status");
    Check("operator status is loopback-only (proxy is loopback here, so it answers; real peers get 404)", (int)st2.StatusCode == 200);
}

// ---------------- [2026-11-23] cross-server custom rooms (docs/ROOM-FEDERATION.md) ----------------
async Task<JsonObject> RoomCall(Srv s, string path, object body)
{
    var resp = await s.Http.PostAsJsonAsync("tag/rooms" + path, body);
    var text = await resp.Content.ReadAsStringAsync();
    try { return JsonNode.Parse(text)!.AsObject(); } catch { return new JsonObject { ["http"] = (int)resp.StatusCode, ["text"] = text }; }
}

async Task Rooms()
{
    // like the user's PC: cabs 1-2 queue on LA, cab 3 on Taipei (SG here), cab 4 on Paris (FR); the room is made on LA
    var c1 = NewCab(la, "rm", world: 6); var c2 = NewCab(la, "rm", world: 6);
    var c3 = NewCab(sg, "rm", world: 6); var c4 = NewCab(fr, "rm", world: 6);
    var cabs = new List<Cab> { c1, c2, c3, c4 };
    var made = await RoomCall(la, "", new { ownerPilotId = c1.Pilot, ownerName = c1.Name, name = "Nice Nature", tagType = 4, matchingType = 1, memberLimit = 4 });
    var room = made["room"] as JsonObject;
    var roomId = (uint?)room?["roomId"] ?? 0; var code = (string)room?["code"];
    Check("room made on LA carries LA's block and home name", roomId >> 19 == (uint)la.Block && ((string)room?["homeServer"] ?? "").Contains("LA"),
        $"id={roomId} block={roomId >> 19} home={room?["homeServer"]}");
    // the other cabs join by code on THEIR OWN server: FR / SG forward the join to LA
    var sw = Stopwatch.StartNew();
    var j3 = await RoomCall(sg, "/join", new { code, pilotId = c3.Pilot, name = c3.Name });
    var j4 = await RoomCall(fr, "/join", new { code, pilotId = c4.Pilot, name = c4.Name });
    var j2 = await RoomCall(la, "/join", new { code, pilotId = c2.Pilot, name = c2.Name });
    Check("joins on SG and FR are forwarded to LA (same room id)", (int?)j3["status"] == 0 && (int?)j4["status"] == 0 && (int?)j2["status"] == 0 &&
        (uint?)j3["room"]?["roomId"] == roomId && (uint?)j4["room"]?["roomId"] == roomId, $"sg={j3["status"]} fr={j4["status"]} la={j2["status"]} ({sw.ElapsedMilliseconds} ms)");
    var listed = JsonNode.Parse(await sg.Http.GetStringAsync($"tag/rooms/pilot/{c3.Pilot}"));
    Check("SG lists the LA room for its pilot", listed?.ToJsonString().Contains($"\"roomId\":{roomId}") == true);
    var stuffed = await RoomCall(fr, "/join", new { code, pilotId = c4.Pilot + 1000, name = "fifth" });
    Check("a 5th player is refused (room full, checked on the home)", (int?)stuffed["status"] is int st5 && st5 != 0, $"status={stuffed["status"]}");
    var spoof = await RoomCall(fr, "/join", new { code, pilotId = c3.Pilot, name = "spoof" });   // FR can't speak for SG's pilot
    Check("FR can't join a pilot of SG's block (refused at LA)", (int?)spoof["status"] is int ss && ss != 0, $"status={spoof["status"]}");

    var before = new Dictionary<Srv, JsonObject>();
    foreach (var s in news) before[s] = (await FedStatus(s))?["matchLog"]?.AsObject();
    foreach (var c in cabs) c.Attr2 = roomId;
    // a public cab on FR at the same time must not land in the room
    var pub = NewCab(fr, "rmpub", world: 6); var pub2 = NewCab(sg, "rmpub", world: 6);
    var all = new List<Cab>(cabs) { pub, pub2 };
    await Prepare(all);
    await Enter(all);
    await Poll(cabs, crossAfter + 20);
    Describe(all);
    Check("all 4 room cabs (LA x2, SG, FR) got the same match", cabs.All(c => c.Room != 0 && c.Room == c1.Room), string.Join("/", cabs.Select(c => c.Room)));
    Check("it is one cross-server match with 4 players", c1.Cross && c1.RoomNodes.Count == 4);
    Check("public cabs did not join the room match", pub.Room != c1.Room && pub2.Room != c1.Room);
    Check("room matched without the local-first wait (< cross wait + 4 s)", cabs.All(c => c.Waited >= 0 && c.Waited < crossAfter + 4), string.Join("/", cabs.Select(c => c.Waited.ToString("0.0"))));
    Check("room invariants", RoomInvariants(all, rules: false) == 0);
    var lst = await FedStatus(la);
    Check("LA status counts the room match", (lst?["rooms"]?["matches"]?.GetValue<long>() ?? 0) >= 1 && (lst?["rooms"]?["ticketsIn"]?.GetValue<long>() ?? 0) >= 2, lst?["rooms"]?.ToJsonString());

    // result claims: each card server reports its own pilots (twice, like a retry); the host (LA) decides once
    if (c1.Room != 0 && cabs.All(c => c.Room == c1.Room))
    {
        foreach (var c in cabs)
        {
            var team = c.RoomGroups[c.RoomNodes.IndexOf(c.Node)];
            for (var k = 0; k < 2; k++)
            {
                var resp = await c.S.Http.PostAsJsonAsync("tag/result-claim", new { pilotId = c.Pilot, roomId = c.Room, outcome = team == 0 ? "win" : "loss", resultHash = "sim" });
                if (!resp.IsSuccessStatusCode) Console.WriteLine($"  claim {c.Label}: HTTP {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
            }
        }
        async Task<long> D(Srv s, string k) => ((await FedStatus(s))?["matchLog"]?[k]?.GetValue<long>() ?? 0) - (before[s]?[k]?.GetValue<long>() ?? 0);
        var got = await WaitFor(async () => await D(la, "agree") >= 1, 20);
        var fromPeers = await D(la, "claimsFromPeers"); var local = await D(la, "claimsLocal"); var dup = await D(la, "claimsDuplicate");
        Check("LA (room host) has one 'agree' verdict for the match", got && await D(la, "agree") == 1 && await D(la, "mismatch") == 0, $"agree+{await D(la, "agree")} mismatch+{await D(la, "mismatch")} missing+{await D(la, "missing")}");
        Check("claims landed once: 2 local (LA) + 2 from peers (FR, SG); retries counted as duplicates", local == 2 && fromPeers == 2, $"local+{local} fromPeers+{fromPeers} dup+{dup}");
        Check("no verdict on FR / SG (they didn't host)", await D(fr, "agree") + await D(sg, "agree") == 0);
    }
    await Finish(all);

    // a room whose home (SG) has NO cab in it: two LA cabs and one FR... 2 on LA + 2 on FR, matched on SG
    var r2 = await RoomCall(sg, "", new { ownerPilotId = NewCab(sg, "own").Pilot, ownerName = "own", name = "Away", memberLimit = 4 });
    var id2 = (uint?)r2["room"]?["roomId"] ?? 0;
    var away = new List<Cab> { NewCab(la, "aw", world: 6), NewCab(la, "aw", world: 6), NewCab(fr, "aw", world: 6), NewCab(fr, "aw", world: 6) };
    foreach (var c in away) c.Attr2 = id2;
    await Prepare(away);
    await Enter(away);
    await Poll(away, crossAfter + 20);
    Describe(away);
    Check("a room with no cab on its home (SG) still matches its 4 players", away.All(c => c.Room != 0 && c.Room == away[0].Room) && away[0].Cross,
        string.Join("/", away.Select(c => c.Room)));
    await Finish(away);

    // home down: LA unreachable from FR -> joins answer HomeUnreachable fast, no hang
    proxies[(fr, la)].Down = true; proxies[(fr, la)].CutAll();
    await WaitFor(async () => PeerOf(await FedStatus(fr), la)?["up"]?.GetValue<bool>() == false, 30);
    sw.Restart();
    var made3 = await RoomCall(la, "", new { ownerPilotId = NewCab(la, "own3").Pilot, ownerName = "o3", name = "Down", memberLimit = 4 });
    var down = await RoomCall(fr, "/join", new { code = (string)made3["room"]?["code"], pilotId = NewCab(fr, "dn").Pilot, name = "dn" });
    Check("LA down: FR's join answers quickly with an error, not a hang", sw.Elapsed.TotalSeconds < 12 && (int?)down["status"] is int ds && ds != 0,
        $"status={down["status"]} msg={down["error"] ?? down["message"]} in {sw.Elapsed.TotalSeconds:0.0}s");
    var lk = await fr.Http.PostAsJsonAsync("tag/rooms/lookup", new { code = (string)made3["room"]?["code"] });
    Check("LA down: FR's code lookup says 503 / HomeUnreachable (not 'no such room')", (int)lk.StatusCode == 503 && (await lk.Content.ReadAsStringAsync()).Contains("\"status\":8"), ((int)lk.StatusCode).ToString());
    proxies[(fr, la)].Down = false;
    var back = await WaitFor(() => PeersUp(la, fr), 40);
    Check("LA <-> FR back up after the link returns", back);
}

async Task<JsonNode> GetJson(string url)
{
    using var h = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    try { return JsonNode.Parse(await h.GetStringAsync(url)); } catch { return null; }
}

async Task Singles()
{
    var a = NewCab(la, "s1"); var b = NewCab(fr, "s1");
    var cabs = new List<Cab> { a, b };
    await Prepare(cabs);
    await Enter(cabs);
    await Poll(cabs, crossAfter + 15);
    Describe(cabs);
    Check("LA and FR cab got the same room", a.Room != 0 && a.Room == b.Room);
    Check("it is a cross-server room id (high bit)", a.Cross);
    Check("same roster on both homes", a.RoomNodes.SequenceEqual(b.RoomNodes) && a.RoomGroups.SequenceEqual(b.RoomGroups));
    Check("not before the local-first wait", a.Waited >= crossAfter - 0.5 && b.Waited >= crossAfter - 0.5, $"{a.Waited:0.0}s / {b.Waited:0.0}s");
    Check("soon after it (< wait + 6 s)", a.Waited < crossAfter + 6 && b.Waited < crossAfter + 6);
    Check("room invariants", RoomInvariants(cabs) == 0);
    await Finish(cabs);
}

async Task LocalFirst()
{
    var cabs = new List<Cab> { NewCab(la, "lf"), NewCab(fr, "lf"), NewCab(la, "lf"), NewCab(fr, "lf") };
    await Prepare(cabs);
    await Enter(cabs);
    await Poll(cabs, crossAfter + 8);
    Describe(cabs);
    Check("all four matched", cabs.All(c => c.Room != 0));
    Check("two local rooms, no cross room", cabs.All(c => !c.Cross) && cabs[0].Room == cabs[2].Room && cabs[1].Room == cabs[3].Room);
    Check("local rooms formed before the cross wait", cabs.All(c => c.Waited >= 0 && c.Waited < crossAfter - 1), string.Join("/", cabs.Select(c => c.Waited.ToString("0.0"))));
    Check("room invariants", RoomInvariants(cabs) == 0);
    await Finish(cabs);
}

async Task TagAndTeams()
{
    // online tag (world 5): partners on two servers, pair key = min(wire ids), like the card server sets it
    var a = NewCab(la, "tag", world: 5); var b = NewCab(fr, "tag", world: 5);
    a.Attr2 = b.Attr2 = Math.Min(a.Pilot, b.Pilot);
    var stranger = NewCab(sg, "tagx", world: 5); stranger.Attr2 = stranger.Pilot;   // waiting for someone else
    // team world 23: two solos each on LA and FR -> one 4-human room
    var t = new List<Cab> { NewCab(la, "t23", world: 23), NewCab(la, "t23", world: 23), NewCab(fr, "t23", world: 23), NewCab(fr, "t23", world: 23) };
    var cabs = new List<Cab> { a, b, stranger };
    cabs.AddRange(t);
    await Prepare(cabs);
    await Enter(cabs);
    await Poll(cabs, crossAfter + 15, () => a.Done && b.Done && t.All(x => x.Done));
    Describe(cabs);
    Check("tag partners on LA + FR got one cross room", a.Room != 0 && a.Room == b.Room && a.Cross);
    Check("tag partners on the same side (group 0 both)", a.RoomGroups.Count == 2 && a.RoomGroups.All(g => g == 0));
    Check("the SG tag searcher with another key stays out", stranger.Room == 0);
    Check("team world: 4 solos (2 LA + 2 FR) in one cross room", t.All(x => x.Room != 0 && x.Room == t[0].Room) && t[0].Cross && t[0].RoomNodes.Count == 4,
        string.Join(",", t.Select(x => x.Room)));
    Check("team world: 2 + 2 groups", t[0].RoomGroups.Count(g => g == 0) == 2 && t[0].RoomGroups.Count(g => g == 1) == 2);
    Check("room invariants", RoomInvariants(cabs) == 0);
    await Finish(cabs);
}

async Task Filters()
{
    // 1) both sides must allow: LA Wi-Fi (anyone) x FR wired, wired-or-unknown -> apart until the first step (30 s)
    var a = NewCab(la, "f1", conn: "wifi", link: Link.Wifi); var b = NewCab(fr, "f1", filter: "wired-or-unknown");
    var c1 = new List<Cab> { a, b };
    await Prepare(c1);
    await Enter(c1);
    await Poll(c1, steps[0] + 12);
    Describe(c1);
    Check("Wi-Fi x wired-or-unknown: apart before the first widening step", a.Room == 0 || a.Waited >= steps[0] - 1, $"{a.Waited:0.0}s");
    Check("... and together after it (cross room)", a.Room != 0 && a.Room == b.Room && a.Cross && a.Waited < steps[0] + 8, $"{a.Waited:0.0}s");
    Check("room invariants", RoomInvariants(c1) == 0);
    await Finish(c1);

    // 2) wired-only (widens) x Wi-Fi meets only at the last step
    var wo = NewCab(la, "f2wo", filter: "wired-only");
    var wf = NewCab(fr, "f2wf", conn: "wifi", link: Link.Wifi);
    var c2 = new List<Cab> { wo, wf };
    await Prepare(c2);
    await Enter(c2);
    await Poll(c2, steps[^1] + 12);
    Describe(c2);
    Check("wired-only x Wi-Fi: not before the last step", wo.Room != 0 && wo.Waited >= steps[^1] - 1, $"{wo.Waited:0.0}s");
    Check("... and matched soon after it (cross room)", wo.Room == wf.Room && wo.Cross && wo.Waited < steps[^1] + 8);
    Check("room invariants (filter rules incl. widening)", RoomInvariants(c2) == 0);
    await Finish(c2);

    // 3) "no Wi-Fi ever" (strict wired) never meets Wi-Fi, however long it waits
    var nw = NewCab(fr, "f3nw", filter: "wired-only", noWiden: true);
    nw.StrictWired = true;
    var wf2 = NewCab(la, "f3wf", conn: "wifi", link: Link.Wifi);
    var c3 = new List<Cab> { nw, wf2 };
    await Prepare(c3);
    await Enter(c3);
    await Poll(c3, steps[^1] + 8);
    Describe(c3);
    Check("strict wired x Wi-Fi: still apart after the last step", nw.Room == 0 && wf2.Room == 0);
    await Finish(c3);

    // 4) [2026-11-22] Wired first + never widen: never widen freezes only bars and region, so it still opens to Wi-Fi
    var wn = NewCab(la, "f4wn", filter: "wired-only", noWiden: true);
    var wf3 = NewCab(fr, "f4wf", conn: "wifi", link: Link.Wifi);
    var c4 = new List<Cab> { wn, wf3 };
    await Prepare(c4);
    await Enter(c4);
    await Poll(c4, steps[^1] + 12);
    Describe(c4);
    Check("wired first + never widen x Wi-Fi: meets once the search widens", wn.Room != 0 && wn.Room == wf3.Room, $"{wn.Waited:0.0}s");
    Check("... not before the first widening step", wn.Waited >= steps[0] - 1, $"{wn.Waited:0.0}s");
    Check("room invariants (filter rules incl. widening)", RoomInvariants(c4) == 0);
    await Finish(c4);
}

async Task Bars()
{
    // pair estimate = player RTT + server hop + player RTT = ~20 + ~150 + ~20 ms = 3 pair bars across LA<->FR
    var a = NewCab(la, "b3", minBars: 3); var b = NewCab(fr, "b3");
    var c1 = new List<Cab> { a, b };
    await Prepare(c1);
    await Enter(c1);
    await Poll(c1, crossAfter + 12);
    Describe(c1);
    Check("min 3 bars: LA x FR (pair ~3 bars) matches at the cross wait", a.Room != 0 && a.Room == b.Room && a.Waited < crossAfter + 6, $"{a.Waited:0.0}s");
    await Finish(c1);

    var x = NewCab(fr, "b4", minBars: 4); var y = NewCab(la, "b4");
    var c2 = new List<Cab> { x, y };
    await Prepare(c2);
    await Enter(c2);
    await Poll(c2, steps[0] + 12);
    Describe(c2);
    var log = ReadLog(la) + ReadLog(fr);
    Check("min 4 bars: kept apart (pair estimate includes the server hop)", x.Room == 0 || x.Waited >= steps[0] - 1, $"{x.Waited:0.0}s");
    Check("the cross pair estimate is logged with the hop", log.Contains("conn-filter (cross)") && log.Contains("pair~"));
    Check("min 4 bars widens to 3 at the first step and matches", x.Room != 0 && x.Room == y.Room && x.Waited < steps[0] + 8, $"{x.Waited:0.0}s");
    Check("room invariants", RoomInvariants(c2) == 0);
    await Finish(c2);
}

string ReadLog(Srv s)
{
    try
    {
        var dir = Path.Combine(s.Dir, "Logs");
        if (!Directory.Exists(dir)) return "";
        var sb = new System.Text.StringBuilder();
        foreach (var f in Directory.GetFiles(dir, "log-*.txt"))
            using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) using (var r = new StreamReader(fs)) sb.Append(r.ReadToEnd());
        return sb.ToString();
    }
    catch { return ""; }
}

async Task Regions()
{
    var a = NewCab(la, "rg", region: "NA", same: true);
    var eu = NewCab(fr, "rg", region: "EU", same: true);
    var na = NewCab(fr, "rg", region: "NA");
    var cabs = new List<Cab> { a, eu, na };
    await Prepare(cabs);
    await Enter(cabs);
    await Poll(cabs, crossAfter + 12, () => a.Done && na.Done);
    Describe(cabs);
    Check("same-region NA on LA meets the NA player on FR (cross)", a.Room != 0 && a.Room == na.Room && a.Cross);
    Check("same-region EU player stays out before widening", eu.Room == 0);
    Check("room invariants", RoomInvariants(cabs) == 0);
    await Finish(cabs);
}

async Task OldClient()
{
    // a cab whose Client predates presence (no connection info): allowed with "anyone", refused by a minimum
    var a = NewCab(la, "oc", noPresence: true); var b = NewCab(fr, "oc");
    var picky = NewCab(sg, "oc", minBars: 3);
    var cabs = new List<Cab> { a, b, picky };
    await Prepare(cabs);
    await Enter(new[] { a, picky });
    // keep polling like a real cabinet (every ~3 s): a cab silent for 10+ s is held back from matching (MatchFresh)
    await Poll(new List<Cab> { a, picky }, crossAfter + 4);
    Check("unknown-RTT cab is refused by a 3-bar minimum on another server", a.Room == 0 && picky.Room == 0);
    // the picky cab has done its part: leave, so the 'anyone' FR cab can only meet the old-Client cab
    await Finish(new List<Cab> { picky });
    cabs.Remove(picky);
    await Enter(new[] { b });
    await Poll(cabs, crossAfter + 10, () => a.Done && b.Done);
    Describe(cabs);
    Check("old-Client cab on LA matches an 'anyone' FR cab cross-server", a.Room != 0 && a.Room == b.Room && a.Cross);
    Check("room invariants", RoomInvariants(cabs) == 0);
    await Finish(cabs);
}

async Task OldServer()
{
    var o1 = NewCab(old, "old"); var o2 = NewCab(old, "old");
    var l1 = NewCab(la, "old-la");
    var cabs = new List<Cab> { o1, l1 };
    await Prepare(new List<Cab> { o1, o2, l1 });
    await Enter(cabs);
    await Poll(cabs, crossAfter + 8);
    Check("old-build server's cab never meets a federated cab", o1.Room == 0 && l1.Room == 0);
    await Enter(new[] { o2 });
    await Poll(new List<Cab> { o1, o2 }, 8);
    Describe(new List<Cab> { o1, o2, l1 });
    Check("old-build server still matches its own cabs", o1.Room != 0 && o1.Room == o2.Room);
    var st = await FedStatus(la);
    var p = PeerOf(st, old);
    Check("LA keeps the old peer marked incompatible (no offers sent to it)", p?["compatible"]?.GetValue<bool>() == false && (p?["offers"]?.GetValue<int>() ?? 0) == 0);
    await Finish(new List<Cab> { o1, o2, l1 });
}

async Task PeerDrop()
{
    foreach (var phase in new[] { "offer", "commit" })
    {
        // the home server dies the moment the host's /fed/v1/<phase> reaches it (mid-handshake)
        var host = new[] { la, fr }.OrderBy(s => s.Id, StringComparer.Ordinal).First();
        var home = host == la ? fr : la;
        var hc = NewCab(host, "pd-" + phase); var oc = NewCab(home, "pd-" + phase);
        var cabs = new List<Cab> { hc, oc };
        await Prepare(cabs);
        var killed = 0;
        proxies[(host, home)].Inspect = text =>
        {
            if (!text.StartsWith("POST /fed/v1/" + phase, StringComparison.Ordinal) || Interlocked.Exchange(ref killed, 1) == 1) return false;
            Console.WriteLine($"  ** {home.Name} killed as the host's /{phase} arrives (t={clock.Elapsed.TotalSeconds:0.0}s)");
            Procs.Kill(home.Proc);
            return true;
        };
        await Enter(cabs);
        await Poll(new List<Cab> { hc }, crossAfter + 14, () => killed == 1 && clock.Elapsed.TotalSeconds - hc.EnterT > crossAfter + 9);
        proxies[(host, home)].Inspect = null;
        Describe(cabs);
        Check($"[{phase}] the home died mid-handshake", killed == 1);
        Check($"[{phase}] the host's cab is not left in a half room", hc.Room == 0);
        var st = await FedStatus(host);
        Check($"[{phase}] the host aborted its proposal", (st?["aborted"]?.GetValue<int>() ?? 0) >= 1, $"aborted={st?["aborted"]}");
        // the host's cab is still searching and matches a new local cab at once
        var hc2 = NewCab(host, "pd2-" + phase);
        await Prepare(new List<Cab> { hc2 }, 4);
        await Enter(new[] { hc2 });
        await Poll(new List<Cab> { hc, hc2 }, 8);
        Check($"[{phase}] the host's cab searches on and matches locally", hc.Room != 0 && hc.Room == hc2.Room && !hc.Cross, $"{hc.Room}/{hc2.Room}");
        await Finish(new List<Cab> { hc, hc2 });
        // the dead home comes back (same identity key) and federation recovers on its own
        StartServer(home);
        await Procs.WaitHttp(home.Url + "/status", 90);
        var back = await WaitFor(() => PeersUp(host, home), 40);
        Check($"[{phase}] peers see each other again after the restart", back);
        var r1 = NewCab(host, "pdr-" + phase); var r2 = NewCab(home, "pdr-" + phase);
        var rc = new List<Cab> { r1, r2 };
        await Prepare(rc);
        await Enter(rc);
        await Poll(rc, crossAfter + 12);
        Check($"[{phase}] cross matching works again", r1.Room != 0 && r1.Room == r2.Room && r1.Cross);
        Check($"[{phase}] room invariants", RoomInvariants(rc) == 0);
        await Finish(rc);
        oc.Stop.Cancel(); oc.StopEcho();
    }
}

async Task MasterDown()
{
    foreach (var m in masters) Procs.Kill(m.Proc);
    Console.WriteLine("  ** all masters down");
    var a = NewCab(la, "md"); var b = NewCab(fr, "md");
    var cabs = new List<Cab> { a, b };
    await Prepare(cabs);
    await Enter(cabs);
    await Poll(cabs, crossAfter + 12);
    Check("cross matching keeps working with every master down", a.Room != 0 && a.Room == b.Room && a.Cross);
    await Finish(cabs);
    // FR knows LA only by id; restart FR while the masters are down: it must find LA from its peer cache
    Check("FR wrote a peer cache", File.Exists(Path.Combine(fr.Dir, "Data", "federation", "peers.cache.json")));
    Procs.Kill(fr.Proc);
    StartServer(fr);
    await Procs.WaitHttp(fr.Url + "/status", 90);
    var up = await WaitFor(() => PeersUp(la, fr), 40);
    Check("FR restarted with every master down still reaches LA (peer cache)", up);
    var c = NewCab(la, "md2"); var d = NewCab(fr, "md2");
    var cabs2 = new List<Cab> { c, d };
    await Prepare(cabs2);
    await Enter(cabs2);
    await Poll(cabs2, crossAfter + 12);
    Check("... and cross matching works", c.Room != 0 && c.Room == d.Room && c.Cross);
    Check("room invariants", RoomInvariants(cabs.Concat(cabs2).ToList()) == 0);
    await Finish(cabs2);
    foreach (var m in masters) StartMaster(m);
    foreach (var m in masters) await Procs.WaitHttp(m.Url + "/api/v1/servers");
    Console.WriteLine("  masters back up");
}

async Task Race()
{
    // one cab on each of LA, FR, SG enters at the same moment: every pair of servers can host, so several hosts offer
    // overlapping tickets at once. Exactly one room of two may come out each round; nobody may land in two rooms.
    var st0 = await Task.WhenAll(news.Select(FedStatus));
    int rounds = 8, good = 0;
    var allCabs = new List<Cab>();
    for (var r = 0; r < rounds; r++)
    {
        var cabs = news.Select(s => NewCab(s, "race" + r)).ToList();
        allCabs.AddRange(cabs);
        await Prepare(cabs, 4);
        await Task.WhenAll(cabs.Select(c => Mms.Enter(c, clock)));
        await Poll(cabs, crossAfter + 10, () => cabs.Count(c => c.Room != 0) >= 2 && clock.Elapsed.TotalSeconds - cabs[0].EnterT > crossAfter + 5);
        var matched = cabs.Where(c => c.Room != 0).ToList();
        var ok = matched.Count == 2 && matched[0].Room == matched[1].Room && matched[0].Cross;
        if (ok) good++;
        Console.WriteLine($"    round {r}: {string.Join("  ", cabs.Select(c => $"{c.S.Name}={(c.Room == 0 ? "-" : c.Room.ToString())}"))}{(ok ? "" : "  <-- unexpected")}");
        await Finish(cabs);
    }
    var st1 = await Task.WhenAll(news.Select(FedStatus));
    int D(string k) => st1.Sum(s => s?[k]?.GetValue<int>() ?? 0) - st0.Sum(s => s?[k]?.GetValue<int>() ?? 0);
    Console.WriteLine($"    proposals {D("proposed")}, committed {D("committed")}, aborted {D("aborted")}, yields {D("yields")}");
    Check($"every round: exactly one cross room of two ({good}/{rounds})", good == rounds);
    Check("races happened and were resolved (aborts or yields > 0)", D("aborted") + D("yields") > 0, $"aborted {D("aborted")}, yields {D("yields")}");
    Check("room invariants over all rounds", RoomInvariants(allCabs) == 0);
}

async Task Load()
{
    // many cabs on LA/FR/SG with mixed connections, filters and regions, in 1on1 / team / tag worlds, entering over
    // ~20 s; master m1 is killed half-way. Afterwards: invariants, rules, match rate, cross share, timing.
    var rnd = new Random(20261120);
    var cabs = new List<Cab>();
    var perServer = new[] { (la, loadN * 2 / 5), (fr, loadN / 3), (sg, loadN - loadN * 2 / 5 - loadN / 3) };
    foreach (var (s, n) in perServer)
        for (var i = 0; i < n; i++)
        {
            var k = rnd.NextDouble();
            var conn = k < 0.6 ? "wired" : k < 0.85 ? "wifi" : "unknown";
            var f = rnd.NextDouble();
            var filter = f < 0.6 ? "anyone" : f < 0.85 ? "wired-or-unknown" : "wired-only";
            var world = rnd.NextDouble() < 0.7 ? 20u : 23u;
            var region = s == fr ? "EU" : s == sg ? "SEA" : "NA";
            cabs.Add(NewCab(s, "ld", conn: conn, filter: filter, link: conn == "wifi" ? Link.Wifi : Link.Stable,
                region: rnd.NextDouble() < 0.9 ? region : null, same: rnd.NextDouble() < 0.1, noWiden: rnd.NextDouble() < 0.05,
                minBars: rnd.NextDouble() < 0.15 ? 3 : 0, world: world, delay: 10 + rnd.Next(0, 30)));
        }
    // tag pairs split across servers
    for (var i = 0; i < loadN / 15; i++)
    {
        var s1 = news[i % 3]; var s2 = news[(i + 1) % 3];
        var a = NewCab(s1, "ldtag", world: 5); var b = NewCab(s2, "ldtag", world: 5);
        a.Attr2 = b.Attr2 = Math.Min(a.Pilot, b.Pilot);
        cabs.Add(a); cabs.Add(b);
    }
    Console.WriteLine($"  {cabs.Count} cabs: " + string.Join(", ", news.Select(s => $"{s.Name} {cabs.Count(c => c.S == s)}")));
    var st0 = await Task.WhenAll(news.Select(FedStatus));
    var http0 = Interlocked.Read(ref Mms.HttpErrors);   // earlier rounds kill servers on purpose; count this round only
    await Prepare(cabs, 8);
    var order = cabs.OrderBy(_ => rnd.Next()).ToList();
    var enter = Task.Run(async () =>
    {
        foreach (var c in order) { await Mms.Enter(c, clock); await Task.Delay(20000 / order.Count); }
    });
    var killed = false;
    var poll = Poll(cabs, steps[^1] + 45, () =>
    {
        if (!killed && clock.Elapsed.TotalSeconds - order[0].EnterT > 15) { killed = true; Procs.Kill(m1.Proc); Console.WriteLine("  ** master m1 killed mid-load"); }
        return enter.IsCompleted && cabs.All(c => c.Done);
    });
    await enter;
    await poll;
    var st1 = await Task.WhenAll(news.Select(FedStatus));
    int D(string k) => st1.Sum(s => s?[k]?.GetValue<int>() ?? 0) - st0.Sum(s => s?[k]?.GetValue<int>() ?? 0);
    var matched = cabs.Where(c => c.Room != 0).ToList();
    var cross = matched.Where(c => c.Cross).ToList();
    var waits = matched.Select(c => c.Waited).OrderBy(x => x).ToList();
    double P(double q) => waits.Count == 0 ? 0 : waits[(int)Math.Min(waits.Count - 1, Math.Round(q * (waits.Count - 1)))];
    Console.WriteLine($"  matched {matched.Count}/{cabs.Count} ({cross.Count} in cross rooms), time to room p50 {P(0.5):0.0}s p95 {P(0.95):0.0}s max {P(1):0.0}s");
    Console.WriteLine($"  proposals {D("proposed")}, committed {D("committed")}, aborted {D("aborted")}, yields {D("yields")}, home commits {D("homeCommits")}");
    var ended = cabs.Where(c => c.Room == 0 && c.Done).GroupBy(c => c.LastCode).Select(g => $"{g.Key}={g.Count()}");
    Console.WriteLine($"  unmatched: {cabs.Count(c => c.Room == 0)} (ended by server: {string.Join(",", ended)})");
    var violations = RoomInvariants(cabs);
    Check("no cab in two rooms, no partial rooms, same roster everywhere, rules hold", violations == 0, $"{violations} violations");
    Check("cross rooms formed under load", cross.Count > 0, $"{cross.Count} cabs");
    var tags = cabs.Where(c => c.World == 5).ToList();
    Check("every split tag pair met (cross)", tags.All(c => c.Room != 0 && c.Cross), $"{tags.Count(c => c.Room != 0)}/{tags.Count}");
    Check("most cabs matched", matched.Count >= cabs.Count * 0.85, $"{matched.Count}/{cabs.Count}");
    Check("committed == home commits (no one-sided room)", D("committed") > 0 && D("homeCommits") >= D("committed"), $"{D("committed")} / {D("homeCommits")}");
    var httpLoad = Interlocked.Read(ref Mms.HttpErrors) - http0;
    Check("cab HTTP errors stayed at zero", httpLoad == 0, httpLoad.ToString());
    // any unmatched pair that the rules would have allowed? (a missed match is a soft finding, not a failure)
    var lonely = cabs.Where(c => c.Room == 0 && c.World == 20).ToList();
    var missed = 0;
    for (var i = 0; i < lonely.Count; i++)
        for (var j = i + 1; j < lonely.Count; j++)
            if (lonely[i].MinBars == 0 && lonely[j].MinBars == 0 && Rules.PairOk(lonely[i], lonely[j], steps, 100) && Rules.RegionOk(lonely[i], lonely[j], steps, 100)) missed++;
    if (missed > 0) findings.Add($"load: {missed} unmatched 1on1 pair(s) the rules would allow at the end (check the timing / bars)");
    StartMaster(m1);
    await Procs.WaitHttp(m1.Url + "/api/v1/servers");
    await Finish(cabs);
}
