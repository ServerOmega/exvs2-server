// [2026-11-25 in-store federation] Multi-instance simulation (box only, 127.0.0.1):
//   dotnet run -c Release -- --server-bin DIR --run DIR [--out FILE]
// Three Server-Infinite processes (A/B/C, fully peered, SharedQueues + SharedInStore), simulated cabinets that speak the
// /match protobuf (IssueNodeId, EntryMatching, CheckMatching). Scenarios: one shop split across 3 servers, one shop on
// one server, two shops at once, staggered arrival, solo vs team worlds, 2 + 2 of different shops, then one server
// opted out (restart with SharedInStore off). Never touches a VPS.
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using nue.protocol.mms;
using ProtoBuf;

var opt = new Dictionary<string, string>();
for (var i = 0; i + 1 < args.Length; i += 2) opt[args[i].TrimStart('-')] = args[i + 1];
var bin = opt["server-bin"];
var run = opt.GetValueOrDefault("run", "/workspace/sim-work/instore/run");
var outFile = opt.GetValueOrDefault("out", Path.Combine(run, "results.md"));
// --node-ranges 0: the live trio's NodeIdRanges=false (every server issues 1000, 1002, ...); --only-s1 1: just S1
var nodeRanges = opt.GetValueOrDefault("node-ranges", "1") != "0";
var onlyS1 = opt.GetValueOrDefault("only-s1", "0") == "1";
var rows = new List<(string Name, bool Pass, string Detail)>();
var clock = Stopwatch.StartNew();
void Log(string s) => Console.WriteLine($"[{clock.Elapsed.TotalSeconds,6:0.0}s] {s}");
bool Check(string name, bool pass, string detail) { rows.Add((name, pass, detail)); Log($"  [{(pass ? "PASS" : "FAIL")}] {name} :: {detail}"); return pass; }

Directory.CreateDirectory(run);
var servers = new List<Srv>
{
    new() { Name = "A", Port = 29810, Block = 101 }, new() { Name = "B", Port = 29820, Block = 202 }, new() { Name = "C", Port = 29830, Block = 303 },
};
foreach (var s in servers)
{
    if (System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == s.Port))
        throw new Exception($"port {s.Port} busy");
    s.Dir = Path.Combine(run, s.Name);
    if (Directory.Exists(s.Dir)) throw new Exception($"{s.Dir} exists: pass a fresh --run dir");
    Sh("cp", $"-a \"{bin}\" \"{s.Dir}\"");
    WriteFresh(Path.Combine(s.Dir, "Data", "federation", "identity.key"), Convert.ToBase64String(s.Key.ExportPkcs8()));
    s.Http = new HttpClient { BaseAddress = new Uri(s.Url + "/"), Timeout = TimeSpan.FromSeconds(10) };
    s.Http.DefaultRequestHeaders.Add("X-Tag-Secret", s.Secret);
}
var byLowest = servers.OrderBy(s => s.Key.ServerId, StringComparer.Ordinal).ToList();
Log("servers: " + string.Join(", ", servers.Select(s => $"{s.Name}={s.Key.ServerId[..12]} (rank {byLowest.IndexOf(s)})")));
foreach (var s in servers) { WriteConfig(s, true); Start(s); }
foreach (var s in servers) await WaitHttp(s.Url + "/status");
var allUp = await WaitFor(async () =>
{
    foreach (var s in servers)
    {
        var st = await GetJson(s.Url + "/fed/v1/status");
        if (st?["inStore"]?["peers"]?.GetValue<int>() != 2) return false;
    }
    return true;
}, 40);
Check("all 3 servers see 2 in-store peers", allUp, allUp ? "ok" : "timeout");

uint pilot = 2078_000_000;
var rnd = new Random(7);
string ShopIp() => $"198.51.100.{rnd.Next(2, 250)}";
uint shopLan = 10;

async Task<Cab> NewCab(Srv s, string shop, uint world = 15)
{
    var c = new Cab { S = s, Shop = shop, World = world, Pilot = ++pilot, Lan = $"10.{shopLan}.0.{pilot % 200 + 2}" };
    var r = await Call(s, new Request
    {
        Type = MethodType.IssueNodeId, RequestId = "i" + c.Pilot,
        issue_node_id = new Request.IssueNodeId { PcbSerial = "SIMIS" + c.Pilot, LocId = "JPN1", IssueAt = Now(), IssueCount = 2 },
    });
    c.Node = r?.issue_node_id?.NodeIds is { Length: > 0 } ids ? ids[0] : throw new Exception("IssueNodeId failed on " + s.Name);
    return c;
}

