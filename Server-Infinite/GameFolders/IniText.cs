using System.Text;

namespace ServerInfinite.GameFolders;

/// <summary>
/// [exvs2-lobbies 2026-11-19] Line-preserving editor for the game's ini files (config.ini, lmnfig.ini). Comments
/// (# or ;), blank lines, key order, spacing around '=', unknown keys, the UTF-8 BOM, the newline style and the final
/// newline stay exactly as they were; only the values that are set change. Section and key names match
/// case-insensitively; commented-out keys ("# IpAddress=...") never match.
/// </summary>
public sealed class IniText
{
    private readonly List<string> _lines;
    public bool Bom { get; }
    public string NewLine { get; }
    public bool EndsWithNewLine { get; }

    private IniText(List<string> lines, bool bom, string newLine, bool endsWithNewLine)
    {
        _lines = lines; Bom = bom; NewLine = newLine; EndsWithNewLine = endsWithNewLine;
    }

    public IReadOnlyList<string> Lines => _lines;

    public static IniText Parse(byte[] bytes)
    {
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var text = new UTF8Encoding(false).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
        var newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var ends = text.EndsWith('\n');
        var body = ends ? text[..^1] : text;
        if (ends && body.EndsWith('\r')) body = body[..^1];
        var lines = text.Length == 0 ? new List<string>() : body.Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l).ToList();
        return new IniText(lines, bom, newLine, ends || text.Length == 0);
    }

    public IniText Clone() => new(new List<string>(_lines), Bom, NewLine, EndsWithNewLine);

    public byte[] ToBytes()
    {
        var text = string.Join(NewLine, _lines) + (EndsWithNewLine && _lines.Count > 0 ? NewLine : "");
        var body = new UTF8Encoding(false).GetBytes(text);
        if (!Bom) return body;
        var r = new byte[body.Length + 3];
        r[0] = 0xEF; r[1] = 0xBB; r[2] = 0xBF;
        body.CopyTo(r, 3);
        return r;
    }

    private static bool IsComment(string t) => t.StartsWith('#') || t.StartsWith(';');

    private static string? SectionName(string line)
    {
        var t = line.Trim();
        return t.Length >= 2 && t[0] == '[' && t[^1] == ']' ? t[1..^1].Trim() : null;
    }

    private static bool TryKey(string line, out string key, out int eq)
    {
        key = ""; eq = -1;
        var t = line.TrimStart();
        if (t.Length == 0 || IsComment(t) || t.StartsWith('[')) return false;
        eq = line.IndexOf('=');
        if (eq <= 0) return false;
        key = line[..eq].Trim();
        return key.Length > 0;
    }

    /// <summary>Index of the line holding section/key (first match), or -1.</summary>
    private int Find(string section, string key, out int sectionStart, out int sectionEnd)
    {
        sectionStart = -1; sectionEnd = -1;
        string? current = null;
        var found = -1;
        for (var i = 0; i < _lines.Count; i++)
        {
            var s = SectionName(_lines[i]);
            if (s is not null)
            {
                if (string.Equals(current, section, StringComparison.OrdinalIgnoreCase) && sectionEnd < 0) sectionEnd = i;
                current = s;
                if (string.Equals(s, section, StringComparison.OrdinalIgnoreCase) && sectionStart < 0) sectionStart = i;
                continue;
            }
            if (found < 0 && string.Equals(current, section, StringComparison.OrdinalIgnoreCase) && TryKey(_lines[i], out var k, out _)
                && string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                found = i;
        }
        if (sectionStart >= 0 && sectionEnd < 0) sectionEnd = _lines.Count;
        return found;
    }

    public string? Get(string section, string key)
    {
        var i = Find(section, key, out _, out _);
        if (i < 0) return null;
        var line = _lines[i];
        return line[(line.IndexOf('=') + 1)..].Trim();
    }

    /// <summary>Sets a value; true if the file changed. Missing key: added after the section's last key. Missing section: appended.</summary>
    public bool Set(string section, string key, string value)
    {
        if (value.Contains('\n') || value.Contains('\r')) throw new ArgumentException("A value can't contain a line break.", nameof(value));
        var i = Find(section, key, out var start, out var end);
        if (i >= 0)
        {
            var line = _lines[i];
            var eq = line.IndexOf('=');
            var after = line[(eq + 1)..];
            var lead = after.Length - after.TrimStart().Length;
            var trail = after.Length - after.TrimEnd().Length;
            var oldValue = after.Trim();
            if (oldValue == value) return false;
            _lines[i] = line[..(eq + 1)] + after[..lead] + value + (trail > 0 && after.Trim().Length > 0 ? after[^trail..] : "");
            return true;
        }
        if (start < 0)
        {
            if (_lines.Count > 0 && _lines[^1].Trim().Length > 0) _lines.Add("");
            _lines.Add("[" + section + "]");
            _lines.Add(key + "=" + value);
            return true;
        }
        var insert = start + 1;
        for (var j = start + 1; j < end; j++)
            if (_lines[j].Trim().Length > 0) insert = j + 1;
        _lines.Insert(insert, key + "=" + value);
        return true;
    }

    /// <summary>Lines that differ (same line count expected after Set on existing keys; inserts show as added).</summary>
    public static List<(string? Before, string? After)> DiffLines(IniText a, IniText b)
    {
        var res = new List<(string?, string?)>();
        int i = 0, j = 0;
        while (i < a._lines.Count || j < b._lines.Count)
        {
            if (i < a._lines.Count && j < b._lines.Count && a._lines[i] == b._lines[j]) { i++; j++; continue; }
            if (i < a._lines.Count && j < b._lines.Count && a._lines.Count == b._lines.Count) { res.Add((a._lines[i], b._lines[j])); i++; j++; continue; }
            if (j < b._lines.Count && (i >= a._lines.Count || b._lines.Count > a._lines.Count)) { res.Add((null, b._lines[j])); j++; continue; }
            res.Add((a._lines[i], null)); i++;
        }
        return res;
    }
}
