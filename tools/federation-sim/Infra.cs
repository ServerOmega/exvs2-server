// exvs2-lobbies 2026-11-20 federation sim: processes, configs and the latency proxy.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Exvs2.Master.Protocol;

/// <summary>One matchmaker (Server-Infinite) instance.</summary>
sealed class Srv
{
    public string Name, Kind, Region, Dir, Bin;
    public int Port, Probe, Block;
    public FedKey Key;
    public Process Proc;
    public HttpClient Http;
    public string Url => $"http://127.0.0.1:{Port}";
    public string Id => Key?.ServerId ?? "-";
    public override string ToString() => Name;
}

/// <summary>One master server instance.</summary>
sealed class Mst
{
    public string Name, Kind, Dir, Bin;
    public int Port;
    public Process Proc;
    public string Url => $"http://127.0.0.1:{Port}";
}

static class Procs
{
    public static readonly List<Process> All = new();

    public static Process Start(string dir, string dll, string logName)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{Path.Combine(dir, dll)}\"")
        {
            WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        var p = Process.Start(psi)!;
        var log = new StreamWriter(Path.Combine(dir, logName), append: true) { AutoFlush = true };
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.WriteLine("ERR " + e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        lock (All) All.Add(p);
        return p;
    }

    public static void Kill(Process p)
    {
        if (p == null) return;
        try { if (!p.HasExited) { p.Kill(entireProcessTree: true); p.WaitForExit(5000); } } catch { }
    }

    public static void KillAll() { lock (All) foreach (var p in All) Kill(p); }

    public static async Task WaitHttp(string url, int timeoutS = 60)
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

    public static void Run(string file, string args, string cwd)
    {
        var p = Process.Start(new ProcessStartInfo(file, args) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new Exception($"{file} {args}: exit {p.ExitCode}: {o}");
    }

    /// <summary>Copy of a published build; the config files get replaced.</summary>
    public static void CloneBuild(string from, string to)
    {
        if (Directory.Exists(to)) Directory.Delete(to, true);
        Run("cp", $"-a \"{from}\" \"{to}\"", "/");
    }

    public static void WriteFresh(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) File.Delete(path);   // never write through a hard link into the shared build
        File.WriteAllText(path, text);
    }
}

/// <summary>
/// TCP proxy that delays every chunk by DelayMs in each direction (the box has no tc/netem). Faults:
/// Down (refuse and cut), and a request inspector that can cut a connection or run an action when it sees a request line.
/// </summary>
sealed class DelayProxy
{
    public readonly string Name;
    public readonly int Port, TargetPort;
    public int DelayMs;
    public volatile bool Down;
    /// <summary>Called with the text of each client-to-server chunk; return true to cut that connection (request lost).</summary>
    public Func<string, bool> Inspect;
    public long Requests, Cut;
    private readonly TcpListener _l;
    private readonly List<TcpClient> _open = new();
    private readonly CancellationTokenSource _cts = new();

    public DelayProxy(string name, int port, int targetPort, int delayMs)
    {
        Name = name; Port = port; TargetPort = targetPort; DelayMs = delayMs;
        _l = new TcpListener(IPAddress.Loopback, port);
        _l.Start();
        _ = AcceptLoop();
    }

    public string Url => $"http://127.0.0.1:{Port}";

    public void CutAll()
    {
        lock (_open) { foreach (var c in _open) try { c.Close(); } catch { } _open.Clear(); }
    }

    public void Stop() { _cts.Cancel(); try { _l.Stop(); } catch { } CutAll(); }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _l.AcceptTcpClientAsync(_cts.Token); } catch { return; }
            if (Down) { c.Close(); continue; }
            _ = Handle(c);
        }
    }

    private async Task Handle(TcpClient client)
    {
        var up = new TcpClient();
        try { await up.ConnectAsync(IPAddress.Loopback, TargetPort); }
        catch { client.Close(); up.Dispose(); return; }
        client.NoDelay = true; up.NoDelay = true;
        lock (_open) { _open.Add(client); _open.Add(up); }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        void CutBoth() { Interlocked.Increment(ref Cut); try { client.Close(); } catch { } try { up.Close(); } catch { } cts.Cancel(); }
        var a = Pump(client.GetStream(), up.GetStream(), true, CutBoth, cts.Token);
        var b = Pump(up.GetStream(), client.GetStream(), false, CutBoth, cts.Token);
        await Task.WhenAny(a, b);
        await Task.Delay(50);
        try { client.Close(); } catch { }
        try { up.Close(); } catch { }
        lock (_open) { _open.Remove(client); _open.Remove(up); }
    }

    private async Task Pump(NetworkStream from, NetworkStream to, bool upstream, Action cut, CancellationToken ct)
    {
        var ch = Channel.CreateUnbounded<(long Due, byte[] Data)>();
        var sw = Stopwatch.StartNew();
        var writer = Task.Run(async () =>
        {
            try
            {
                await foreach (var (due, data) in ch.Reader.ReadAllAsync(ct))
                {
                    var wait = due - sw.ElapsedMilliseconds;
                    if (wait > 0) await Task.Delay((int)wait, ct);
                    if (Down) { cut(); return; }
                    await to.WriteAsync(data, ct);
                }
                to.Socket.Shutdown(SocketShutdown.Send);
            }
            catch { }
        });
        var buf = new byte[65536];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var n = await from.ReadAsync(buf, ct);
                if (n == 0) break;
                if (Down) { cut(); break; }
                var data = buf.AsSpan(0, n).ToArray();
                if (upstream)
                {
                    var text = Encoding.ASCII.GetString(data, 0, Math.Min(n, 200));
                    if (text.StartsWith("POST ", StringComparison.Ordinal) || text.StartsWith("GET ", StringComparison.Ordinal)) Interlocked.Increment(ref Requests);
                    if (Inspect != null && Inspect(text)) { cut(); break; }
                }
                ch.Writer.TryWrite((sw.ElapsedMilliseconds + DelayMs, data));
            }
        }
        catch { }
        ch.Writer.TryComplete();
        try { await writer; } catch { }
    }
}

