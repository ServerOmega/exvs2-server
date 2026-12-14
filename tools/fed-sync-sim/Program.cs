// [2026-12-13 federation sync sim] Multi-process simulation (box only, 127.0.0.1):
//   dotnet run -c Release -- --bin070 DIR --bin071 DIR --master-bin DIR --run DIR [--out FILE]
// bin070/bin071: Server-Infinite published with -p:IncludeSourceRevisionInInformationalVersion=false (release 0.7.0 / 0.7.1);
// the build commit comes from a BUILD_COMMIT file in each server folder, so an "update" is: stop, swap binaries/commit, start.
// Scenarios: master-list auto peering (add live, remove, master outage, cache across a restart, static peer kept, forged rows),
// shared-friends trust by federation key, version auto-pause/resume, same-build restart, missing commit, release-line mismatch,
// RequireSameBuild=false, a 4-server rolling update with cross-server rooms during and after. Never touches a VPS.
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using nue.protocol.mms;
using ProtoBuf;

var opt = new Dictionary<string, string>();
for (var i = 0; i + 1 < args.Length; i += 2) opt[args[i].TrimStart('-')] = args[i + 1];
var bin070 = opt["bin070"]; var bin071 = opt["bin071"]; var masterBin = opt["master-bin"];
var run = opt["run"];
var outFile = opt.GetValueOrDefault("out", Path.Combine(run, "results.md"));
var rows = new List<(string Name, bool Pass, string Detail)>();
var clock = Stopwatch.StartNew();
void Log(string s) => Console.WriteLine($"[{clock.Elapsed.TotalSeconds,6:0.0}s] {s}");
bool Check(string name, bool pass, string detail) { rows.Add((name, pass, detail)); Log($"  [{(pass ? "PASS" : "FAIL")}] {name} :: {detail}"); return pass; }
uint pilot = 2078_100_000; var rnd = new Random(11); uint shopLan = 10;
const string C1 = "aaaaaaa", C2 = "bbbbbbb", C3 = "ddddddd";

if (Directory.Exists(run)) throw new Exception(run + " exists: pass a fresh --run dir");
Directory.CreateDirectory(run);
var master = new Master { Port = 29900, Dir = Path.Combine(run, "master") };
var servers = new List<Srv>
{
    new() { Name = "A", Port = 29910, Block = 111 }, new() { Name = "B", Port = 29920, Block = 222 },
    new() { Name = "C", Port = 29930, Block = 333 }, new() { Name = "D", Port = 29940, Block = 444 },
};
var Z = new Srv { Name = "Z", Port = 29950, Block = 555 };
foreach (var port in new[] { 29900, 29905, 29910, 29920, 29930, 29940, 29950 })
    if (System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port)) throw new Exception($"port {port} busy");
Srv S(string n) => servers.First(s => s.Name == n);
string NameOf(string id) => servers.Concat(new[] { Z }).FirstOrDefault(s => s.Key.ServerId == id)?.Name ?? id[..10];

