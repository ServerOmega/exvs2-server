using System.Diagnostics;
using System.Text;

namespace ServerInfinite.LmRelay;

/// <summary>[exvs2-lobbies 2026-11-18] Where the LM list comes from. Results never carry the hub address or codes.</summary>
public interface ILmHubSource
{
    /// <summary>The public LM list with seats (private LMs are left out by the hub, and dropped here too).</summary>
    Task<HubListResult> ListAsync(CancellationToken ct);

    /// <summary>One private LM by id + join code: the LM when the code is right, an empty list when it isn't.
    /// The code is used for this one call only.</summary>
    Task<HubListResult> CheckPrivateAsync(string lmId, string joinCode, CancellationToken ct);

    bool SupportsPrivate { get; }
}

/// <summary>
/// Runs the stand-in's own CLI, which already speaks the hub's encrypted tunnel:
/// <c>Exvs2LmStandin.Host relay list-lms --hub H:P --token-file F --relay-id N --json</c> (and <c>relay seats --lm ID
/// --lm-code-file TMP --json</c> for a private LM). Works with the 0.3.2 hub as is. The process is started with an
/// argument list (no shell), its output is capped, and on a timeout only that process (by its own handle) is killed.
/// A join code goes through a user-only temp file that is deleted right after.
/// </summary>
public sealed class CliLmHubSource : ILmHubSource
{
    private readonly string _program, _hub, _tokenFile, _relayId;
    private readonly TimeSpan _timeout;

    public CliLmHubSource(string program, string hub, string tokenFile, string relayId, TimeSpan timeout)
    {
        _program = program; _hub = hub; _tokenFile = tokenFile;
        _relayId = NameMask.IsValidRelayName(relayId) ? relayId : "webui-list";
        _timeout = timeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(15) : timeout;
    }

    public bool SupportsPrivate => true;

    private HubListResult? CheckConfig()
    {
        if (string.IsNullOrWhiteSpace(_program) || string.IsNullOrWhiteSpace(_hub) || string.IsNullOrWhiteSpace(_tokenFile))
            return HubListResult.Fail(HubError.NotConfigured, "LmBrowser.RelayProgram, HubAddress and TokenFile must be set");
        if (!File.Exists(_program)) return HubListResult.Fail(HubError.ProgramMissing, "relay program not found");
        if (!File.Exists(_tokenFile)) return HubListResult.Fail(HubError.NotConfigured, "token file not found");
        return null;
    }

    public Task<HubListResult> ListAsync(CancellationToken ct) =>
        CheckConfig() is { } bad ? Task.FromResult(bad)
            : RunAsync(new[] { "relay", "list-lms", "--hub", _hub, "--token-file", _tokenFile, "--relay-id", _relayId, "--json" }, ct);

    public async Task<HubListResult> CheckPrivateAsync(string lmId, string joinCode, CancellationToken ct)
    {
        if (CheckConfig() is { } bad) return bad;
        var tmp = Path.Combine(Path.GetTempPath(), "exvs2-lmcode-" + Guid.NewGuid().ToString("n"));
        try
        {
            var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            // Setting UnixCreateMode at all (even to null) throws PlatformNotSupportedException on Windows.
            if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var fs = new FileStream(tmp, opts))
            {
                var bytes = Encoding.UTF8.GetBytes(joinCode);
                await fs.WriteAsync(bytes, ct);
            }
            var r = await RunAsync(new[] { "relay", "seats", "--hub", _hub, "--token-file", _tokenFile, "--relay-id", _relayId,
                "--lm", lmId, "--lm-code-file", tmp, "--json" }, ct);
            // `relay seats` with a wrong code lists nothing; with the right one exactly that LM.
            return r.Ok ? HubListResult.Success(r.Lms.Where(l => l.Id == lmId).Select(l => l with { Private = true }).ToList()) : r;
        }
        finally
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private async Task<HubListResult> RunAsync(string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(_program)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["DOTNET_GCgen0size"] = "0x400000";
        Process? p = null;
        try
        {
            p = Process.Start(psi);
            if (p is null) return HubListResult.Fail(HubError.Failed, "relay program did not start");
            var stdout = ReadCapped(p.StandardOutput, 4 * 1024 * 1024);
            var stderr = ReadCapped(p.StandardError, 64 * 1024); // drained, never logged (it can name the hub)
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_timeout);
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return HubListResult.Fail(HubError.Timeout, "timeout");
            }
            var text = await stdout;
            await stderr;
            return HubJson.Parse(text);
        }
        catch (System.ComponentModel.Win32Exception) { return HubListResult.Fail(HubError.ProgramMissing, "relay program could not start"); }
        finally { p?.Dispose(); }
    }

    private static async Task<string> ReadCapped(StreamReader r, int max)
    {
        var sb = new StringBuilder();
        var buf = new char[8192];
        int n;
        while ((n = await r.ReadAsync(buf, 0, buf.Length)) > 0)
            if (sb.Length < max) sb.Append(buf, 0, Math.Min(n, max - sb.Length));
        return sb.ToString();
    }
}