async Task Enter(Cab c)
{
    var cl = new Client
    {
        NodeId = c.Node, PcbSerial = "SIMIS" + c.Pilot, LocId = "JPN1", PrefCode = 13,
        LocalIpaddress = c.Lan, LocalPort = 50000, GlobalIpaddress = c.Shop, GlobalPort = 40000 + c.Pilot % 20000,
        NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent,
    };
    cl.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
    var pl = new Player { BanapassportAmId = c.Pilot };
    pl.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
    pl.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0x100000 });
    pl.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
    var e = new Request.EntryMatching
    {
        ApplyId = 1, Myclient = cl, Myplayer = pl, MatchingTimeout = 150, EntryAt = Now(),
        World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = c.World },
    };
    var r = await Call(c.S, new Request { Type = MethodType.EntryMatching, RequestId = "e" + c.Node, entry_matching = e });
    c.EnterCode = r?.Code;
    c.EnterT = clock.Elapsed.TotalSeconds;
}

async Task EnterTeam(Cab leader, Cab partner, uint world = 14)
{
    leader.World = world; partner.World = world;
    Client ClOf(Cab c) {
        var cl = new Client
        {
            NodeId = c.Node, PcbSerial = "SIMIS" + c.Pilot, LocId = "JPN1", PrefCode = 13,
            LocalIpaddress = c.Lan, LocalPort = 50000, GlobalIpaddress = c.Shop, GlobalPort = 40000 + c.Pilot % 20000,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent,
        };
        cl.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return cl;
    }
    Player PlOf(Cab c) {
        var pl = new Player { BanapassportAmId = c.Pilot };
        pl.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        pl.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        pl.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        return pl;
    }
    var e = new Request.EntryMatching
    {
        ApplyId = 1, Myclient = ClOf(leader), Myplayer = PlOf(leader), MatchingTimeout = 150, EntryAt = Now(),
        World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world },
    };
    e.Groups.Add(new Request.EntryMatching.Group { Client = ClOf(partner), Player = PlOf(partner) });
    var r = await Call(leader.S, new Request { Type = MethodType.EntryMatching, RequestId = "e" + leader.Node, entry_matching = e });
    leader.EnterCode = r?.Code; partner.EnterCode = r?.Code;
    leader.EnterT = clock.Elapsed.TotalSeconds; partner.EnterT = leader.EnterT;
}

async Task Poll(IEnumerable<Cab> cabs, double seconds, bool endOnError = true)
{
    var list = cabs.ToList();
    var until = clock.Elapsed.TotalSeconds + seconds;
    while (clock.Elapsed.TotalSeconds < until && list.Any(c => c.Room == 0 && !c.Ended))
    {
        foreach (var c in list.Where(c => c.Room == 0 && !c.Ended))
        {
            var r = await Call(c.S, new Request
            {
                Type = MethodType.CheckMatching, RequestId = "c" + c.Node,
                check_matching = new Request.CheckMatching { NodeId = c.Node, CheckAt = Now() },
            });
            if (r == null) continue;
            if (r.Code == ErrorCode.Success && r.check_matching?.RoomId > 0 && IsWaitingPractice(r.check_matching.RoomId))
            {
                c.PracticeRoom = r.check_matching.RoomId;
                c.Practice = r.check_matching.Clients.Select(x => (x.GroupId, x.Client.NodeId, x.Client.GlobalIpaddress)).ToList();
            }
            else if (r.Code == ErrorCode.Success && r.check_matching?.RoomId > 0)
            {
                c.Room = r.check_matching.RoomId; c.MatchT = clock.Elapsed.TotalSeconds;
                c.Roster = r.check_matching.Clients.Select(x => (x.GroupId, x.Client.NodeId, x.Client.GlobalIpaddress)).ToList();
            }
            else if (r.Code == ErrorCode.Success && (r.check_matching?.Clients.Count ?? 0) > 0 &&
                     (c.Practice.Count == 0 || !r.check_matching!.ShouldSerializeRoomId()))
            {
                c.Practice = r.check_matching!.Clients.Select(x => (x.GroupId, x.Client.NodeId, x.Client.GlobalIpaddress)).ToList();
            }
            else if (r.Code != ErrorCode.Success)
            {
                if (endOnError) c.Ended = true;
                c.EndCode = r.Code;
            }
        }
        await Task.Delay(1000);
    }
}