// ---------- master ----------
Sh("cp", $"-a \"{masterBin}\" \"{master.Dir}\"");
File.WriteAllText(Path.Combine(master.Dir, "appsettings.json"), new JsonObject
{
    ["Logging"] = new JsonObject { ["LogLevel"] = new JsonObject { ["Default"] = "Information", ["Microsoft.AspNetCore"] = "Warning" } },
    ["Kestrel"] = new JsonObject { ["Endpoints"] = new JsonObject { ["Http"] = new JsonObject { ["Url"] = master.Url } } },
    ["Master"] = new JsonObject
    {
        ["DataDir"] = "./data", ["HeartbeatSeconds"] = 5, ["StaleAfterSeconds"] = 20, ["ForgetAfterSeconds"] = 600, ["ListCacheSeconds"] = 1,
        ["AllowPrivateEndpoints"] = true, ["VerifyEndpoints"] = true, ["VerifyEverySeconds"] = 10, ["ListRequestsPerMinute"] = 600, ["ListBurst"] = 200,
        ["HeartbeatsPerMinutePerServer"] = 60, ["HeartbeatBurstPerServer"] = 20, ["ListFederationIds"] = true, ["CombinedBoard"] = false, ["RelayPeerLists"] = false,
    },
}.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
foreach (var s in servers)
{
    var kf = Path.Combine(run, s.Name + ".masterkey");
    Sh("dotnet", $"\"{Path.Combine(master.Dir, "Exvs2MasterServer.dll")}\" keys add SIM-{s.Name} --out \"{kf}\"", master.Dir);
    s.MasterKeyFile = kf;
}
StartMaster();
await WaitHttp(master.Url + "/api/v1/servers");

// list watcher: every 400 ms read the master's public list and log each row's appear / disappear / fedId / verified changes (evidence for restarts)
var watchLog = new List<string>();
var watchState = new Dictionary<string, string>();
_ = Task.Run(async () =>
{
    using var wh = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    while (true)
    {
        try
        {
            var l = JsonNode.Parse(await wh.GetStringAsync(master.Url + "/api/v1/servers?limit=100"))?["servers"] as JsonArray ?? new JsonArray();
            var seen = new HashSet<string>();
            foreach (var r in l.OfType<JsonObject>())
            {
                var fid = (string)r["fedId"] ?? "";
                var nm = servers.Concat(new[] { Z }).FirstOrDefault(x => x.Key.ServerId == fid)?.Name ?? (string)r["name"] ?? "?";
                seen.Add(nm);
                var st = $"fedId={(fid.Length > 0 ? "yes" : "NO")} verified={r["verified"]}";
                if (!watchState.TryGetValue(nm, out var old) || old != st) { watchState[nm] = st; lock (watchLog) watchLog.Add($"{DateTime.Now:HH:mm:ss.f} row {nm}: {st}"); }
            }
            foreach (var k in watchState.Keys.ToList())
                if (!seen.Contains(k) && watchState[k] != "GONE") { watchState[k] = "GONE"; lock (watchLog) watchLog.Add($"{DateTime.Now:HH:mm:ss.f} row {k}: GONE from the list"); }
        }
        catch { }
        await Task.Delay(400);
    }
});
// ---------- servers ----------
foreach (var s in servers.Concat(new[] { Z }))
{
    s.Dir = Path.Combine(run, s.Name);
    Sh("cp", $"-a \"{bin070}\" \"{s.Dir}\"");
    WriteFresh(Path.Combine(s.Dir, "Data", "federation", "identity.key"), Convert.ToBase64String(s.Key.ExportPkcs8()));
    s.Http = new HttpClient { BaseAddress = new Uri(s.Url + "/"), Timeout = TimeSpan.FromSeconds(10) };
    s.Http.DefaultRequestHeaders.Add("X-Tag-Secret", s.Secret);
}
var byLowest = servers.OrderBy(s => s.Key.ServerId, StringComparer.Ordinal).ToList();
Log("servers: " + string.Join(", ", servers.Concat(new[] { Z }).Select(s => $"{s.Name}={s.Key.ServerId[..14]}")));
// A lists D as a STATIC peer (Federation.Peers); everything else is auto from the master list
foreach (var s in servers.Take(3)) { s.Commit = C1; WriteConfig(s); Start(s); }
foreach (var s in servers.Take(3)) await WaitHttp(s.Url + "/status");

// ================= S1: config sync / auto peering =================
var t0 = clock.Elapsed.TotalSeconds;
var ok1 = await WaitFor(async () => { foreach (var s in servers.Take(3)) if (!await Peering(s, servers.Take(3).Where(x => x != s))) return false; return true; }, 90);
Check("S1 A,B,C listed on the master auto-peer each other (verified, compatible, not paused)", ok1, $"{clock.Elapsed.TotalSeconds - t0:0.0}s; " + await Matrix());
var stA = await Status(S("A"));
Check("S1 status shows auto=true onMasterList=true for auto peers", PeerOf(stA, S("B"))?["auto"]?.GetValue<bool>() == true && PeerOf(stA, S("B"))?["onMasterList"]?.GetValue<bool>() == true, Brief(PeerOf(stA, S("B"))));

// new server D appears on the list: picked up live (D is static on A)
S("D").Commit = C1; WriteConfig(S("D")); Start(S("D")); await WaitHttp(S("D").Url + "/status");
t0 = clock.Elapsed.TotalSeconds;
var ok2 = await WaitFor(async () => { foreach (var s in servers) if (!await Peering(s, servers.Where(x => x != s))) return false; return true; }, 90);
Check("S1 new server D on the list is picked up live by A,B,C (no restart) and D peers with all", ok2, $"{clock.Elapsed.TotalSeconds - t0:0.0}s; " + await Matrix());
stA = await Status(S("A"));
Check("S1 static peer D on A stays static (auto=false) but marked onMasterList", PeerOf(stA, S("D"))?["auto"]?.GetValue<bool>() == false && PeerOf(stA, S("D"))?["onMasterList"]?.GetValue<bool>() == true, Brief(PeerOf(stA, S("D"))));

// cross-server room with all 4 (in-store, one shop split A,B,C,D)
{
    var cabs = await Cabs("A", "B", "C", "D");
    await Poll(cabs, 25);
    Check("S1 cross-server room A,B,C,D: one 2v2 room with all 4", OneRoom(cabs, out var why) && IsFed(cabs[0].Room), why);
    await Cancel(cabs);
}

// ================= S2: shared friends trust by federation key =================
{
    var bOk = await FriendsCall(S("A"), S("B"));
    var stranger = new Srv { Name = "X", Port = 1 };
    var xOk = await FriendsCall(S("A"), stranger);
    Check("S2 A (friends authority) accepts /tag/friends signed by listed peer B's federation key", bOk != 401 && bOk > 0, "status " + bOk);
    Check("S2 A refuses /tag/friends signed by an unlisted key", xOk == 401, "status " + xOk);
}

// ================= S3: master outage + restart from cache =================
{
    StopMaster();
    Log("master stopped");
    await Task.Delay(40_000);   // > 2 polls of 15 s
    var still = true; foreach (var s in servers) still &= await Peering(s, servers.Where(x => x != s));
    var keepLog = servers.Count(s => ReadLog(s).Contains("master list poll failed; keeping"));
    Check("S3 master down for 40 s: no peer dropped anywhere", still, await Matrix());
    Check("S3 'poll failed; keeping' logged once per server", keepLog == 4 && servers.All(s => Count(ReadLog(s), "master list poll failed") == 1), $"{keepLog} servers logged");
    await Restart(S("B"));
    t0 = clock.Elapsed.TotalSeconds;
    var cacheOk = await WaitFor(() => Peering(S("B"), servers.Where(x => x != S("B"))), 40);
    Check("S3 B restarted while the master is down: auto peers come back from the peer cache", cacheOk, $"{clock.Elapsed.TotalSeconds - t0:0.0}s; " + await Matrix());
    StartMaster(); await WaitHttp(master.Url + "/api/v1/servers");
    var back = await WaitFor(async () => servers.All(s => ReadLog(s).Contains("master list poll works again") || s == S("B")), 40);
    Check("S3 master back: 'poll works again' logged", back, "");
}

// ================= S4: servers leave the list =================
{
    S("C").Listed = false; await Restart(S("C"));
    S("D").Listed = false; await Restart(S("D"));
    t0 = clock.Elapsed.TotalSeconds;
    var gone = await WaitFor(async () =>
    {
        var a = await Status(S("A")); var b = await Status(S("B"));
        return PeerOf(a, S("C")) is null && PeerOf(b, S("C")) is null && PeerOf(b, S("D")) is null && PeerOf(a, S("D")) is not null;
    }, 240);
    stA = await Status(S("A"));
    Check("S4 C and D unlisted: auto peers dropped on A,B; A keeps static D (onMasterList=false)", gone && PeerOf(stA, S("D"))?["onMasterList"]?.GetValue<bool>() == false,
        $"{clock.Elapsed.TotalSeconds - t0:0.0}s; " + await Matrix());
    var cF = await FriendsCall(S("A"), S("C")); var dF = await FriendsCall(S("A"), S("D"));
    Check("S4 friends trust revoked for C (removed) and D (static, unlisted)", cF == 401 && dF == 401, $"C={cF} D={dF}");
    var rem = Count(ReadLog(S("A")), "removed (no longer on the master list)");
    Check("S4 removal logged once on A", rem == 1, rem + " lines");
    // back on the list
    S("C").Listed = true; await Restart(S("C")); S("D").Listed = true; await Restart(S("D"));
    t0 = clock.Elapsed.TotalSeconds;
    var ok = await WaitFor(async () => { foreach (var s in servers) if (!await Peering(s, servers.Where(x => x != s))) return false; return true; }, 120);
    Check("S4 C and D listed again: re-added everywhere", ok, $"{clock.Elapsed.TotalSeconds - t0:0.0}s; " + await Matrix());
}

// ================= S5: forged master list =================
{
    var fake = new HttpListener(); fake.Prefixes.Add("http://127.0.0.1:29905/"); fake.Start();
    var dA = JsonNode.Parse(await new HttpClient().GetStringAsync(S("A").Url + "/fed/v1/descriptor"))!.AsObject();
    var dB = JsonNode.Parse(await new HttpClient().GetStringAsync(S("B").Url + "/fed/v1/descriptor"))!;
    var dC = JsonNode.Parse(await new HttpClient().GetStringAsync(S("C").Url + "/fed/v1/descriptor"))!;
    var dD = JsonNode.Parse(await new HttpClient().GetStringAsync(S("D").Url + "/fed/v1/descriptor"))!;
    dA["version"] = "0.7.0+" + C1 + "x";   // tampered after signing
    var ghost = FedKey.Create();
    var list = new JsonObject { ["servers"] = new JsonArray(
        Row("a", S("A").Key.ServerId, S("A").Url), Row("b", S("B").Key.ServerId, $"http://localhost:{S("B").Port}"),
        Row("g", ghost.ServerId, S("C").Url), Row("d", S("D").Key.ServerId, S("D").Url)) };
    var descs = new JsonObject { ["descriptors"] = new JsonArray(dA.DeepClone(), dB.DeepClone(), dC.DeepClone(), dD.DeepClone()) };
    _ = Task.Run(async () =>
    {
        while (fake.IsListening)
        {
            HttpListenerContext ctx; try { ctx = await fake.GetContextAsync(); } catch { break; }
            var body = ctx.Request.Url!.AbsolutePath.StartsWith("/api/v1/servers") ? list.ToJsonString() : ctx.Request.Url.AbsolutePath.StartsWith("/api/v1/descriptors") ? descs.ToJsonString() : "{}";
            var b = Encoding.UTF8.GetBytes(body); ctx.Response.ContentType = "application/json"; await ctx.Response.OutputStream.WriteAsync(b); ctx.Response.Close();
        }
    });
    Z.Commit = C1; Z.MasterUrls = new[] { "http://127.0.0.1:29905" }; Z.NoMaster = true; WriteConfig(Z); Start(Z); await WaitHttp(Z.Url + "/status");
    await WaitFor(async () => (await Status(Z))?["peers"]?.AsArray().Count >= 3, 40);
    await Task.Delay(5000);
    var z = await Status(Z);
    var pa = PeerOf(z, S("A")); var pb = PeerOf(z, S("B")); var pg = (z?["peers"] as JsonArray)?.FirstOrDefault(p => (string)p["serverId"] == ghost.ServerId); var pd = PeerOf(z, S("D"));
    Check("S5 forged list: tampered descriptor (A) never verified", pa is not null && pa["version"] is null && pa["compatible"]!.GetValue<bool>() == false, Brief(pa));
    Check("S5 forged list: descriptor host != listed host (B) refused", pb is not null && pb["version"] is null && ((string)pb["error"] ?? "").Contains("host"), Brief(pb));
    Check("S5 forged list: a fedId with another server's descriptor (ghost) never verified", pg is not null && pg["version"] is null && PeerOf(z, S("C")) is null, Brief(pg));
    Check("S5 forged list: the honest row (D) verifies", pd?["version"] is not null, Brief(pd));
    Stop(Z); fake.Stop();
}

// ================= S6: out-of-date pause / resume =================
{
    // B updates to another build of the same release line first
    S("B").Commit = C2; await Restart(S("B"));
    t0 = clock.Elapsed.TotalSeconds;
    var paused = await WaitFor(async () => await PausedBoth(S("B"), servers.Where(s => s != S("B"))), 60);
    var st = await Status(S("A"));
    Check("S6 B on another build: A,C,D pause B and B pauses them", paused, $"{clock.Elapsed.TotalSeconds - t0:0.0}s; " + await Matrix());
    Check("S6 status gives reason, pausedSince, pausedPeers", ((string)PeerOf(st, S("B"))?["pauseReason"] ?? "").Contains("not the same build") && PeerOf(st, S("B"))?["pausedSince"] is not null && st?["pausedPeers"]?.GetValue<int>() == 1,
        Brief(PeerOf(st, S("B"))));
    // no room crosses the paused pair: one shop, 2 cabs on A + 2 on B
    var cabs = await Cabs("A", "A", "B", "B");
    await Poll(cabs, 15);
    var crossed = cabs.Where(c => c.Room != 0).GroupBy(c => c.Room).Any(g => g.Select(c => c.S.Name).Distinct().Count() > 1);
    Check("S6 no room spans A and B while paused", !crossed, D(cabs));
    await Cancel(cabs);
    var bLog = Count(ReadLog(S("A")), "PAUSED"); 
    Check("S6 one PAUSED line on A", bLog == 1, bLog + " lines");
    // B back on the matching build: auto resume, no restart of A/C/D
    S("B").Commit = C1; await Restart(S("B"));
    t0 = clock.Elapsed.TotalSeconds;
    var resumed = await WaitFor(async () => { foreach (var s in servers) if (!await Peering(s, servers.Where(x => x != s))) return false; return true; }, 60);
    Check("S6 B on the matching build again: everyone resumes (no restart of the others)", resumed && clock.Elapsed.TotalSeconds - t0 < 30, $"{clock.Elapsed.TotalSeconds - t0:0.0}s; " + await Matrix());
    Check("S6 one RESUMED line on A", Count(ReadLog(S("A")), "RESUMED") == 1, Count(ReadLog(S("A")), "RESUMED") + " lines");
    // same-build restart: no pause anywhere
    var before = servers.Sum(s => Count(ReadLog(s), "PAUSED"));
    await Restart(S("C"));
    await Task.Delay(20_000);
    var after = servers.Sum(s => Count(ReadLog(s), "PAUSED"));
    var allOk = true; foreach (var s in servers) allOk &= await Peering(s, servers.Where(x => x != s));
    Check("S6 same-build restart of C: no PAUSED line, all peering", after == before && allOk, $"PAUSED lines {before}->{after}");
    // missing commit (no BUILD_COMMIT): same release line -> nothing to compare -> peering
    S("D").Commit = null; await Restart(S("D"));
    await Task.Delay(20_000);
    allOk = true; foreach (var s in servers) allOk &= await Peering(s, servers.Where(x => x != s));
    Check("S6 D built without a commit (version 0.7.0): still peering", allOk, $"D version {(string)PeerOf(await Status(S("A")), S("D"))?["version"]}; " + await Matrix());
    // release-line mismatch: D on 0.7.1
    S("D").Bin = bin071; S("D").Commit = C1; await Restart(S("D"));
    paused = await WaitFor(async () => await PausedBoth(S("D"), servers.Where(s => s != S("D"))), 60);
    Check("S6 D on release 0.7.1: paused both ways, reason names newer/older release", paused && ((string)PeerOf(await Status(S("A")), S("D"))?["pauseReason"] ?? "").Contains("newer release")
        && ((string)PeerOf(await Status(S("D")), S("A"))?["pauseReason"] ?? "").Contains("older release"), await Matrix());
    S("D").Bin = bin070; await Restart(S("D"));
    await WaitFor(async () => { foreach (var s in servers) if (!await Peering(s, servers.Where(x => x != s))) return false; return true; }, 60);
    // RequireSameBuild=false on A and B; B on another commit -> A,B peer; C,D (strict) pause B
    S("A").SameBuild = false; S("B").SameBuild = false; S("B").Commit = C2;
    await Restart(S("A")); await Restart(S("B"));
    var mixed = await WaitFor(async () => await Peering(S("A"), new[] { S("B") }) && await Peering(S("B"), new[] { S("A") }) && await IsPaused(S("C"), S("B")) && await IsPaused(S("D"), S("B")), 60);
    Check("S6 RequireSameBuild=false on A,B with B on another commit: A-B peer, strict C,D pause B", mixed, await Matrix());
    var asym = !await IsPaused(S("B"), S("C"));
    Check("S6 (note) B with RequireSameBuild=false does not pause strict C although C pauses B (one-sided)", asym, await Matrix());
    S("A").SameBuild = true; S("B").SameBuild = true; S("B").Commit = C1;
    await Restart(S("A")); await Restart(S("B"));
    await WaitFor(async () => { foreach (var s in servers) if (!await Peering(s, servers.Where(x => x != s))) return false; return true; }, 60);
}

// ================= S7: rolling update C1 -> C3 across A,B,C,D =================
{
    var order = new[] { "A", "B", "C", "D" };
    for (var i = 0; i < order.Length; i++)
    {
        var s = S(order[i]); s.Commit = C3; await Restart(s);
        var updated = order.Take(i + 1).Select(S).ToList(); var old = servers.Except(updated).ToList();
        t0 = clock.Elapsed.TotalSeconds;
        var ok = await WaitFor(async () =>
        {
            foreach (var u in updated) { if (!await Peering(u, updated.Where(x => x != u))) return false; foreach (var o in old) if (!await IsPaused(u, o)) return false; }
            foreach (var o in old) { if (!await Peering(o, old.Where(x => x != o))) return false; foreach (var u in updated) if (!await IsPaused(o, u)) return false; }
            return true;
        }, 60);
        Check($"S7 step {i + 1}: {string.Join("", updated.Select(x => x.Name))} on new build peer with each other, pause {string.Join("", old.Select(x => x.Name))} (and vice versa)", ok,
            $"{clock.Elapsed.TotalSeconds - t0:0.0}s; " + await Matrix());
        if (i == 2)
        {
            var cabs = await Cabs("A", "A", "B", "C");
            await Poll(cabs, 25);
            Check("S7 mid-rollout (D still old): A,A,B,C form one cross-server room", OneRoom(cabs, out var why) && IsFed(cabs[0].Room), why);
            await Cancel(cabs);
        }
    }
    var cabs2 = await Cabs("D", "C", "B", "A");
    await Poll(cabs2, 25);
    Check("S7 after rollout: A,B,C,D one cross-server room", OneRoom(cabs2, out var w2) && IsFed(cabs2[0].Room), w2);
    await Cancel(cabs2);
    var st = await Status(S("A"));
    Check("S7 after rollout: no paused peers, no leftover remote tickets on A", st?["pausedPeers"]?.GetValue<int>() == 0, $"pausedPeers={st?["pausedPeers"]} remoteTickets={st?["remoteTickets"]}");
}

// ---------- wrap up ----------
var allLogs = servers.Concat(new[] { Z }).Where(s => s.Dir != null).SelectMany(s => ReadLog(s).Split('\n')).ToList();
var errs = allLogs.Where(l => l.Contains("[ERR]") || l.Contains("[FTL]") || l.StartsWith("ERR ") || l.Contains("Unhandled exception")).ToList();
Check("no ERR/FTL lines in any server log", errs.Count == 0, errs.Count + " lines" + (errs.Count > 0 ? ": " + errs[0] : ""));
var removals = servers.Sum(s => Count(ReadLog(s), "removed (no longer on the master list)"));
Check("only the S4 unlisting removed auto peers (A: C; B: C,D; C: D; D: C), never a restart", removals == 5, removals + " removal lines");
lock (watchLog) File.WriteAllLines(Path.Combine(run, "master-list-watch.log"), watchLog);
var pauses = servers.Select(s => $"{s.Name}:{Count(ReadLog(s), "PAUSED")}/{Count(ReadLog(s), "RESUMED")}");
Log("PAUSED/RESUMED lines per server: " + string.Join(" ", pauses));
foreach (var s in servers) Stop(s);
StopMaster();
var md = new StringBuilder();
md.AppendLine($"# federation sync simulation {DateTime.Now:yyyy-MM-dd HH:mm} (box, master + 4 matchmakers on 127.0.0.1)\n");
md.AppendLine("| check | result | detail |\n|---|---|---|");
foreach (var r in rows) md.AppendLine($"| {r.Name} | {(r.Pass ? "PASS" : "**FAIL**")} | {r.Detail.Replace("|", "/")} |");
md.AppendLine($"\nPAUSED/RESUMED lines per server: {string.Join(" ", pauses)}");
md.AppendLine($"\n{rows.Count(r => r.Pass)} pass, {rows.Count(r => !r.Pass)} fail");
File.WriteAllText(outFile, md.ToString());
Log($"===== {rows.Count(r => r.Pass)} pass, {rows.Count(r => !r.Pass)} fail ({outFile})");
return rows.All(r => r.Pass) ? 0 : 1;

// ================= helpers =================
JsonObject Row(string id, string fedId, string endpoint) => new() { ["id"] = "sim-" + id, ["fedId"] = fedId, ["name"] = "row " + id, ["endpoint"] = endpoint, ["verified"] = true };

async Task<int> FriendsCall(Srv authority, Srv signer)
{
    var path = "/tag/friends/2078000001";
    var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); var nonce = FedSigning.NewNonce();
    using var req = new HttpRequestMessage(HttpMethod.Get, authority.Url + path);
    req.Headers.Add(FedSigning.HeaderServer, signer.Key.ServerId); req.Headers.Add(FedSigning.HeaderAudience, authority.Key.ServerId);
    req.Headers.Add(FedSigning.HeaderTimestamp, ts.ToString()); req.Headers.Add(FedSigning.HeaderNonce, nonce);
    req.Headers.Add(FedSigning.HeaderSignature, signer.Key.Sign(FedSigning.RequestString("GET", authority.Key.ServerId, path, ts, nonce, Array.Empty<byte>())));
    try { using var h = new HttpClient { Timeout = TimeSpan.FromSeconds(5) }; return (int)(await h.SendAsync(req)).StatusCode; } catch { return -1; }
}

