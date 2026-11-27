using Microsoft.AspNetCore.Http.Features;

namespace ServerInfinite.Handlers.Upload;

/// <summary>
/// [2026-11-24 security audit M6] Names and sizes for cab uploads (replays, images). The route values went straight
/// into a file name under wwwroot: on Windows "..%5C" in {replayTime} wrote outside the folder, and the body had no
/// size limit. Names are now limited to safe characters, the final path must stay inside its folder, and the body is
/// read with a cap.
/// </summary>
public static class UploadSafety
{
    public const int MaxReplayBytes = 8 * 1024 * 1024;
    public const int MaxImageBytes = 4 * 1024 * 1024;

    /// <summary>Digits only, 1-20 characters (card / player ids).</summary>
    public static bool IsId(string? s) => s is { Length: >= 1 and <= 20 } && s.All(char.IsAsciiDigit);

    /// <summary>Letters, digits, '-' and '_', 1-40 characters (replay times, upload tokens).</summary>
    public static bool IsToken(string? s) => s is { Length: >= 1 and <= 40 } && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>The full path of <paramref name="fileName"/> inside <paramref name="folder"/>, or null when it would leave it.</summary>
    public static string? PathInside(string folder, string fileName)
    {
        if (string.IsNullOrEmpty(fileName) || fileName.IndexOfAny(new[] { '/', '\\', ':' }) >= 0 || fileName.Contains("..")) return null;
        var root = Path.GetFullPath(folder);
        var full = Path.GetFullPath(Path.Combine(root, fileName));
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? full : null;
    }

    /// <summary>Reads the request body, at most <paramref name="max"/> bytes (413 when bigger).</summary>
    public static async Task<byte[]> ReadBodyAsync(HttpRequest request, int max, CancellationToken ct)
    {
        if (request.ContentLength is { } len && len > max) throw new BadHttpRequestException("upload too large", StatusCodes.Status413PayloadTooLarge);
        var feature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = max;
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        int n;
        while ((n = await request.Body.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + n > max) throw new BadHttpRequestException("upload too large", StatusCodes.Status413PayloadTooLarge);
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }
}