async Task Cancel(IEnumerable<Cab> cabs)
{
    foreach (var c in cabs.Where(c => c.Room == 0))
        await Call(c.S, new Request { Type = MethodType.CancelMatching, RequestId = "x" + c.Node,
            cancel_matching = new Request.CancelMatching { NodeId = c.Node, ApplyId = 1, CancelAt = Now() } });
}

static bool IsFed(uint room) => (room & 0x80000000u) != 0;
static bool IsWaitingPractice(uint room) => room >= 0x7F000000u && (room & 0x80000000u) == 0;
string D(IEnumerable<Cab> cabs) => string.Join(" ", cabs.Select(c => $"{c.S.Name}:{c.Node}->{(c.Room == 0 ? "-" : (IsFed(c.Room) ? "fed" : "local") + c.Room)}{(c.MatchT > 0 ? $"@{c.MatchT - c.EnterT:0.0}s" : "")}"));

bool OneRoom(List<Cab> cabs, out string why)
{
    why = D(cabs);
    if (cabs.Any(c => c.Room == 0)) return false;
    if (cabs.Select(c => c.Room).Distinct().Count() != 1) return false;
    var nodes = cabs.Select(c => c.Node).OrderBy(x => x).ToList();
    foreach (var c in cabs)
    {
        if (!c.Roster.Select(x => x.Node).OrderBy(x => x).SequenceEqual(nodes)) { why += " roster mismatch"; return false; }
        if (c.Roster.Count(x => x.Group == 0) != 2 || c.Roster.Count(x => x.Group == 1) != 2) { why += " not 2v2"; return false; }
    }
    return true;
}

// ---- S1: one shop, 4 cabs on A, A, B, C (tonight's LA / LA / Taipei / Paris split) ----
{
    var shop = ShopIp(); shopLan++;
    var cabs = new List<Cab> { await NewCab(servers[0], shop), await NewCab(servers[0], shop), await NewCab(servers[1], shop), await NewCab(servers[2], shop) };
    foreach (var c in cabs) await Enter(c);
    await Poll(cabs, 20);
    var ok = OneRoom(cabs, out var why) && IsFed(cabs[0].Room);
    Check("S1 one shop on A,A,B,C: one cross-server 2v2 room with all 4", ok, why);
    var host = await HostOf(cabs[0].Room);
    Check("S1 room hosted by the lowest server id that has a cab", host == byLowest.First(s => cabs.Any(c => c.S == s)).Name, "host=" + host);
    // SamePublicIpUseLan: each cab gets the other shop cabs' LAN addresses
    var lanOk = cabs.All(c => c.Roster.Where(x => x.Node != c.Node).All(x => x.Ip.StartsWith("10.")));
    Check("S1 same-IP members are sent with their LAN address (SamePublicIpUseLan)", lanOk,
        string.Join(" ", cabs[3].Roster.Select(x => $"{x.Node}={x.Ip}")));
    await Cancel(cabs);
}

if (onlyS1) goto done;
// ---- S2: one shop, all 4 cabs on B: a local room as before ----
{
    var shop = ShopIp(); shopLan++;
    var cabs = new List<Cab>();
    for (var i = 0; i < 4; i++) { var c = await NewCab(servers[1], shop); cabs.Add(c); await Enter(c); await Task.Delay(700); }
    await Poll(cabs, 20);
    Check("S2 one shop all on B: one local room (not cross-server)", OneRoom(cabs, out var why) && !IsFed(cabs[0].Room), why);
}

// ---- S3: two shops split the same way at once never mix ----
{
    var s1 = ShopIp(); shopLan++; var s2 = ShopIp(); shopLan++;
    var one = new List<Cab> { await NewCab(servers[0], s1), await NewCab(servers[0], s1), await NewCab(servers[2], s1), await NewCab(servers[1], s1) };
    var two = new List<Cab> { await NewCab(servers[0], s2), await NewCab(servers[1], s2), await NewCab(servers[2], s2), await NewCab(servers[2], s2) };
    foreach (var c in one.Zip(two).SelectMany(x => new[] { x.First, x.Second })) await Enter(c);
    await Poll(one.Concat(two), 25);
    var ok = OneRoom(one, out var w1) & OneRoom(two, out var w2);
    Check("S3 two shops on 3 servers at once: two rooms, each one shop only", ok && one[0].Room != two[0].Room, w1 + " | " + w2);
}