/// <summary>Reads the list from a JSON file in the hub's --json format (operator scripts, tests, demos).</summary>
public sealed class FileLmHubSource : ILmHubSource
{
    private readonly string _path;
    public FileLmHubSource(string path) => _path = path;
    public bool SupportsPrivate => false;

    public async Task<HubListResult> ListAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_path) || !File.Exists(_path)) return HubListResult.Fail(HubError.NotConfigured, "LM list file not found");
        try { return HubJson.Parse(await File.ReadAllTextAsync(_path, ct)); }
        catch (IOException) { return HubListResult.Fail(HubError.Failed, "LM list file unreadable"); }
    }

    public Task<HubListResult> CheckPrivateAsync(string lmId, string joinCode, CancellationToken ct) =>
        Task.FromResult(HubListResult.Fail(HubError.NotConfigured, "private LMs need the Cli source"));
}

/// <summary>GET of the hub's proposed read-only LM list endpoint (same JSON; see docs/LM-BROWSER.md "Hub changes").</summary>
public sealed class HttpLmHubSource : ILmHubSource
{
    private readonly HttpClient _http;
    private readonly string _url;
    public HttpLmHubSource(HttpClient http, string url) { _http = http; _url = url; }
    public bool SupportsPrivate => false;

    public async Task<HubListResult> ListAsync(CancellationToken ct)
    {
        if (!Uri.TryCreate(_url, UriKind.Absolute, out var uri)) return HubListResult.Fail(HubError.NotConfigured, "LmBrowser.HttpUrl is not a URL");
        try
        {
            using var res = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)res.StatusCode is 401 or 403) return HubListResult.Fail(HubError.Auth, "auth");
            if (!res.IsSuccessStatusCode) return HubListResult.Fail(HubError.Failed, "HTTP " + (int)res.StatusCode);
            if (res.Content.Headers.ContentLength is > 4 * 1024 * 1024) return HubListResult.Fail(HubError.BadOutput, "output too large");
            return HubJson.Parse(await res.Content.ReadAsStringAsync(ct));
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return HubListResult.Fail(HubError.Timeout, "timeout"); }
        catch (HttpRequestException) { return HubListResult.Fail(HubError.Unreachable, "unreachable"); }
    }

    public Task<HubListResult> CheckPrivateAsync(string lmId, string joinCode, CancellationToken ct) =>
        Task.FromResult(HubListResult.Fail(HubError.NotConfigured, "private LMs need the Cli source"));
}

/// <summary>LmBrowser off or misconfigured: every call says "not set up".</summary>
public sealed class DisabledLmHubSource : ILmHubSource
{
    public bool SupportsPrivate => false;
    public Task<HubListResult> ListAsync(CancellationToken ct) => Task.FromResult(HubListResult.Fail(HubError.NotConfigured, "LM browser is off"));
    public Task<HubListResult> CheckPrivateAsync(string lmId, string joinCode, CancellationToken ct) => ListAsync(ct);
}

public static class LmHubSourceFactory
{
    public static ILmHubSource Create(ServerInfinite.Models.Config.LmBrowserConfigurations cfg, Func<HttpClient> http)
    {
        if (!cfg.Enabled) return new DisabledLmHubSource();
        var timeout = TimeSpan.FromSeconds(Math.Clamp(cfg.TimeoutSeconds, 2, 60));
        return (cfg.Source ?? "").Trim().ToLowerInvariant() switch
        {
            "file" => new FileLmHubSource(cfg.FilePath),
            "http" => new HttpLmHubSource(Configure(http(), timeout), cfg.HttpUrl),
            _ => new CliLmHubSource(cfg.RelayProgram, cfg.HubAddress, cfg.TokenFile, cfg.ListRelayId, timeout),
        };
    }

    private static HttpClient Configure(HttpClient c, TimeSpan timeout) { c.Timeout = timeout; return c; }
}
