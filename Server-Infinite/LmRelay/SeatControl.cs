using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServerInfinite.LmRelay;

/// <summary>[exvs2-lobbies 2026-11-18] The hub's answer to a web seat change or seat status (exvs2-lm-standin
/// <c>relay seat-control --json</c>, v1). Never carries tokens, pair codes, paths or IPs.</summary>
public sealed record SeatControlReply(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("relayLm")] string? RelayLm = null,
    [property: JsonPropertyName("allow")] bool? Allow = null,
    [property: JsonPropertyName("configured")] bool? Configured = null,
    [property: JsonPropertyName("cabSeat")] int? CabSeat = null,
    [property: JsonPropertyName("cabRunning")] bool? CabRunning = null,
    [property: JsonPropertyName("holdSeconds")] int? HoldSeconds = null)
{
    [JsonIgnore] public HubError Error { get; init; }

    public static SeatControlReply Fail(HubError e, string message) => new(false, "HubDown", message) { Error = e };

    /// <summary>One JSON line from the CLI: a seat-control reply, or the CLI's {"ok":false,"error":..} line.</summary>
    public static SeatControlReply Parse(string text)
    {
        var line = (text ?? "").Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{'));
        if (line is null) return Fail(HubError.BadOutput, "no JSON from the relay program");
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                return Fail(err.GetString() switch { "auth" => HubError.Auth, "timeout" => HubError.Timeout, "unreachable" => HubError.Unreachable, _ => HubError.Failed }, "hub error");
            if (!root.TryGetProperty("status", out _)) return Fail(HubError.BadOutput, "relay program too old (no seat-control)");
            return JsonSerializer.Deserialize<SeatControlReply>(line) ?? Fail(HubError.BadOutput, "unreadable");
        }
        catch (JsonException) { return Fail(HubError.BadOutput, "unreadable"); }
    }
}

/// <summary>Asks the hub to read or set one relay's cab seat (the relay decides; see the stand-in's docs/RELAY.md §11).</summary>
public interface ISeatControl
{
    /// <summary>Configured on this server (control token file set and present).</summary>
    bool Available { get; }
    Task<SeatControlReply> StatusAsync(string relay, string? pairCode, CancellationToken ct);
    Task<SeatControlReply> SetAsync(string relay, string lmId, int seat, string? pairCode, CancellationToken ct);
}

public sealed class DisabledSeatControl : ISeatControl
{
    public bool Available => false;
    public Task<SeatControlReply> StatusAsync(string relay, string? pairCode, CancellationToken ct) =>
        Task.FromResult(SeatControlReply.Fail(HubError.NotConfigured, "seat change is not set up on this server"));
    public Task<SeatControlReply> SetAsync(string relay, string lmId, int seat, string? pairCode, CancellationToken ct) => StatusAsync(relay, pairCode, ct);
}

/// <summary>
/// Runs <c>RelayProgram relay seat-control --hub H --control-token-file F --target RELAY (--status | --lm ID --set N)
/// --pair-code-file TMP --json</c>. Started with an argument list (no shell); the pair code goes through a user-only
/// temp file deleted right after, so it never shows in a process list. Status replies are cached a few seconds per
/// relay (the LM page refreshes every 10 s); a set clears that relay's cache.
/// </summary>
public sealed class CliSeatControl : ISeatControl
{
    private readonly string _program, _hub, _tokenFile;
    private readonly TimeSpan _timeout, _statusFor;
    private readonly ConcurrentDictionary<string, (DateTime At, SeatControlReply Reply)> _cache = new();
    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    public CliSeatControl(string program, string hub, string controlTokenFile, TimeSpan timeout, TimeSpan statusCache)
    {
        _program = program; _hub = hub; _tokenFile = controlTokenFile;
        _timeout = timeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(15) : timeout;
        _statusFor = statusCache;
    }

    public bool Available => !string.IsNullOrWhiteSpace(_program) && !string.IsNullOrWhiteSpace(_hub)
                             && !string.IsNullOrWhiteSpace(_tokenFile) && File.Exists(_tokenFile) && File.Exists(_program);

    private static string Key(string relay, string? code) =>
        relay + "\n" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code ?? "")), 0, 8);

    public async Task<SeatControlReply> StatusAsync(string relay, string? pairCode, CancellationToken ct)
    {
        if (!Available) return SeatControlReply.Fail(HubError.NotConfigured, "seat change is not set up on this server");
        var key = Key(relay, pairCode);
        if (_cache.TryGetValue(key, out var hit) && UtcNow() - hit.At < _statusFor) return hit.Reply;
        var r = await RunAsync(new[] { "--target", relay, "--status" }, pairCode, ct);
        if (r.Error == HubError.None) _cache[key] = (UtcNow(), r);
        if (_cache.Count > 5000) _cache.Clear();
        return r;
    }

    public async Task<SeatControlReply> SetAsync(string relay, string lmId, int seat, string? pairCode, CancellationToken ct)
    {
        if (!Available) return SeatControlReply.Fail(HubError.NotConfigured, "seat change is not set up on this server");
        foreach (var k in _cache.Keys.Where(k => k.StartsWith(relay + "\n", StringComparison.Ordinal)).ToList()) _cache.TryRemove(k, out _);
        return await RunAsync(new[] { "--target", relay, "--lm", lmId, "--set", seat.ToString() }, pairCode, ct);
    }

    private async Task<SeatControlReply> RunAsync(string[] extra, string? pairCode, CancellationToken ct)
    {
        string? tmp = null;
        Process? p = null;
        try
        {
            var psi = new ProcessStartInfo(_program)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            foreach (var a in new[] { "relay", "seat-control", "--hub", _hub, "--control-token-file", _tokenFile }.Concat(extra)) psi.ArgumentList.Add(a);
            if (!string.IsNullOrEmpty(pairCode))
            {
                tmp = Path.Combine(Path.GetTempPath(), "exvs2-seatcode-" + Guid.NewGuid().ToString("n"));
                var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                await using (var fs = new FileStream(tmp, opts)) await fs.WriteAsync(Encoding.UTF8.GetBytes(pairCode), ct);
                psi.ArgumentList.Add("--pair-code-file");
                psi.ArgumentList.Add(tmp);
            }
            psi.ArgumentList.Add("--json");
            psi.Environment["DOTNET_GCgen0size"] = "0x400000";
            p = Process.Start(psi);
            if (p is null) return SeatControlReply.Fail(HubError.Failed, "relay program did not start");
            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            var stderr = p.StandardError.ReadToEndAsync(ct); // drained, never logged (it can name the hub)
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_timeout);
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return SeatControlReply.Fail(HubError.Timeout, "timeout");
            }
            var text = await stdout;
            try { await stderr; } catch { }
            return SeatControlReply.Parse(text.Length > 64 * 1024 ? text[..(64 * 1024)] : text);
        }
        catch (System.ComponentModel.Win32Exception) { return SeatControlReply.Fail(HubError.ProgramMissing, "relay program could not start"); }
        finally
        {
            p?.Dispose();
            if (tmp is not null) { try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }
    }

    public static ISeatControl Create(ServerInfinite.Models.Config.LmBrowserConfigurations cfg) =>
        !cfg.Enabled || string.IsNullOrWhiteSpace(cfg.SeatControlTokenFile)
            ? new DisabledSeatControl()
            : new CliSeatControl(cfg.RelayProgram, cfg.HubAddress, cfg.SeatControlTokenFile,
                TimeSpan.FromSeconds(Math.Clamp(cfg.TimeoutSeconds, 2, 60)), TimeSpan.FromSeconds(Math.Clamp(cfg.SeatStatusSeconds, 0, 120)));
}