// ---- S4: staggered arrival (cabs boot one after another, ~2 s apart, across servers) ----
{
    var shop = ShopIp(); shopLan++;
    var cabs = new List<Cab> { await NewCab(servers[2], shop), await NewCab(servers[0], shop), await NewCab(servers[1], shop), await NewCab(servers[0], shop) };
    var polling = new List<Task>();
    foreach (var c in cabs) { await Enter(c); polling.Add(Poll(new[] { c }, 25)); await Task.Delay(2000); }
    await Task.WhenAll(polling);
    Check("S4 staggered arrival over 6 s on C,A,B,A: one room", OneRoom(cabs, out var why) && IsFed(cabs[0].Room), why);
}

// ---- S5: 2 + 2 cabs of two different shops: no room ----
{
    var s1 = ShopIp(); shopLan++; var s2 = ShopIp(); shopLan++;
    var cabs = new List<Cab> { await NewCab(servers[0], s1), await NewCab(servers[1], s1), await NewCab(servers[1], s2), await NewCab(servers[2], s2) };
    foreach (var c in cabs) await Enter(c);
    await Poll(cabs, 12);
    Check("S5 2 cabs of shop X + 2 of shop Y on 3 servers: no room (shops never mix)", cabs.All(c => c.Room == 0), D(cabs));
    await Cancel(cabs);
}

// ---- S6: in-store solo (15) vs in-store team (16) of the same shop: never mixed ----
{
    var shop = ShopIp(); shopLan++;
    var cabs = new List<Cab> { await NewCab(servers[0], shop, 15), await NewCab(servers[1], shop, 15), await NewCab(servers[2], shop, 16), await NewCab(servers[0], shop, 16) };
    foreach (var c in cabs) await Enter(c);
    await Poll(cabs, 12);
    Check("S6 same shop, 2 solo-world + 2 team-world searches: no room (worlds never mix)", cabs.All(c => c.Room == 0), D(cabs));
    await Cancel(cabs);
}

// ---- S-pair: same-shop Team Up pair split across A and B, still waiting: practice roster, no room ----
{
    var shop = ShopIp(); shopLan++;
    var lead = await NewCab(servers[0], shop, 14);
    var partner = await NewCab(servers[1], shop, 14);
    await EnterTeam(lead, partner, 14);
    await Poll(new[] { lead, partner }, 16, endOnError: false);
    var both = new[] { lead, partner };
    var noRoom = both.All(c => c.Room == 0 && !c.Ended);
    var practiceOk = both.All(c => c.Practice.Count == 4
        && c.Practice.Count(x => x.Group == 0) == 2 && c.Practice.Count(x => x.Group == 1) == 2
        && c.Practice.Where(x => x.Group == 0).Select(x => x.Node).OrderBy(x => x).SequenceEqual(both.Select(x => x.Node).OrderBy(x => x))
        && c.PracticeRoom != 0 && IsWaitingPractice(c.PracticeRoom));
    var samePracticeRoom = lead.PracticeRoom != 0 && lead.PracticeRoom == partner.PracticeRoom;
    var lanOk = both.All(c => c.Practice.Where(x => x.Group == 0 && x.Node != c.Node).All(x => x.Ip.StartsWith("10.")));
    Check("S-pair split-home same-shop Team Up: WAIT 4-client CPU practice, no room committed",
        noRoom && practiceOk && samePracticeRoom && lanOk,
        $"lead practice={string.Join(",", lead.Practice.Select(x => $"{x.Node}={x.Ip} g{x.Group}"))} pracRoom={lead.PracticeRoom} room={lead.Room} ended={lead.Ended} | partner practice={string.Join(",", partner.Practice.Select(x => $"{x.Node}={x.Ip}"))} pracRoom={partner.PracticeRoom}");
    // a second pair of the same shop still forms a 4-human room; the first pair's wait was not a committed match
    var lead2 = await NewCab(servers[2], shop, 14);
    var partner2 = await NewCab(servers[2], shop, 14); // both on C, so Entry and Check share a home
    await EnterTeam(lead2, partner2, 14);
    // Leaders (who sent EntryMatching) must receive the committed 4-human room. The first pair's
    // partner home seeing that room is the existing fed-team reserve path, not this roster change.
    var leaders = new[] { lead, lead2 };
    await Poll(leaders, 16, endOnError: false);
    var sameRoom = lead.Room != 0 && lead.Room == lead2.Room;
    var fourHumans = lead.Roster.Count == 4 && lead.Roster.Count(x => x.Group == 0) == 2 && lead.Roster.Count(x => x.Group == 1) == 2;
    Check("S-pair a second same-shop team commits one 4-human room (not a leftover practice list)",
        sameRoom && fourHumans && IsFed(lead.Room) && !IsWaitingPractice(lead.Room),
        D(new[] { lead, partner, lead2, partner2 }) + " roster=" + string.Join(",", lead.Roster.Select(x => $"{x.Node}/g{x.Group}")));
    await Cancel(new[] { lead, partner, lead2, partner2 });
}

