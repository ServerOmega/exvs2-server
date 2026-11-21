// Connection-filter simulation: 4 fake players with mixed connections against a LOCAL matchmaker.
// Usage: dotnet run -- <base http url> <tag secret> [udp probe port]
// Each player reports presence (connection + filter), answers the server's UDP link probes the way its link would
// (wired: instant echo; "wired" claim on a jittery link: random 0-60 ms delay; Wi-Fi: random delay + loss),
// then searches 1on1 (world 20). Prints who was matched with whom and the server's view of each player.
using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using nue.protocol.mms;
using ProtoBuf;

var baseUrl = args.Length > 0 ? args[0].TrimEnd('/') : "http://127.0.0.1:28390";
var secret = args.Length > 1 ? args[1] : "sim-only-secret";
var probePort = args.Length > 2 ? int.Parse(args[2]) : 28391;
var http = new HttpClient { BaseAddress = new Uri(baseUrl + "/") };
http.DefaultRequestHeaders.Add("X-Tag-Secret", secret);

var players = new[]
{
    new P("Ayu", 3_000_001, "wired", "wired-only", Link.Stable),
    new P("Ben", 3_000_002, "wired", "anyone", Link.Jittery),     // claims wired, link behaves like Wi-Fi
    new P("Cho", 3_000_003, "wifi", "anyone", Link.Wifi),
    new P("Dev", 3_000_004, "wired", "wired-only", Link.Stable),
};

using var cts = new CancellationTokenSource();
var echoes = new List<Task>();
foreach (var p in players)
{
    var j = await Presence(p);
    p.Session = j?["probe"]?["session"]?.GetValue<string>();
    if (p.Session is null) { Console.WriteLine($"{p.Name}: matchmaker sent no probe session (filter off?)"); continue; }
    echoes.Add(Echo(p, cts.Token));
}
Console.WriteLine("probing links (server-timed echoes)...");
await Task.Delay(TimeSpan.FromSeconds(6));
foreach (var p in players)
{
    var j = await Presence(p);
    var c = j?["connection"];
    Console.WriteLine($"  {p.Name,-4} reports {p.Conn,-6} filter {p.Filter,-17} -> server: probe {c?["probe"],-14} jitter {c?["jitterMs"],5} ms  spike {c?["spikeMs"],5} ms  loss {c?["lossPercent"],4}%  effective {c?["effective"]}");
}

// search: issue node ids, then enter 1on1 in order Ayu, Ben, Cho, Dev (Ayu+Ben would pair first without the filter)
uint now() => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
foreach (var p in players)
{
    var r = await Mms(new Request { Type = MethodType.IssueNodeId, RequestId = "i" + p.Pilot, issue_node_id = new Request.IssueNodeId { PcbSerial = "SIMPCB" + p.Pilot, LocId = "SIM" + p.Pilot, IssueAt = now() } });
    p.Node = r.issue_node_id.NodeIds[0];
}
foreach (var p in players)
{
    var cl = new Client { NodeId = p.Node, PcbSerial = "SIMPCB" + p.Pilot, LocId = "SIM" + p.Pilot, PrefCode = 13, NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent };
    cl.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
    var pl = new Player { BanapassportAmId = p.Pilot };
    pl.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
    pl.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
    var e = new Request.EntryMatching { ApplyId = 1, Myclient = cl, Myplayer = pl, MatchingTimeout = 60, EntryAt = now(), World = new World { MuchaGameId = "SBZ1", Version = 1, WorldId = 20 } };
    var r = await Mms(new Request { Type = MethodType.EntryMatching, RequestId = "e" + p.Pilot, entry_matching = e });
    Console.WriteLine($"{p.Name} searching 1on1: {r.Code}");
    await Task.Delay(300);
}
var rooms = new Dictionary<uint, List<string>>();
for (var t = 0; t < 15 && players.Any(p => p.Room == 0); t++)
{
    foreach (var p in players.Where(p => p.Room == 0))
    {
        var r = await Mms(new Request { Type = MethodType.CheckMatching, RequestId = "c" + p.Pilot, check_matching = new Request.CheckMatching { NodeId = p.Node, CheckAt = now() } });
        if (r.Code == ErrorCode.Success && r.check_matching?.RoomId > 0)
        {
            p.Room = r.check_matching.RoomId;
            rooms[p.Room] = r.check_matching.Clients.Select(c => players.First(x => x.Node == c.Client.NodeId).Name).ToList();
        }
    }
    await Task.Delay(1000);
}
Console.WriteLine("rooms:");
foreach (var (id, names) in rooms) Console.WriteLine($"  room {id}: {string.Join(" vs ", names)}");
foreach (var p in players.Where(p => p.Room == 0)) Console.WriteLine($"  {p.Name}: no room");
var pairs = rooms.Values.Select(n => string.Join("+", n.Order())).ToHashSet();
var ok = pairs.SetEquals(new[] { "Ayu+Dev", "Ben+Cho" });
Console.WriteLine(ok ? "RESULT: PASS (wired-only players met only each other; the jittery 'wired' claim was downgraded)" : "RESULT: FAIL " + string.Join(", ", pairs));
foreach (var p in players) try { await Mms(new Request { Type = MethodType.CancelMatching, RequestId = "x" + p.Pilot, cancel_matching = new Request.CancelMatching { NodeId = p.Node, ApplyId = 1, CancelAt = now() } }); } catch { }
cts.Cancel();
try { await Task.WhenAll(echoes); } catch { }
return ok ? 0 : 1;

