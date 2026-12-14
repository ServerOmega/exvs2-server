using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Common;

/// <summary>[2026-12-13 log retention] Runs <see cref="LogRetention"/> a minute after start and then every Logs.CleanupIntervalHours.</summary>
public sealed class LogCleanupService : BackgroundService
{
    private readonly LogRetentionConfigurations _cfg;
    private readonly string _root;
    private readonly ILogger<LogCleanupService> _log;

    public LogCleanupService(IOptions<CardServerConfig> options, IHostEnvironment env, ILogger<LogCleanupService> log)
    {
        _cfg = options.Value.Logs;
        _root = env.ContentRootPath;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!_cfg.Enabled || _cfg.RetentionDays <= 0)
        {
            _log.LogInformation("Log cleanup: off ({Why})", _cfg.Enabled ? "Logs.RetentionDays is 0, old logs are kept" : "Logs.Enabled is false");
            return;
        }
        var every = TimeSpan.FromHours(Math.Clamp(_cfg.CleanupIntervalHours, 1, 168));
        _log.LogInformation("Log cleanup: files older than {Days} day(s) in {Dirs} are deleted every {Hours} h", _cfg.RetentionDays, _cfg.Directories, every.TotalHours);
        try { await Task.Delay(TimeSpan.FromMinutes(1), stop); } catch (OperationCanceledException) { return; }
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var r = await Task.Run(() => LogRetention.Run(_root, _cfg.Directories, _cfg.Patterns, _cfg.RetentionDays, DateTime.UtcNow), stop);
                _log.LogInformation("Log cleanup: deleted {Files} file(s), freed {Mb:0.0} MB, kept {Kept}{Skipped}{Errors}", r.FilesDeleted, r.BytesFreed / 1048576.0, r.FilesKept,
                    r.FoldersSkipped > 0 ? $", skipped {r.FoldersSkipped} folder(s) outside the allowed area" : "", r.Errors > 0 ? $", {r.Errors} error(s)" : "");
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _log.LogWarning("Log cleanup failed: {Error}", ex.Message); }
            try { await Task.Delay(every, stop); } catch (OperationCanceledException) { break; }
        }
    }
}