// ---- S-pair-same-home: both cabs on A (same-home Team Up) get the same 4-client practice, then a second team on A commits a local 4-human room ----
{
    var shop = ShopIp(); shopLan++;
    var lead = await NewCab(servers[0], shop, 14);
    var partner = await NewCab(servers[0], shop, 14);
    await EnterTeam(lead, partner, 14);
    await Poll(new[] { lead, partner }, 16, endOnError: false);
    var both = new[] { lead, partner };
    var noRoom = both.All(c => c.Room == 0 && !c.Ended);
    var practiceOk = both.All(c => c.Practice.Count == 4
        && c.Practice.Count(x => x.Group == 0) == 2 && c.Practice.Count(x => x.Group == 1) == 2
        && c.PracticeRoom != 0 && IsWaitingPractice(c.PracticeRoom));
    var samePracticeRoom = lead.PracticeRoom != 0 && lead.PracticeRoom == partner.PracticeRoom;
    Check("S-pair-same-home Team Up: WAIT 4-client CPU practice, no room committed",
        noRoom && practiceOk && samePracticeRoom,
        $"pracRoom={lead.PracticeRoom} practice={string.Join(",", lead.Practice.Select(x => $"{x.Node}/g{x.Group}"))} room={lead.Room}");
    var lead2 = await NewCab(servers[0], shop, 14);
    var partner2 = await NewCab(servers[0], shop, 14);
    await EnterTeam(lead2, partner2, 14);
    var all = new[] { lead, partner, lead2, partner2 };
    await Poll(all, 16, endOnError: false);
    var sameRoom = all.All(c => c.Room != 0 && c.Room == lead.Room);
    var fourHumans = lead.Roster.Count == 4 && lead.Roster.Count(x => x.Group == 0) == 2 && lead.Roster.Count(x => x.Group == 1) == 2
        && lead.Roster.All(x => all.Select(c => c.Node).Contains(x.Node));
    Check("S-pair-same-home a second team commits one local 4-human room (not a practice id)",
        sameRoom && fourHumans && !IsFed(lead.Room) && !IsWaitingPractice(lead.Room),
        D(all) + " roster=" + string.Join(",", lead.Roster.Select(x => $"{x.Node}/g{x.Group}")));
    await Cancel(all);
}

// ---- status counters + log lines on the hosts ----
{
    var total = 0;
    foreach (var s in servers) total += (await GetJson(s.Url + "/fed/v1/status"))?["inStore"]?["matches"]?.GetValue<int>() ?? 0;
    Check("status: in-store cross rooms counted once per room (S1, S3 x2, S4; S-pair is class-team and must not add an in-store match from the wait)", total == 4, "sum of inStore.matches = " + total);
    var logs = servers.SelectMany(s => File.ReadAllLines(Path.Combine(s.Dir, "stdout.log"))).ToList();
    var fedLines = logs.Where(l => l.Contains("INSTORE-FED room=")).ToList();
    Check("INSTORE-FED log lines carry no shop IP", fedLines.Count > 0 && !fedLines.Any(l => l.Contains("198.51.100.")), $"{fedLines.Count} lines");
    var errs = logs.Count(l => l.Contains("[ERR]") || l.Contains(" ERR ") || l.Contains("[FTL]") || l.StartsWith("ERR "));
    Check("no ERR/FTL lines in any server log", errs == 0, errs + " lines");
}