async Task<JsonNode> Presence(P p)
{
    var resp = await http.PostAsJsonAsync("tag/presence", new { pilotId = p.Pilot, name = p.Name, hidden = false, connection = p.Conn, quality = "unknown", connFilter = p.Filter, probeSession = p.Session });
    resp.EnsureSuccessStatusCode();
    return JsonNode.Parse(await resp.Content.ReadAsStringAsync());
}

async Task<Response> Mms(Request req)
{
    using var ms = new MemoryStream();
    Serializer.Serialize(ms, req);
    using var content = new ByteArrayContent(ms.ToArray());
    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/protobuf");
    using var resp = await http.PostAsync("match", content);
    resp.EnsureSuccessStatusCode();
    return Serializer.Deserialize<Response>(await resp.Content.ReadAsStreamAsync());
}

async Task Echo(P p, CancellationToken ct)
{
    var token = Convert.FromHexString(p.Session);
    using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var to = new IPEndPoint(IPAddress.Loopback, probePort);
    byte[] Pkt(byte type, uint nonce) { var b = new byte[25]; "XLP1"u8.CopyTo(b); b[4] = type; token.CopyTo(b, 5); BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(21), nonce); return b; }
    var rnd = new Random((int)p.Pilot);
    _ = Task.Run(async () => { while (!ct.IsCancellationRequested) { try { await udp.SendAsync(Pkt(1, 0), to, ct); await Task.Delay(1000, ct); } catch { break; } } });
    while (!ct.IsCancellationRequested)
    {
        UdpReceiveResult r;
        try { r = await udp.ReceiveAsync(ct); } catch { break; }
        if (r.Buffer.Length != 25 || r.Buffer[4] != 2) continue;
        var nonce = BinaryPrimitives.ReadUInt32BigEndian(r.Buffer.AsSpan(21));
        int delay; bool drop;
        lock (rnd)
        {
            delay = p.Link switch { Link.Stable => 0, Link.Jittery => rnd.Next(0, 60), _ => rnd.Next(0, 80) };
            drop = p.Link == Link.Wifi && rnd.NextDouble() < 0.05;
        }
        if (drop) continue;
        _ = Task.Run(async () => { if (delay > 0) await Task.Delay(delay); try { await udp.SendAsync(Pkt(3, nonce), to); } catch { } });
    }
}

enum Link { Stable, Jittery, Wifi }
sealed class P(string name, uint pilot, string conn, string filter, Link link)
{
    public string Name = name; public uint Pilot = pilot; public string Conn = conn; public string Filter = filter; public Link Link = link;
    public string Session; public uint Node; public uint Room;
}