static class Configs
{
    public static JsonObject ServerJson(string publishedDir, Srv s, double crossAfter, double[] steps, JsonObject federation, JsonObject master)
    {
        var text = File.ReadAllText(Path.Combine(publishedDir, "Configurations", "server.json")).TrimStart('\uFEFF');
        var root = JsonNode.Parse(text)!.AsObject();
        var c = root["CardServerConfig"]!.AsObject();
        c["ServerName"] = "SIM-" + s.Name;
        c["RegionCode"] = s.Region;
        var om = c["OnlineMatching"]!.AsObject();
        om["Enabled"] = true;
        om["MatchUrl"] = s.Url + "/match";
        om["FillAfterSeconds"] = 30; om["MaxFillWaitSeconds"] = 30;
        om["StaleAfterSeconds"] = 30;
        om["VerboseLog"] = true;
        om["RematchCooldownSeconds"] = 0;
        var tag = c["OnlineTag"]!.AsObject();
        tag["ServerId"] = s.Block;
        tag["TagSecret"] = "sim-only-secret";
        c["Security"]!.AsObject()["AccessMode"] = "PublicMatchmaker";
        c["Security"]!.AsObject()["ExemptLoopbackFromRateLimit"] = true;
        c["WebSetup"]!.AsObject()["Completed"] = true;
        c["WebSetup"]!.AsObject()["OpenSetupInBrowser"] = false;
        c["Leaderboard"]!.AsObject()["SubmitEnabled"] = false;
        c["ConnectionFilter"] = new JsonObject
        {
            ["Enabled"] = true, ["RequireVerifiedWired"] = true, ["AllowNeverWiden"] = true, ["RegionFilter"] = true,
            ["WidenSteps"] = new JsonArray(steps.Select(x => (JsonNode)x).ToArray()),
            ["Bars"] = new JsonObject { ["FilterEnabled"] = true, ["ShowOnPlayerList"] = true },
            ["Probe"] = new JsonObject { ["Enabled"] = true, ["Port"] = s.Probe, ["IntervalMs"] = 200, ["MinSamples"] = 20, ["WindowSeconds"] = 30, ["MinLostForVerdict"] = 3 },
        };
        c["MasterServer"] = master;
        if (federation != null) c["Federation"] = federation;
        return root;
    }

    public static string Kestrel(int port) => new JsonObject
    {
        ["Kestrel"] = new JsonObject { ["Endpoints"] = new JsonObject { ["BaseServer"] = new JsonObject { ["Url"] = $"http://127.0.0.1:{port}" } } },
    }.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

    public static string MasterSettings(int port, string dataDir) => new JsonObject
    {
        ["Logging"] = new JsonObject { ["LogLevel"] = new JsonObject { ["Default"] = "Information", ["Microsoft.AspNetCore"] = "Warning" } },
        ["Kestrel"] = new JsonObject { ["Endpoints"] = new JsonObject { ["Http"] = new JsonObject { ["Url"] = $"http://127.0.0.1:{port}" } } },
        ["Master"] = new JsonObject
        {
            ["DataDir"] = dataDir, ["HeartbeatSeconds"] = 30, ["StaleAfterSeconds"] = 95, ["MaxServers"] = 50,
            ["ListCacheSeconds"] = 0, ["ListRequestsPerMinute"] = 6000, ["ListBurst"] = 1000,
            ["HeartbeatsPerMinutePerServer"] = 120, ["HeartbeatBurstPerServer"] = 20,
            ["SignedRequestsPerMinutePerIp"] = 6000, ["SignedBurstPerIp"] = 1000, ["AuthFailuresPerMinutePerIp"] = 600,
            ["AllowPrivateEndpoints"] = true, ["VerifyEndpoints"] = false, ["PublicPage"] = true,
        },
    }.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
}