// ---- S7: C restarts with SharedInStore off (an operator who did not opt in) ----
{
    var c = servers[2];
    Process.Start("kill", $"-TERM {c.Proc.Id}")!.WaitForExit();
    if (!c.Proc.WaitForExit(20000)) c.Proc.Kill(true);
    WriteConfig(c, false);
    Start(c);
    await WaitHttp(c.Url + "/status");
    await WaitFor(async () => (await GetJson(servers[0].Url + "/fed/v1/status"))?["inStore"]?["peers"]?.GetValue<int>() == 1, 30);
    var st = await GetJson(c.Url + "/fed/v1/status");
    Check("S7 C restarted with SharedInStore off: A sees 1 in-store peer, C reports enabled=false",
        st?["inStore"]?["enabled"]?.GetValue<bool>() == false, st?["inStore"]?.ToJsonString() ?? "-");
    var shop = ShopIp(); shopLan++;
    var cabs = new List<Cab> { await NewCab(servers[0], shop), await NewCab(servers[0], shop), await NewCab(servers[1], shop), await NewCab(servers[2], shop) };
    foreach (var x in cabs) await Enter(x);
    await Poll(cabs, 12);
    Check("S7 shop on A,A,B,C with C opted out: no room yet (C's cab is never shared)", cabs.All(x => x.Room == 0), D(cabs));
    var fifth = await NewCab(servers[1], shop);
    await Enter(fifth);
    var four = cabs.Take(3).Append(fifth).ToList();
    await Poll(four.Append(cabs[3]), 15);
    Check("S7 a 4th cab of the shop on B: A,A,B,B make the room, C's cab stays out", OneRoom(four, out var why) && cabs[3].Room == 0, why + " | C cab " + D(new[] { cabs[3] }));
    await Cancel(cabs);
}

// ---- S8 [2026-11-26 peer refresh]: tonight's live rollout. All three off, then SharedInStore on with one restart each in
// the live order (B=Paris, C=Taipei, A=LA). Before the fix, B and C kept stale peer descriptors for up to 30 min. ----
{
    async Task Restart(Srv x, bool inStore)
    {
        Process.Start("kill", $"-TERM {x.Proc.Id}")!.WaitForExit();
        if (!x.Proc.WaitForExit(20000)) x.Proc.Kill(true);
        WriteConfig(x, inStore);
        Start(x);
        await WaitHttp(x.Url + "/status");
    }
    async Task<string> PeerCounts() { var l = new List<string>(); foreach (var x in servers) l.Add($"{x.Name}={(await GetJson(x.Url + "/fed/v1/status"))?["inStore"]?["peers"]?.GetValue<int>()}"); return string.Join(" ", l); }
    foreach (var x in servers) await Restart(x, false);
    await Task.Delay(3000);
    var order = new[] { servers[1], servers[2], servers[0] };
    foreach (var x in order) { await Restart(x, true); await Task.Delay(2500); }
    var t0 = clock.Elapsed.TotalSeconds;
    var ok = await WaitFor(async () => { foreach (var x in servers) if ((await GetJson(x.Url + "/fed/v1/status"))?["inStore"]?["peers"]?.GetValue<int>() != 2) return false; return true; }, 15);
    var took = clock.Elapsed.TotalSeconds - t0;
    Check("S8 off -> on with one restart each (B, C, A): every server sees 2 in-store peers within 15 s of the last restart",
        ok, $"{(ok ? $"after {took:0.0}s" : "timeout")}: {await PeerCounts()}");
    var reread = servers.Sum(x => File.ReadAllLines(Path.Combine(x.Dir, "stdout.log")).Count(l => l.Contains("re-reading") && l.Contains("descriptor")));
    Check("S8 peers re-read a restarted peer's descriptor (log)", reread > 0, reread + " lines");
    var shop = ShopIp(); shopLan++;
    var cabs = new List<Cab> { await NewCab(servers[0], shop), await NewCab(servers[0], shop), await NewCab(servers[2], shop), await NewCab(servers[1], shop) };
    foreach (var x in cabs) await Enter(x);
    await Poll(cabs, 12);
    Check("S8 then one shop on A,A,C,B: one cross-server room", OneRoom(cabs, out var why8), why8);
    await Cancel(cabs);
    // a plain restart of the host (no setting change): the others notice within one round
    await Restart(servers[0], true);
    var t1 = clock.Elapsed.TotalSeconds;
    var ok2 = await WaitFor(async () => { foreach (var x in servers) if ((await GetJson(x.Url + "/fed/v1/status"))?["inStore"]?["peers"]?.GetValue<int>() != 2) return false; return true; }, 15);
    Check("S8 plain restart of A: all still see 2 in-store peers", ok2, $"{clock.Elapsed.TotalSeconds - t1:0.0}s: {await PeerCounts()}");
    var cabs2 = new List<Cab> { await NewCab(servers[1], shop), await NewCab(servers[2], shop), await NewCab(servers[0], shop), await NewCab(servers[1], shop) };
    foreach (var x in cabs2) await Enter(x);
    await Poll(cabs2, 12);
    Check("S8 after A's restart, one shop on B,C,A,B: one cross-server room", OneRoom(cabs2, out var why9), why9);
    await Cancel(cabs2);
    var logs = servers.SelectMany(x => File.ReadAllLines(Path.Combine(x.Dir, "stdout.log"))).ToList();
    var errs = logs.Count(l => l.Contains("[ERR]") || l.Contains(" ERR ") || l.Contains("[FTL]") || l.StartsWith("ERR "));
    Check("S8 no ERR/FTL lines in any server log", errs == 0, errs + " lines");
}

