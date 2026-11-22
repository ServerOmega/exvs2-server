// exvs2-lobbies 2026-11-20 federation sim: fake cabinets (presence + UDP probe echo + /match protobuf).
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using nue.protocol.mms;
using ProtoBuf;

enum Link { Stable, Wifi, None }

sealed class Cab
{
    public Srv S;
    public uint Pilot;
    public string Name;
    public string Conn = "wired", Filter = "anyone";
    public int MinBars, DelayMs = 20;
    public bool NoWiden, SameRegion, StrictWired;
    public string Region;
    public Link Link = Link.Stable;
    public bool NoPresence;          // an old Client: no presence, no probe
    public uint World = 20;
    public long Attr2;               // world 5: pair key
    // server's view (from the presence reply)
    public string Session, Effective = "unknown", Pref = "anyone";
    public int Bars;
    public string Rtt;
    // match state
    public uint Node, ApplyId, Room;
    public List<uint> RoomNodes = new();
    public List<uint> RoomGroups = new();
    public double EnterT = -1, MatchT = -1;
    public ErrorCode LastCode;
    public bool Done;
    public CancellationTokenSource Stop = new();
    private UdpClient _udp;
    private CancellationTokenSource _echo;

    public string Label => $"{S.Name}:{Name}";
    public double Waited => MatchT >= 0 ? MatchT - EnterT : -1;
    public bool Cross => Room != 0 && (Room & 0x80000000) != 0;

    public void StartEcho(IPEndPoint to)
    {
        if (Session == null || Link == Link.None) return;
        _echo = new CancellationTokenSource();
        var ct = _echo.Token;
        _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var udp = _udp;
        var token = Convert.FromHexString(Session);
        var rnd = new Random((int)Pilot);
        _ = Task.Run(async () => { while (!ct.IsCancellationRequested) { try { await udp.SendAsync(Pkt(1, token, 0), to, ct); await Task.Delay(2000, ct); } catch { break; } } });
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult r;
                try { r = await udp.ReceiveAsync(ct); } catch { break; }
                if (r.Buffer.Length != 25 || r.Buffer[4] != 2) continue;
                var nonce = BinaryPrimitives.ReadUInt32BigEndian(r.Buffer.AsSpan(21));
                int delay; bool drop;
                lock (rnd)
                {
                    delay = Link == Link.Wifi ? DelayMs + rnd.Next(0, 80) : DelayMs;
                    drop = Link == Link.Wifi && rnd.NextDouble() < 0.05;
                }
                if (drop) continue;
                var pong = Pkt(3, token, nonce);
                _ = Task.Run(async () => { if (delay > 0) await Task.Delay(delay); try { await udp.SendAsync(pong, to); } catch { } });
            }
        });
    }

    public void StopEcho() { try { _echo?.Cancel(); _udp?.Dispose(); } catch { } _echo = null; _udp = null; }

    static byte[] Pkt(byte type, byte[] token, uint nonce)
    {
        var b = new byte[25];
        "XLP1"u8.CopyTo(b);
        b[4] = type;
        token.CopyTo(b, 5);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(21), nonce);
        return b;
    }
}

static class Mms
{
    public static long HttpErrors;
    static uint Now() => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public static HttpClient ClientFor(string baseUrl)
    {
        var h = new HttpClient { BaseAddress = new Uri(baseUrl + "/"), Timeout = TimeSpan.FromSeconds(10) };
        h.DefaultRequestHeaders.Add("X-Tag-Secret", "sim-only-secret");
        return h;
    }

