using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Operator;

/// <summary>Turns updater log lines into the short phrases the Update page shows.</summary>
public static class OperatorUpdateLog
{
    public const string SignatureFailed = "Signature failed";
    public const string DownloadFailed = "Download failed";
    public const string PlayersOn = "Skipped because players were on";
    public const string PermissionDenied = "Permission denied";

    public static string? Problem(string? line)
    {
        var s = (line ?? "").ToLowerInvariant();
        if (s.Length == 0) return null;
        if (s.Contains("signature", StringComparison.Ordinal) && (s.Contains("reject", StringComparison.Ordinal) || s.Contains("fail", StringComparison.Ordinal) || s.Contains("invalid", StringComparison.Ordinal)))
            return SignatureFailed;
        if (s.Contains("download", StringComparison.Ordinal) && s.Contains("fail", StringComparison.Ordinal))
            return DownloadFailed;
        if (s.Contains("server busy", StringComparison.Ordinal) || s.Contains("got busy", StringComparison.Ordinal))
            return PlayersOn;
        if (s.Contains("permission", StringComparison.Ordinal) || s.Contains("access to the path", StringComparison.Ordinal) || s.Contains("unauthorized", StringComparison.Ordinal))
            return PermissionDenied;
        return null;
    }

    public static List<OperatorUpdateLogLineDto> Tail(string? path, int max = 50)
    {
        var lines = new List<OperatorUpdateLogLineDto>();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return lines;
        string text;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            text = reader.ReadToEnd();
        }
        catch (IOException) { return lines; }
        var all = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var take = Math.Clamp(max, 1, 200);
        var start = all.Length <= take ? 0 : all.Length - take;
        for (var i = start; i < all.Length; i++)
        {
            var raw = all[i].Trim();
            if (raw.Length == 0) continue;
            lines.Add(new OperatorUpdateLogLineDto { Text = raw, Problem = Problem(raw) });
        }
        return lines;
    }
}
