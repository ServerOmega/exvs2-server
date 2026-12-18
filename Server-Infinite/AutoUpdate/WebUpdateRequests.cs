using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServerInfinite.AutoUpdate;

/// <summary>A one-click request written by the web UI (Data/operator-update-request.json).</summary>
public sealed class WebUpdateRequest
{
    [JsonPropertyName("action")] public string Action { get; set; } = ""; // install | rollback | check
    [JsonPropertyName("by")] public string By { get; set; } = "";
    [JsonPropertyName("requestedUtc")] public DateTime RequestedUtc { get; set; }
}

/// <summary>What the root helper did with the last web request (Data/operator-update-result.json), plus a heartbeat.</summary>
public sealed class WebUpdateResult
{
    [JsonPropertyName("action")] public string Action { get; set; } = "";
    [JsonPropertyName("by")] public string By { get; set; } = "";
    [JsonPropertyName("requestedUtc")] public DateTime RequestedUtc { get; set; }
    [JsonPropertyName("finishedUtc")] public DateTime FinishedUtc { get; set; }
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("message")] public string Message { get; set; } = "";
    [JsonPropertyName("helperSeenUtc")] public DateTime? HelperSeenUtc { get; set; }
}

/// <summary>
/// [2026-12-17 web updates] "Server-Infinite auto-update web-request": run as root by the exvs2-mm-update-request path unit
/// when the web UI writes Data/operator-update-request.json. The matchmaker itself never replaces its program files.
/// install: installs the staged release, which was checked against the built-in release keys when it was staged (and is
/// checked again by apply). rollback: puts the previous build (kept by the last update) back, with the same health check.
/// check: checks the feed now and stages a newer signed release.
/// </summary>
public static class WebUpdateRequests
{
    public const string RequestName = "operator-update-request.json";
    public const string ResultName = "operator-update-result.json";
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(1);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string RequestPath(string installDir) => Path.Combine(installDir, "Data", RequestName);
    public static string ResultPath(string installDir) => Path.Combine(installDir, "Data", ResultName);

    public static async Task<int> RunAsync(AutoUpdater u, string installDir, CancellationToken ct = default)
    {
        var reqPath = RequestPath(installDir);
        var prev = ReadResult(installDir) ?? new WebUpdateResult();
        if (!File.Exists(reqPath))
        {
            prev.HelperSeenUtc = DateTime.UtcNow;
            WriteResult(installDir, prev);
            return AutoUpdater.ExitOk;
        }
        WebUpdateRequest? req = null;
        try { req = JsonSerializer.Deserialize<WebUpdateRequest>(File.ReadAllText(reqPath)); } catch (Exception e) when (e is JsonException or IOException) { }
        try { File.Delete(reqPath); } catch (IOException) { }
        var res = new WebUpdateResult { Action = req?.Action ?? "", By = req?.By ?? "", RequestedUtc = req?.RequestedUtc ?? DateTime.UtcNow, HelperSeenUtc = DateTime.UtcNow };
        if (req is null) { res.Message = "The request couldn't be read."; }
        else if (DateTime.UtcNow - req.RequestedUtc > MaxAge) { res.Message = "The request was more than an hour old, so it was ignored."; }
        else
        {
            try
            {
                switch (req.Action)
                {
                    case "install": (res.Ok, res.Message) = await InstallAsync(u, ct); break;
                    case "rollback": (res.Ok, res.Message) = await u.RollbackToPreviousAsync(ct); break;
                    case "check":
                        await u.RunAsync(checkNow: true, ct);
                        var st = u.LoadState();
                        res.Ok = true;
                        res.Message = st.Pending is { } p ? "Signed update " + p.Version + " is ready to install." : "No newer signed release.";
                        break;
                    default: res.Message = "Unknown request."; break;
                }
            }
            catch (Exception e) { res.Ok = false; res.Message = "Failed: " + e.Message; }
        }
        res.FinishedUtc = DateTime.UtcNow;
        WriteResult(installDir, res);
        return res.Ok ? AutoUpdater.ExitOk : AutoUpdater.ExitError;
    }

    private static async Task<(bool, string)> InstallAsync(AutoUpdater u, CancellationToken ct)
    {
        var st = u.LoadState();
        if (st.Swap is not null) return (false, "An earlier update didn't finish. Run the updater once to repair it.");
        if (st.Pending is not { } p || !Directory.Exists(p.Staged)) return (false, "No signed update is staged.");
        if (!u.PreparePrevious()) return (false, "Couldn't keep a copy of the current build, so nothing was installed.");
        var runner = Path.Combine(u.PreviousDir, "Server-Infinite");
        var code = await u.RunApplyFromAsync(runner, ct);
        var after = u.LoadState();
        if (code == AutoUpdater.ExitReverted || after.Failed.Contains(p.Version))
            return (false, p.Version + " didn't start correctly, so the previous build was put back.");
        if (after.Pending is not null) return (false, p.Version + " wasn't installed yet (the server was busy). Drain first, then try again.");
        return (true, "Installed " + p.Version + ".");
    }

    public static WebUpdateResult? ReadResult(string installDir)
    {
        try { var p = ResultPath(installDir); return File.Exists(p) ? JsonSerializer.Deserialize<WebUpdateResult>(File.ReadAllText(p)) : null; }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static void WriteResult(string installDir, WebUpdateResult r)
    {
        try
        {
            var p = ResultPath(installDir);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p + ".tmp", JsonSerializer.Serialize(r, Json));
            File.Move(p + ".tmp", p, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