done:
if (onlyS1)
{
    var logs = servers.SelectMany(s => File.ReadAllLines(Path.Combine(s.Dir, "stdout.log"))).Where(l => l.Contains("INSTORE-FED") && l.Contains("NodeIdRanges")).ToList();
    Check("node-id clash warning logged", !nodeRanges ? logs.Count > 0 : logs.Count == 0, logs.FirstOrDefault() ?? "none");
}
foreach (var s in servers) { try { Process.Start("kill", $"-TERM {s.Proc.Id}")!.WaitForExit(); s.Proc.WaitForExit(20000); } catch { } }
var md = new System.Text.StringBuilder();
md.AppendLine($"# in-store federation simulation {DateTime.Now:yyyy-MM-dd HH:mm} (box, 3 matchmakers on 127.0.0.1)\n");
md.AppendLine("| check | result | detail |\n|---|---|---|");
foreach (var r in rows) md.AppendLine($"| {r.Name} | {(r.Pass ? "PASS" : "**FAIL**")} | {r.Detail.Replace("|", "/")} |");
md.AppendLine($"\n{rows.Count(r => r.Pass)} pass, {rows.Count(r => !r.Pass)} fail");
File.WriteAllText(outFile, md.ToString());
Log($"===== {rows.Count(r => r.Pass)} pass, {rows.Count(r => !r.Pass)} fail ({outFile})");
return rows.All(r => r.Pass) ? 0 : 1;

// ================= helpers =================

async Task<string> HostOf(uint room)
{
    foreach (var s in servers)
    {
        var log = File.ReadAllText(Path.Combine(s.Dir, "stdout.log"));
        if (log.Contains($"XMATCH room={room} ") && log.Contains("committed (host)") &&
            log.Split('\n').Any(l => l.Contains($"XMATCH room={room} ") && l.Contains("committed (host)"))) return s.Name;
    }
    return "?";
}

