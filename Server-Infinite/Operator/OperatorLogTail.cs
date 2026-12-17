using System.Text.Json;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Operator;

/// <summary>Last lines of today's structured event log, as short sentences. Skips the salt file and forbidden fields.</summary>
public static class OperatorLogTail
{
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
    {
        "v", "ts", "src", "ev",
    };

    public static List<OperatorLogLineDto> Read(string? directory, int maxLines = 200)
    {
        var lines = new List<OperatorLogLineDto>();
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return lines;
        FileInfo? file;
        try
        {
            file = new DirectoryInfo(directory).GetFiles("events-*.jsonl")
                .OrderBy(f => f.Name, StringComparer.Ordinal)
                .LastOrDefault();
        }
        catch (IOException) { return lines; }
        if (file is null) return lines;
        foreach (var raw in Tail(file.FullName, Math.Clamp(maxLines, 1, 500)))
        {
            if (Format(raw) is { } line) lines.Add(line);
        }
        return lines;
    }

    private static List<string> Tail(string path, int maxLines)
    {
        var lines = new List<string>();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var window = 256 * 1024;
            var start = Math.Max(0, fs.Length - window);
            fs.Position = start;
            using var reader = new StreamReader(fs);
            var text = reader.ReadToEnd();
            if (start > 0)
            {
                var cut = text.IndexOf('\n');
                if (cut >= 0) text = text[(cut + 1)..];
            }
            var all = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var take = all.Length <= maxLines ? 0 : all.Length - maxLines;
            for (var i = take; i < all.Length; i++) lines.Add(all[i]);
        }
        catch (IOException) { }
        return lines;
    }

    public static OperatorLogLineDto? Format(string raw)
    {
        raw = raw.Trim();
        if (raw.Length == 0 || raw[0] != '{') return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var ev = root.TryGetProperty("ev", out var evEl) && evEl.ValueKind == JsonValueKind.String ? evEl.GetString() ?? "" : "";
            var ts = root.TryGetProperty("ts", out var tsEl) && tsEl.ValueKind == JsonValueKind.String ? tsEl.GetString() ?? "" : "";
            var bits = new List<string>();
            foreach (var prop in root.EnumerateObject())
            {
                if (Skip.Contains(prop.Name) || ServerInfinite.Lobbies.EventJson.IsForbiddenKey(prop.Name)) continue;
                var text = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString() ?? "",
                    JsonValueKind.Number => prop.Value.ToString(),
                    JsonValueKind.True => "yes",
                    JsonValueKind.False => "no",
                    _ => "",
                };
                if (text.Length == 0) continue;
                bits.Add(prop.Name + " " + text);
            }
            return new OperatorLogLineDto
            {
                Time = ts.Length >= 19 ? ts[..19].Replace('T', ' ') : ts,
                Event = string.IsNullOrWhiteSpace(ev) ? "Event" : ev.Replace('_', ' '),
                Detail = string.Join(" · ", bits),
            };
        }
        catch (JsonException) { return null; }
    }

}