    public static async Task<Response> Call(Srv s, Request req)
    {
        using var ms = new MemoryStream();
        Serializer.Serialize(ms, req);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var content = new ByteArrayContent(ms.ToArray());
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/protobuf");
                using var resp = await s.Http.PostAsync("match", content);
                if ((int)resp.StatusCode == 429) { await Task.Delay(1000); continue; }
                if (!resp.IsSuccessStatusCode) { Interlocked.Increment(ref HttpErrors); return null; }
                return Serializer.Deserialize<Response>(await resp.Content.ReadAsStreamAsync());
            }
            catch (Exception) { Interlocked.Increment(ref HttpErrors); await Task.Delay(300); }
        }
        return null;
    }

    public static async Task Presence(Cab c)
    {
        if (c.NoPresence) return;
        var body = new
        {
            pilotId = c.Pilot, name = c.Name, hidden = true, connection = c.Conn, quality = "unknown", connFilter = c.Filter,
            probeSession = c.Session, minBars = c.MinBars, noWiden = c.NoWiden, strictWired = c.StrictWired, region = c.Region, regionFilter = c.SameRegion ? "same" : "any",
        };
        try
        {
            var resp = await c.S.Http.PostAsJsonAsync("tag/presence", body);
            if (!resp.IsSuccessStatusCode) { Interlocked.Increment(ref HttpErrors); Console.WriteLine($"  presence {c.Label}: HTTP {(int)resp.StatusCode}"); return; }
            var j = JsonNode.Parse(await resp.Content.ReadAsStringAsync());
            c.Session = j?["probe"]?["session"]?.GetValue<string>() ?? c.Session;
            var conn = j?["connection"];
            c.Effective = conn?["effective"]?.ToString() ?? "unknown";
            c.Pref = conn?["pref"]?.ToString() ?? "anyone";
            c.Bars = conn?["bars"] is JsonValue bv && bv.TryGetValue<int>(out var bi) ? bi : 0;
            c.Rtt = conn?["rttMs"]?.ToString();
        }
        catch (Exception ex) { Interlocked.Increment(ref HttpErrors); Console.WriteLine($"  presence {c.Label}: {ex.GetType().Name}"); }
    }

    /// <summary>Presence + probe echo for every cab, refreshed every 20 s until the cab stops.</summary>
    public static async Task StartPresence(IEnumerable<Cab> cabs)
    {
        foreach (var c in cabs)
        {
            if (c.NoPresence) continue;
            await Presence(c);
            c.StartEcho(new IPEndPoint(IPAddress.Loopback, c.S.Probe));
            _ = Task.Run(async () => { while (!c.Stop.IsCancellationRequested) { try { await Task.Delay(20000, c.Stop.Token); await Presence(c); } catch { break; } } });
        }
    }

    public static async Task<bool> Issue(Cab c)
    {
        var r = await Call(c.S, new Request
        {
            Type = MethodType.IssueNodeId, RequestId = "i" + c.Pilot,
            issue_node_id = new Request.IssueNodeId { PcbSerial = "SIMFED" + c.Pilot, LocId = "SIMFED" + c.Pilot, IssueAt = Now(), IssueCount = 2 },
        });
        if (r?.issue_node_id?.NodeIds is not { Length: > 0 } ids) return false;
        c.Node = ids[0];
        return true;
    }

    static Client Cl(Cab c)
    {
        var cl = new Client
        {
            NodeId = c.Node, PcbSerial = "SIMFED" + c.Pilot, LocId = "SIMFED" + c.Pilot, PrefCode = 13,
            GlobalIpaddress = "127.0.0.1", GlobalPort = (uint)(40000 + c.Pilot % 20000),
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent,
        };
        cl.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return cl;
    }

    public static async Task<ErrorCode?> Enter(Cab c, Stopwatch clock)
    {
        c.ApplyId++;
        var pl = new Player { BanapassportAmId = c.Pilot };
        pl.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        pl.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = c.Attr2 });
        var e = new Request.EntryMatching
        {
            ApplyId = c.ApplyId, Myclient = Cl(c), Myplayer = pl, MatchingTimeout = 180, EntryAt = Now(),
            World = new World { MuchaGameId = "SBZ1", Version = 1, WorldId = c.World },
        };
        var r = await Call(c.S, new Request { Type = MethodType.EntryMatching, RequestId = "e" + c.Node, entry_matching = e });
        c.EnterT = clock.Elapsed.TotalSeconds;
        c.Room = 0; c.MatchT = -1; c.Done = false; c.RoomNodes.Clear(); c.RoomGroups.Clear();
        return r?.Code;
    }

    /// <summary>One CheckMatching poll. Returns true when the cab has a room (or the server ended its search).</summary>
    public static async Task<bool> Check(Cab c, Stopwatch clock)
    {
        if (c.Done) return true;
        var r = await Call(c.S, new Request
        {
            Type = MethodType.CheckMatching, RequestId = "c" + c.Node,
            check_matching = new Request.CheckMatching { NodeId = c.Node, CheckAt = Now() },
        });
        if (r is null) return false;
        c.LastCode = r.Code;
        if (r.Code == ErrorCode.Success && r.check_matching?.RoomId > 0)
        {
            c.Room = r.check_matching.RoomId;
            c.MatchT = clock.Elapsed.TotalSeconds;
            c.RoomNodes = r.check_matching.Clients.Select(x => x.Client.NodeId).ToList();
            c.RoomGroups = r.check_matching.Clients.Select(x => x.GroupId).ToList();
            c.Done = true;
            // [2026-11-22 bug hunt] the server matched on its CURRENT verdict (a probe can verify "wired" after the last
            // 20 s presence refresh): refresh the server's view now so the rule check doesn't use a stale "unknown"
            await Presence(c);
            return true;
        }
        if (r.Code != ErrorCode.Success) { c.Done = true; return true; }
        return false;
    }

    public static async Task Cancel(Cab c)
    {
        if (c.Node == 0) return;
        await Call(c.S, new Request
        {
            Type = MethodType.CancelMatching, RequestId = "x" + c.Node,
            cancel_matching = new Request.CancelMatching { NodeId = c.Node, ApplyId = c.ApplyId, CancelAt = Now() },
        });
    }
}

/// <summary>Mirror of the connection-filter rules (ServerInfinite.Matchmaking.ConnectionFilter) for checking rooms.</summary>
static class Rules
{
    public static int Kind(string s) => s == "wired" ? 2 : s == "wifi" ? 0 : 1;
    public static int Pref(string s) => s == "wired-only" ? 2 : s == "wired-or-unknown" ? 1 : 0;
    static bool Allows(int pref, int kind) => pref switch { 1 => kind != 0, 2 => kind == 2, _ => true };
    public static int Level(double waited, double[] steps) => steps.Count(s => waited >= s - 0.5);

    /// <summary>Connection filter with widening: each step loosens a preference one notch, the last step drops it.
    /// [2026-11-22 batch] never-widen no longer keeps the type; only strictWired (with wired-only) does.</summary>
    public static bool PairOk(Cab a, Cab b, double[] steps, double slack = 1.5)
    {
        int WPref(Cab c)
        {
            var p = Pref(c.Pref);
            if (c.StrictWired && p == 2) return p;
            var l = Level(c.Waited + slack, steps);
            return l >= steps.Length ? 0 : Math.Max(0, p - l);
        }
        return Allows(WPref(a), Kind(b.Effective)) && Allows(WPref(b), Kind(a.Effective));
    }

    /// <summary>Same-region-only widens at the first step (unless never-widen). No region = any.</summary>
    public static bool RegionOk(Cab a, Cab b, double[] steps, double slack = 1.5)
    {
        bool Strict(Cab c) => c.SameRegion && (c.NoWiden || Level(c.Waited + slack, steps) == 0);
        if (a.Region == null || b.Region == null || a.Region == b.Region) return true;
        return !Strict(a) && !Strict(b);
    }
}