void WriteConfig(Srv s, bool inStore)
{
    var root = JsonNode.Parse(File.ReadAllText(Path.Combine(bin, "Configurations", "server.json")).TrimStart('\uFEFF'))!.AsObject();
    var c = root["CardServerConfig"]!.AsObject();
    c["ServerName"] = "SIM-" + s.Name;
    var om = c["OnlineMatching"]!.AsObject();
    om["Enabled"] = true; om["MatchUrl"] = s.Url + "/match"; om["VerboseLog"] = true; om["RematchCooldownSeconds"] = 0;
    om["StaleAfterSeconds"] = 30; om["SamePublicIpUseLan"] = true; om["InStoreScope"] = "Site";
    om["TeamUpWaitPracticeRoster"] = false;
    om["TeamUpWaitPracticeCpuBattle"] = true;
    om["TeamUpCancelGraceSeconds"] = 30;
    om["PairPracticeSearch"] = true; om["PairNeverCpu"] = true;
    // live trio values (2026-11-25): NoCpuPartner on, in-store fill 3 s, CrossWorldTeamRooms off
    om["NoCpuPartner"] = true; om["InStoreFillAfterSeconds"] = 3; om["InStoreMaxFillWaitSeconds"] = 3; om["CrossWorldTeamRooms"] = false;
    c["OnlineTag"]!["ServerId"] = s.Block; c["OnlineTag"]!["TagSecret"] = s.Secret;
    c["Security"]!["AccessMode"] = "PublicMatchmaker"; c["Security"]!["ExemptLoopbackFromRateLimit"] = true;
    c["WebSetup"]!["Completed"] = true; c["WebSetup"]!["OpenSetupInBrowser"] = false;
    c["Leaderboard"]!["SubmitEnabled"] = false;
    c["ConnectionFilter"] = new JsonObject { ["Enabled"] = false };
    c["MasterServer"] = new JsonObject { ["Enabled"] = false };
    c["Federation"] = new JsonObject
    {
        ["Enabled"] = true, ["SharedQueues"] = true, ["SharedInStore"] = inStore, ["Name"] = "SIM " + s.Name, ["AllowHttpPeers"] = true,
        ["PublicUrl"] = s.Url, ["CrossServerAfterSeconds"] = 10, ["PushIntervalMs"] = 1000, ["DiscoverViaMasters"] = false, ["NodeIdRanges"] = nodeRanges,
        ["Peers"] = new JsonArray(servers.Where(p => p != s).Select(p => (JsonNode)new JsonObject
            { ["ServerId"] = p.Key.ServerId, ["Name"] = p.Name, ["Url"] = p.Url, ["Enabled"] = true }).ToArray()),
    };
    WriteFresh(Path.Combine(s.Dir, "Configurations", "server.json"), root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    WriteFresh(Path.Combine(s.Dir, "Configurations", "kestrel.json"), new JsonObject
    {
        ["Kestrel"] = new JsonObject { ["Endpoints"] = new JsonObject { ["BaseServer"] = new JsonObject { ["Url"] = s.Url } } },
    }.ToJsonString());
}

void Start(Srv s)
{
    var psi = new ProcessStartInfo("dotnet", $"\"{Path.Combine(s.Dir, "Server-Infinite.dll")}\"")
    { WorkingDirectory = s.Dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
    psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
    var p = Process.Start(psi)!;
    var log = new StreamWriter(Path.Combine(s.Dir, "stdout.log"), append: true) { AutoFlush = true };
    p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
    p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine("ERR " + e.Data); };
    p.BeginOutputReadLine(); p.BeginErrorReadLine();
    s.Proc = p;
}

static void Sh(string f, string a) { var p = Process.Start(new ProcessStartInfo(f, a) { RedirectStandardOutput = true, RedirectStandardError = true })!; p.WaitForExit(); if (p.ExitCode != 0) throw new Exception($"{f} {a}: {p.StandardError.ReadToEnd()}"); }
static void WriteFresh(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); if (File.Exists(path)) File.Delete(path); File.WriteAllText(path, text); }
static uint Now() => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

static async Task<Response> Call(Srv s, Request req)
{
    using var ms = new MemoryStream();
    Serializer.Serialize(ms, req);
    try
    {
        using var content = new ByteArrayContent(ms.ToArray());
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/protobuf");
        using var resp = await s.Http.PostAsync("match", content);
        if (!resp.IsSuccessStatusCode) return null;
        return Serializer.Deserialize<Response>(await resp.Content.ReadAsStreamAsync());
    }
    catch (Exception) { return null; }
}

static async Task<JsonNode> GetJson(string url)
{
    try { using var h = new HttpClient { Timeout = TimeSpan.FromSeconds(5) }; return JsonNode.Parse(await h.GetStringAsync(url)); } catch { return null; }
}

static async Task WaitHttp(string url, int timeoutS = 120)
{
    using var h = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    var sw = Stopwatch.StartNew();
    while (sw.Elapsed.TotalSeconds < timeoutS)
    {
        try { var r = await h.GetAsync(url); if ((int)r.StatusCode < 500) return; } catch { }
        await Task.Delay(300);
    }
    throw new TimeoutException("not up: " + url);
}

static async Task<bool> WaitFor(Func<Task<bool>> cond, double timeoutS)
{
    var sw = Stopwatch.StartNew();
    while (sw.Elapsed.TotalSeconds < timeoutS) { if (await cond()) return true; await Task.Delay(500); }
    return false;
}

sealed class Srv
{
    public string Name, Dir, Secret = "sim-only-secret-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
    public int Port, Block;
    public FedKey Key = FedKey.Create();
    public Process Proc;
    public HttpClient Http;
    public string Url => $"http://127.0.0.1:{Port}";
}

sealed class Cab
{
    public Srv S;
    public string Shop, Lan;
    public uint World, Pilot, Node, Room;
    public double EnterT, MatchT;
    public bool Ended;
    public ErrorCode? EnterCode, EndCode;
    public List<(uint Group, uint Node, string Ip)> Roster = new();
    public List<(uint Group, uint Node, string Ip)> Practice = new();
    public uint PracticeRoom;
}
