using System.Text.Json;
using System.Text.Json.Nodes;
using ServerInfinite.AutoUpdate;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Operator;

public sealed record UpdateStatusView(string RunningVersion, bool AutoUpdateEnabled, string Channel, DateTime? LastCheckUtc,
    string? StagedVersion, DateTime? StagedAtUtc, List<string> Failed, List<string> History, bool PreviousAvailable,
    string? PreviousVersion, string StateDir, bool StateReadable, bool SignedBuildsOnly = true);

/// <summary>
/// [2026-12-17 update manager] Read-only view of the auto-updater's state (state.json in the update folder next to the
/// install folder). Installing and rolling back are done by the root updater / by hand (docs/AUTO-UPDATE.md), because the
/// matchmaker doesn't run as root and never replaces its own program files. Cached for 10 s.
/// </summary>
public sealed class UpdateStatusService
{
    private readonly string _install;
    private readonly Func<AutoUpdateConfigurations> _cfg;
    private UpdateStatusView? _cached;
    private DateTime _cachedAt;

    public UpdateStatusService(string installDir, Func<AutoUpdateConfigurations> cfg) { _install = installDir; _cfg = cfg; }

    public string StateDir => AutoUpdater.DefaultStateDir(_install);

    public UpdateStatusView Get()
    {
        if (_cached is { } c && DateTime.UtcNow - _cachedAt < TimeSpan.FromSeconds(10)) return c;
        var cfg = _cfg();
        var statePath = Path.Combine(StateDir, "state.json");
        AutoUpdateState? st = null;
        var readable = true;
        try { if (File.Exists(statePath)) st = JsonSerializer.Deserialize<AutoUpdateState>(File.ReadAllText(statePath)); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { readable = false; }
        var prev = Path.Combine(StateDir, "previous");
        var prevExists = Directory.Exists(prev) && Directory.EnumerateFileSystemEntries(prev).Any();
        string? prevVersion = null;
        try
        {
            var vfile = Path.Combine(prev, "version.txt");
            if (File.Exists(vfile)) prevVersion = File.ReadAllText(vfile).Trim();
        }
        catch (IOException) { }
        var v = new UpdateStatusView(Matchmaking.BuildInfo.Version, cfg.Enabled, cfg.Channel, st?.LastCheckUtc,
            string.IsNullOrEmpty(st?.Pending?.Version) ? null : st!.Pending!.Version, st?.Pending?.StagedAtUtc,
            st?.Failed ?? new(), (st?.History ?? new()).TakeLast(20).Reverse().ToList(), prevExists, prevVersion, StateDir, readable);
        _cached = v; _cachedAt = DateTime.UtcNow;
        return v;
    }

    public sealed record WebUpdateState(bool HelperInstalled, bool RequestPending, string? LastAction, bool? LastOk, string? LastMessage, DateTime? LastFinishedUtc);

    private string DataDir => Path.Combine(_install, "Data");

    public WebUpdateState WebState()
    {
        var pending = File.Exists(AutoUpdate.WebUpdateRequests.RequestPath(_install));
        var res = AutoUpdate.WebUpdateRequests.ReadResult(_install);
        var helper = res?.HelperSeenUtc is { } seen && DateTime.UtcNow - seen < TimeSpan.FromDays(30);
        var hasAction = res is not null && !string.IsNullOrEmpty(res.Action) && res.FinishedUtc != default;
        return new WebUpdateState(helper, pending, hasAction ? res!.Action : null, hasAction ? res!.Ok : null,
            hasAction ? res!.Message : null, hasAction ? res!.FinishedUtc : null);
    }

    /// <summary>Writes a one-click request for the root helper. Refuses when the helper isn't installed or a request is waiting.</summary>
    public WebUIInfinite.Shared.Dto.Response.ManageResult RequestWebAction(string action, string who)
    {
        action = action.Trim().ToLowerInvariant();
        if (action is not ("install" or "rollback" or "check")) return new WebUIInfinite.Shared.Dto.Response.ManageResult { Message = "Unknown action." };
        var w = WebState();
        if (!w.HelperInstalled) return new WebUIInfinite.Shared.Dto.Response.ManageResult { Message = "One-click updates need the update helper installed on the server (docs/AUTO-UPDATE.md)." };
        if (w.RequestPending) return new WebUIInfinite.Shared.Dto.Response.ManageResult { Message = "Another update request is still waiting." };
        var v = Get();
        if (action == "install" && v.StagedVersion is null) return new WebUIInfinite.Shared.Dto.Response.ManageResult { Message = "No signed update is ready to install." };
        if (action == "rollback" && !v.PreviousAvailable) return new WebUIInfinite.Shared.Dto.Response.ManageResult { Message = "There is no previous build to go back to." };
        try
        {
            Directory.CreateDirectory(DataDir);
            var path = AutoUpdate.WebUpdateRequests.RequestPath(_install);
            var req = new AutoUpdate.WebUpdateRequest { Action = action, By = who, RequestedUtc = DateTime.UtcNow };
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(req));
            File.Move(path + ".tmp", path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new WebUIInfinite.Shared.Dto.Response.ManageResult { Message = "Couldn't write the request." }; }
        return new WebUIInfinite.Shared.Dto.Response.ManageResult { Success = true, Message = action switch
        {
            "install" => "Installing the signed update. The page shows the result in a minute.",
            "rollback" => "Going back to the previous build. The page shows the result in a minute.",
            _ => "Checking for updates now.",
        } };
    }
}