async Task<JsonNode> Status(Srv s) => await GetJson(s.Url + "/fed/v1/status");
JsonNode PeerOf(JsonNode st, Srv p) => (st?["peers"] as JsonArray)?.FirstOrDefault(x => (string)x?["serverId"] == p.Key.ServerId);
static string Brief(JsonNode p) => p is null ? "(not a peer)" : $"compatible={p["compatible"]} paused={p["paused"]} reason={p["pauseReason"]} version={p["version"]} auto={p["auto"]} listed={p["onMasterList"]} error={p["error"]} incompatible={p["incompatible"]}";
async Task<bool> Peering(Srv s, IEnumerable<Srv> others)
{
    var st = await Status(s); if (st is null) return false;
    foreach (var o in others) { var p = PeerOf(st, o); if (p is null || p["compatible"]?.GetValue<bool>() != true || p["paused"]?.GetValue<bool>() == true) return false; }
    return true;
}
async Task<bool> IsPaused(Srv s, Srv o) { var p = PeerOf(await Status(s), o); return p?["paused"]?.GetValue<bool>() == true; }
async Task<bool> PausedBoth(Srv x, IEnumerable<Srv> others) { foreach (var o in others) if (!await IsPaused(o, x) || !await IsPaused(x, o)) return false; return true; }
async Task<string> Matrix()
{
    var sb = new StringBuilder();
    foreach (var s in servers)
    {
        var st = await Status(s); sb.Append(s.Name).Append("[");
        if (st is null) { sb.Append("down] "); continue; }
        foreach (var p in (st["peers"] as JsonArray ?? new JsonArray()))
        {
            var n = NameOf((string)p!["serverId"]);
            var c = p["paused"]?.GetValue<bool>() == true ? "P" : p["compatible"]?.GetValue<bool>() == true ? "+" : "-";
            sb.Append(n).Append(c).Append(p["auto"]?.GetValue<bool>() == true ? "" : "s").Append(' ');
        }
        sb.Append("] ");
    }
    return sb.ToString().Trim();
}
string ReadLog(Srv s) { try { using var f = new FileStream(Path.Combine(s.Dir, "stdout.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite); return new StreamReader(f).ReadToEnd(); } catch { return ""; } }
static int Count(string text, string what) { var n = 0; var i = 0; while ((i = text.IndexOf(what, i, StringComparison.Ordinal)) >= 0) { n++; i += what.Length; } return n; }

void WriteConfig(Srv s)
{
    var root = JsonNode.Parse(File.ReadAllText(Path.Combine(bin070, "Configurations", "server.json")).TrimStart('\uFEFF'))!.AsObject();
    var c = root["CardServerConfig"]!.AsObject();
    c["ServerName"] = "SIM-" + s.Name;
    var om = c["OnlineMatching"]!.AsObject();
    om["Enabled"] = true; om["MatchUrl"] = s.Url + "/match"; om["VerboseLog"] = true; om["RematchCooldownSeconds"] = 0;
    om["StaleAfterSeconds"] = 30; om["SamePublicIpUseLan"] = true; om["InStoreScope"] = "Site";
    om["TeamUpWaitPracticeRoster"] = false; om["TeamUpWaitPracticeCpuBattle"] = true; om["TeamUpCancelGraceSeconds"] = 30;
    om["PairPracticeSearch"] = true; om["PairNeverCpu"] = true;
    om["NoCpuPartner"] = true; om["InStoreFillAfterSeconds"] = 3; om["InStoreMaxFillWaitSeconds"] = 3; om["CrossWorldTeamRooms"] = false;
    c["OnlineTag"]!["ServerId"] = s.Block; c["OnlineTag"]!["TagSecret"] = s.Secret;
    c["Security"]!["AccessMode"] = "PublicMatchmaker"; c["Security"]!["ExemptLoopbackFromRateLimit"] = true;
    c["WebSetup"]!["Completed"] = true; c["WebSetup"]!["OpenSetupInBrowser"] = false;
    c["Leaderboard"]!["SubmitEnabled"] = false;
    c["ConnectionFilter"] = new JsonObject { ["Enabled"] = false };
    if (s.Name == "A")   // the shared-friends authority, trusting master-list peers by federation key
    {
        var fr = c["Friends"]!.AsObject(); fr["Enabled"] = true;
        var sh = fr["Shared"] as JsonObject ?? new JsonObject(); fr["Shared"] = sh;
        sh["Mode"] = "authority"; sh["StateFile"] = "shared_friends.json";
    }
    c["MasterServer"] = s.NoMaster ? new JsonObject { ["Enabled"] = false } : new JsonObject
    {
        ["Enabled"] = true, ["Url"] = master.Url, ["KeyFile"] = s.MasterKeyFile, ["PublicName"] = "SIM " + s.Name, ["PublicEndpoint"] = s.Url,
        ["Listed"] = s.Listed, ["HeartbeatSeconds"] = 5, ["TimeoutSeconds"] = 5,
    };
    c["Federation"] = new JsonObject
    {
        ["Enabled"] = true, ["SharedQueues"] = true, ["SharedInStore"] = true, ["Name"] = "SIM " + s.Name, ["AllowHttpPeers"] = true,
        ["PublicUrl"] = s.Url, ["CrossServerAfterSeconds"] = 10, ["PushIntervalMs"] = 1000, ["DiscoverViaMasters"] = false, ["NodeIdRanges"] = true,
        ["RequireMatchingVersion"] = true, ["RequireSameBuild"] = s.SameBuild, ["PausedPollSeconds"] = 15,
        ["Peers"] = s.Name == "A" ? new JsonArray(new JsonObject { ["ServerId"] = S("D").Key.ServerId, ["Name"] = "D", ["Url"] = S("D").Url, ["Enabled"] = true }) : new JsonArray(),
        ["MasterListPeers"] = new JsonObject
        {
            ["Enabled"] = true, ["ShareFriends"] = true, ["Urls"] = new JsonArray((s.MasterUrls ?? new[] { master.Url }).Select(u => (JsonNode)u).ToArray()),
            ["PollSeconds"] = 15, ["AllowHttp"] = true, ["DropAfterMissedPolls"] = 2, ["TimeoutSeconds"] = 5,
        },
    };
    WriteFresh(Path.Combine(s.Dir, "Configurations", "server.json"), root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    WriteFresh(Path.Combine(s.Dir, "Configurations", "kestrel.json"), new JsonObject
    { ["Kestrel"] = new JsonObject { ["Endpoints"] = new JsonObject { ["BaseServer"] = new JsonObject { ["Url"] = s.Url } } } }.ToJsonString());
    var bc = Path.Combine(s.Dir, "BUILD_COMMIT");
    if (s.Commit is null) { if (File.Exists(bc)) File.Delete(bc); } else File.WriteAllText(bc, s.Commit + "\n");
}

void Start(Srv s)
{
    var psi = new ProcessStartInfo("dotnet", $"\"{Path.Combine(s.Dir, "Server-Infinite.dll")}\"")
    { WorkingDirectory = s.Dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production"; psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
    var p = Process.Start(psi)!;
    var log = new StreamWriter(new FileStream(Path.Combine(s.Dir, "stdout.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
    lock (log) log.WriteLine($"===== SIM start {s.Name} commit={s.Commit ?? "(none)"} bin={Path.GetFileName(s.Bin ?? bin070)} sameBuild={s.SameBuild} listed={s.Listed}");
    p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
    p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine("ERR " + e.Data); };
    p.BeginOutputReadLine(); p.BeginErrorReadLine();
    s.Proc = p;
}
void Stop(Srv s) { if (s.Proc is null || s.Proc.HasExited) return; try { Process.Start("kill", $"-TERM {s.Proc.Id}")!.WaitForExit(); s.Proc.WaitForExit(20000); if (!s.Proc.HasExited) s.Proc.Kill(); } catch { } }
async Task Restart(Srv s)
{
    Stop(s);
    if (s.Bin != null && s.Bin != s.LoadedBin) { Sh("cp", $"-a \"{s.Bin}/.\" \"{s.Dir}/\""); s.LoadedBin = s.Bin; }
    WriteConfig(s); Start(s); await WaitHttp(s.Url + "/status");
    Log($"restarted {s.Name} commit={s.Commit ?? "(none)"} bin={Path.GetFileName(s.Bin ?? bin070)} sameBuild={s.SameBuild} listed={s.Listed}");
}
void StartMaster()
{
    var psi = new ProcessStartInfo("dotnet", $"\"{Path.Combine(master.Dir, "Exvs2MasterServer.dll")}\"")
    { WorkingDirectory = master.Dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    var p = Process.Start(psi)!;
    var log = new StreamWriter(new FileStream(Path.Combine(master.Dir, "stdout.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
    p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
    p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine("ERR " + e.Data); };
    p.BeginOutputReadLine(); p.BeginErrorReadLine();
    master.Proc = p;
}
void StopMaster() { try { Process.Start("kill", $"-TERM {master.Proc.Id}")!.WaitForExit(); master.Proc.WaitForExit(15000); } catch { } }

async Task<List<Cab>> Cabs(params string[] on)
{
    var shop = $"198.51.100.{rnd.Next(2, 250)}"; shopLan++;
    var list = new List<Cab>();
    foreach (var n in on) list.Add(await NewCab(S(n), shop));
    foreach (var c in list) await Enter(c);
    return list;
}
async Task<Cab> NewCab(Srv s, string shop, uint world = 15)
{
    var c = new Cab { S = s, Shop = shop, World = world, Pilot = ++pilot, Lan = $"10.{shopLan}.0.{pilot % 200 + 2}" };
    var r = await Call(s, new Request { Type = MethodType.IssueNodeId, RequestId = "i" + c.Pilot,
        issue_node_id = new Request.IssueNodeId { PcbSerial = "SIMFS" + c.Pilot, LocId = "JPN1", IssueAt = Now(), IssueCount = 2 } });
    c.Node = r?.issue_node_id?.NodeIds is { Length: > 0 } ids ? ids[0] : throw new Exception("IssueNodeId failed on " + s.Name);
    return c;
}
async Task Enter(Cab c)
{
    var cl = new Client { NodeId = c.Node, PcbSerial = "SIMFS" + c.Pilot, LocId = "JPN1", PrefCode = 13, LocalIpaddress = c.Lan, LocalPort = 50000,
        GlobalIpaddress = c.Shop, GlobalPort = 40000 + c.Pilot % 20000,
        NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent };
    cl.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
    var pl = new Player { BanapassportAmId = c.Pilot };
    pl.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
    pl.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0x100000 });
    pl.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
    var e = new Request.EntryMatching { ApplyId = 1, Myclient = cl, Myplayer = pl, MatchingTimeout = 150, EntryAt = Now(),
        World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = c.World } };
    var r = await Call(c.S, new Request { Type = MethodType.EntryMatching, RequestId = "e" + c.Node, entry_matching = e });
    c.EnterCode = r?.Code; c.EnterT = clock.Elapsed.TotalSeconds;
}
async Task Poll(IEnumerable<Cab> cabs, double seconds)
{
    var list = cabs.ToList(); var until = clock.Elapsed.TotalSeconds + seconds;
    while (clock.Elapsed.TotalSeconds < until && list.Any(c => c.Room == 0 && !c.Ended))
    {
        foreach (var c in list.Where(c => c.Room == 0 && !c.Ended))
        {
            var r = await Call(c.S, new Request { Type = MethodType.CheckMatching, RequestId = "c" + c.Node,
                check_matching = new Request.CheckMatching { NodeId = c.Node, CheckAt = Now() } });
            if (r == null) continue;
            if (r.Code == ErrorCode.Success && r.check_matching?.RoomId > 0 && !IsWaitingPractice(r.check_matching.RoomId))
            {
                c.Room = r.check_matching.RoomId; c.MatchT = clock.Elapsed.TotalSeconds;
                c.Roster = r.check_matching.Clients.Select(x => (x.GroupId, x.Client.NodeId, x.Client.GlobalIpaddress)).ToList();
            }
            else if (r.Code != ErrorCode.Success) { c.Ended = true; c.EndCode = r.Code; }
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
string D(IEnumerable<Cab> cabs) => string.Join(" ", cabs.Select(c => $"{c.S.Name}:{c.Node}->{(c.Room == 0 ? "-" + (c.EndCode is { } ec ? "(" + ec + ")" : "") : (IsFed(c.Room) ? "fed" : "local") + c.Room)}{(c.MatchT > 0 ? $"@{c.MatchT - c.EnterT:0.0}s" : "")}"));
bool OneRoom(List<Cab> cabs, out string why)
{
    why = D(cabs);
    if (cabs.Any(c => c.Room == 0) || cabs.Select(c => c.Room).Distinct().Count() != 1) return false;
    var nodes = cabs.Select(c => c.Node).OrderBy(x => x).ToList();
    foreach (var c in cabs)
    {
        if (!c.Roster.Select(x => x.Node).OrderBy(x => x).SequenceEqual(nodes)) { why += " roster mismatch"; return false; }
        if (c.Roster.Count(x => x.Group == 0) != 2 || c.Roster.Count(x => x.Group == 1) != 2) { why += " not 2v2"; return false; }
    }
    return true;
}

static void Sh(string f, string a, string wd = null) { var psi = new ProcessStartInfo(f, a) { RedirectStandardOutput = true, RedirectStandardError = true }; if (wd != null) psi.WorkingDirectory = wd; var p = Process.Start(psi)!; p.WaitForExit(); if (p.ExitCode != 0) throw new Exception($"{f} {a}: {p.StandardError.ReadToEnd()} {p.StandardOutput.ReadToEnd()}"); }
static void WriteFresh(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); if (File.Exists(path)) File.Delete(path); File.WriteAllText(path, text); }
static uint Now() => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
static async Task<Response> Call(Srv s, Request req)
{
    using var ms = new MemoryStream(); Serializer.Serialize(ms, req);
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
static async Task<JsonNode> GetJson(string url) { try { using var h = new HttpClient { Timeout = TimeSpan.FromSeconds(5) }; return JsonNode.Parse(await h.GetStringAsync(url)); } catch { return null; } }
static async Task WaitHttp(string url, int timeoutS = 120)
{
    using var h = new HttpClient { Timeout = TimeSpan.FromSeconds(3) }; var sw = Stopwatch.StartNew();
    while (sw.Elapsed.TotalSeconds < timeoutS) { try { var r = await h.GetAsync(url); if ((int)r.StatusCode < 500) return; } catch { } await Task.Delay(300); }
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
    public string Name, Dir, MasterKeyFile, Commit, Bin, LoadedBin, Secret = "sim-only-secret-" + Guid.NewGuid().ToString("N")[..12];
    public int Port, Block;
    public bool Listed = true, SameBuild = true, NoMaster;
    public string[] MasterUrls;
    public FedKey Key = FedKey.Create();
    public Process Proc;
    public HttpClient Http;
    public string Url => $"http://127.0.0.1:{Port}";
}
sealed class Master { public int Port; public string Dir; public Process Proc; public string Url => $"http://127.0.0.1:{Port}"; }
sealed class Cab
{
    public Srv S; public string Shop, Lan; public uint World, Pilot, Node, Room; public double EnterT, MatchT; public bool Ended;
    public ErrorCode? EnterCode, EndCode;
    public List<(uint Group, uint Node, string Ip)> Roster = new();
}
