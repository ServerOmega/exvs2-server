// [exvs2-lobbies 2026-11-23 federation trust T0] Local append-only, hash-chained, signed log of the match records this
// server already builds / verifies, plus result claims and watch-only verdicts (docs-local federation-trust-design.md
// sections 4 and 5, phase T0; docs/FEDERATION-MATCHLOG.md). Evidence only: nothing here reads or writes cards, stats,
// leaderboards or anything a cabinet or Client sees.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Federation;

/// <summary>
/// One server's own log: segment files <c>matchlog-{firstN:D12}.jsonl</c> (one canonical-JSON entry per line) in an
/// owner-only directory. Entry: <c>{type:"exvs2.log-entry", v:1, log, n, prev, at, kind, body, sig}</c>;
/// <c>sig</c> = the log owner's ES256 signature over the canonical entry without <c>sig</c>;
/// entry hash = <c>"sha256:" + hex(sha256(canonical entry with sig))</c>; <c>prev</c> = the previous entry's hash
/// (<see cref="Genesis"/> for n = 1). Append-only: nothing is ever rewritten. A torn last line (crash mid-write) is
/// moved to a <c>.corrupt-*</c> side file at open; any other bad entry is left in place and reported by
/// <see cref="Verify"/> (tamper evidence is never hidden). Size is bounded: a new segment every
/// <see cref="FedMatchLogConfigurations.MaxSegmentKb"/>, the oldest segment deleted beyond
/// <see cref="FedMatchLogConfigurations.MaxSegments"/>; the last pruned entry's (n, hash) is kept in
/// <c>matchlog-pruned.json</c> so the retained chain still verifies from its first entry.
/// </summary>
public sealed class FedMatchLog
{
    public const string Genesis = "sha256:0000000000000000000000000000000000000000000000000000000000000000";
    public const string EntryType = "exvs2.log-entry";
    private const string Prefix = "matchlog-";
    private const string Ext = ".jsonl";
    private const string PrunedFile = "matchlog-pruned.json";

    private readonly object _gate = new();
    private readonly string _dir;
    private readonly FedKey _key;
    private readonly Func<DateTimeOffset> _utc;
    private readonly Action<string>? _log;
    private readonly long _maxSegmentBytes;
    private readonly int _maxSegments;
    private readonly List<(long FirstN, string Path)> _segments = new();
    private long _headN;
    private string _headHash = Genesis;
    private long _headAt;
    private long _prunedN;
    private string? _prunedHash;
    private bool _needsNewline;

    public string Directory => _dir;
    public string LogId => _key.ServerId;
    /// <summary>Problems found at open (torn tail cut, unreadable entries); shown on the operator page.</summary>
    public List<string> OpenNotes { get; } = new();
    public int TornTailsCut { get; private set; }

    public FedMatchLog(string dir, FedKey key, FedMatchLogConfigurations cfg, Func<DateTimeOffset>? utc = null, Action<string>? log = null)
    {
        _dir = Path.GetFullPath(dir);
        _key = key;
        _utc = utc ?? (() => DateTimeOffset.UtcNow);
        _log = log;
        _maxSegmentBytes = Math.Clamp(cfg.MaxSegmentKb, 16, 1024 * 1024) * 1024L;
        _maxSegments = Math.Clamp(cfg.MaxSegments, 2, 100_000);
        System.IO.Directory.CreateDirectory(_dir);
        if (!OperatingSystem.IsWindows())
            try { File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        Open();
    }

    public long HeadN { get { lock (_gate) return _headN; } }
    public string HeadHash { get { lock (_gate) return _headHash; } }
    public long FirstN { get { lock (_gate) return _segments.Count > 0 ? _segments[0].FirstN : _headN + 1; } }
    public int SegmentCount { get { lock (_gate) return _segments.Count; } }

    public long SizeBytes
    {
        get
        {
            lock (_gate) return _segments.Sum(s => File.Exists(s.Path) ? new FileInfo(s.Path).Length : 0);
        }
    }

    // ===================== format =====================

    public static string HashOf(JsonObject entry) => "sha256:" + Convert.ToHexString(SHA256.HashData(FedCanonical.Bytes(entry, null))).ToLowerInvariant();

    /// <summary>Check one entry's shape, position and (when <paramref name="spki"/> is given) signature.</summary>
    public static bool Check(JsonObject e, long expectN, string? expectPrev, byte[]? spki, out string error)
    {
        error = "";
        if ((string?)e["type"] != EntryType || (int?)e["v"] != 1) { error = "not a log entry"; return false; }
        long n;
        try { n = (long?)e["n"] ?? 0; } catch (Exception) { error = "bad n"; return false; }
        if (n != expectN) { error = $"n {n}, expected {expectN}"; return false; }
        if (expectPrev != null && (string?)e["prev"] != expectPrev) { error = $"chain broken at n={n} (prev hash differs)"; return false; }
        if ((string?)e["kind"] is not { Length: > 0 and <= 40 } || e["body"] is not JsonObject) { error = $"bad kind/body at n={n}"; return false; }
        if (spki != null && !FedKey.Verify(spki, FedCanonical.Bytes(e), (string?)e["sig"])) { error = $"bad signature at n={n}"; return false; }
        return true;
    }

    private static JsonObject? ParseLine(string line)
    {
        if (line.Length == 0) return null;
        try { return JsonNode.Parse(line) as JsonObject; } catch (JsonException) { return null; }
    }

    // ===================== open (torn-tail tolerant) =====================

    private void Open()
    {
        foreach (var f in System.IO.Directory.GetFiles(_dir, Prefix + "*" + Ext))
        {
            var name = Path.GetFileNameWithoutExtension(f)[Prefix.Length..];
            if (long.TryParse(name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var first) && first > 0)
                _segments.Add((first, f));
        }
        _segments.Sort((a, b) => a.FirstN.CompareTo(b.FirstN));
        try
        {
            var p = Path.Combine(_dir, PrunedFile);
            if (File.Exists(p) && JsonNode.Parse(File.ReadAllText(p)) is JsonObject po)
            {
                _prunedN = (long?)po["n"] ?? 0;
                _prunedHash = (string?)po["hash"];
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or FormatException)
        {
            OpenNotes.Add("pruned-marker unreadable");
        }
        while (_segments.Count > 0)
        {
            var (first, path) = _segments[^1];
            if (ScanTail(path, out var lastN, out var lastHash, out var lastAt))
            {
                _headN = lastN; _headHash = lastHash; _headAt = lastAt;
                return;
            }
            // the newest segment holds no readable entry: it was only just created when the process died
            try { File.Delete(path); } catch (IOException) { }
            OpenNotes.Add($"empty segment {Path.GetFileName(path)} removed");
            _segments.RemoveAt(_segments.Count - 1);
        }
        _headN = _prunedN;
        _headHash = _prunedHash ?? Genesis;
    }

    /// <summary>Find the last good entry of a segment. Only a torn LAST line is cut (moved aside); a bad entry with
    /// good entries after it is left for <see cref="Verify"/> to report.</summary>
    private bool ScanTail(string path, out long lastN, out string lastHash, out long lastAt)
    {
        lastN = 0; lastHash = Genesis; lastAt = 0;
        byte[] all;
        try { all = File.ReadAllBytes(path); } catch (IOException) { OpenNotes.Add($"{Path.GetFileName(path)} unreadable"); return false; }
        var lines = new List<(int Start, int End)>();
        var s = 0;
        for (var i = 0; i < all.Length; i++)
            if (all[i] == (byte)'\n') { lines.Add((s, i)); s = i + 1; }
        var tornStart = -1;
        if (s < all.Length)
        {
            // no newline at the end: a crash mid-write, unless the bytes are a whole valid entry (then only the \n is missing)
            var tail = ParseLine(Encoding.UTF8.GetString(all, s, all.Length - s));
            if (tail is null) tornStart = s;
            else { lines.Add((s, all.Length)); _needsNewline = true; }
        }
        // the last complete line may also be garbage (a block of zeros after a power cut)
        while (tornStart < 0 && lines.Count > 0 && ParseLine(Encoding.UTF8.GetString(all, lines[^1].Start, lines[^1].End - lines[^1].Start)) is null)
        {
            tornStart = lines[^1].Start;
            lines.RemoveAt(lines.Count - 1);
        }
        if (tornStart >= 0)
        {
            var side = path + ".corrupt-" + _utc().ToUnixTimeSeconds();
            try
            {
                File.WriteAllBytes(side, all[tornStart..]);
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write)) { fs.SetLength(tornStart); fs.Flush(true); }
                _needsNewline = false;
                TornTailsCut++;
                OpenNotes.Add($"torn last entry in {Path.GetFileName(path)} moved to {Path.GetFileName(side)} ({all.Length - tornStart} bytes)");
                _log?.Invoke($"matchlog: torn last entry moved aside ({all.Length - tornStart} bytes)");
            }
            catch (IOException ex) { OpenNotes.Add("could not cut torn tail: " + ex.GetType().Name); }
        }
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var e = ParseLine(Encoding.UTF8.GetString(all, lines[i].Start, lines[i].End - lines[i].Start));
            if (e is null) continue;
            try
            {
                lastN = (long?)e["n"] ?? 0;
                lastAt = (long?)e["at"] ?? 0;
            }
            catch (Exception) { continue; }
            if (lastN <= 0) continue;
            lastHash = HashOf(e);
            if (i != lines.Count - 1) OpenNotes.Add($"{lines.Count - 1 - i} unreadable entr(y/ies) after n={lastN} in {Path.GetFileName(path)}");
            return true;
        }
        return false;
    }

    // ===================== append =====================

    /// <summary>Sign and append one entry; returns it (with its hash in <paramref name="hash"/>).</summary>
    public JsonObject Append(string kind, JsonObject body, out string hash)
    {
        lock (_gate)
        {
            var at = Math.Max(_utc().ToUnixTimeSeconds(), _headAt);   // never goes back, even if the clock does
            var e = new JsonObject
            {
                ["type"] = EntryType, ["v"] = 1, ["log"] = _key.ServerId, ["n"] = _headN + 1, ["prev"] = _headHash,
                ["at"] = at, ["kind"] = kind, ["body"] = body,
            };
            e["sig"] = _key.Sign(FedCanonical.Bytes(e));
            var line = FedCanonical.Bytes(e, null);
            if (_segments.Count == 0 || (new FileInfo(_segments[^1].Path) is { Exists: true } fi && fi.Length > 0 && fi.Length + line.Length + 1 > _maxSegmentBytes))
                NewSegment(_headN + 1);
            var path = _segments[^1].Path;
            using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                if (_needsNewline) { fs.WriteByte((byte)'\n'); _needsNewline = false; }
                fs.Write(line);
                fs.WriteByte((byte)'\n');
                fs.Flush(true);
            }
            _headN++;
            _headHash = hash = HashOf(e);
            _headAt = at;
            return e;
        }
    }

    private void NewSegment(long firstN)
    {
        var path = Path.Combine(_dir, Prefix + firstN.ToString("D12", System.Globalization.CultureInfo.InvariantCulture) + Ext);
        using (new FileStream(path, FileMode.CreateNew, FileAccess.Write)) { }
        if (!OperatingSystem.IsWindows())
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch (IOException) { }
        _segments.Add((firstN, path));
        _needsNewline = false;
        while (_segments.Count > _maxSegments) PruneOldest();
    }

    private void PruneOldest()
    {
        var (_, path) = _segments[0];
        long lastN = 0; string? lastHash = null;
        foreach (var e in ReadSegment(path))
        {
            try { lastN = (long?)e["n"] ?? lastN; } catch (Exception) { continue; }
            lastHash = HashOf(e);
        }
        if (lastHash != null && lastN > _prunedN)
        {
            var marker = new JsonObject { ["n"] = lastN, ["hash"] = lastHash, ["at"] = _utc().ToUnixTimeSeconds() };
            var p = Path.Combine(_dir, PrunedFile);
            File.WriteAllText(p + ".tmp", marker.ToJsonString());
            File.Move(p + ".tmp", p, overwrite: true);
            _prunedN = lastN; _prunedHash = lastHash;
        }
        try { File.Delete(path); } catch (IOException) { }
        _segments.RemoveAt(0);
        _log?.Invoke($"matchlog: pruned oldest segment (entries up to n={lastN})");
    }

    // ===================== read / verify =====================

    private static IEnumerable<JsonObject> ReadSegment(string path)
    {
        if (!File.Exists(path)) yield break;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs, Encoding.UTF8);
        string? line;
        while ((line = r.ReadLine()) != null)
            if (ParseLine(line) is { } e) yield return e;
    }

    /// <summary>Every readable retained entry, oldest first (startup replay).</summary>
    public IEnumerable<JsonObject> ReadAll()
    {
        List<string> paths;
        lock (_gate) paths = _segments.Select(s => s.Path).ToList();
        foreach (var p in paths)
            foreach (var e in ReadSegment(p)) yield return e;
    }

    /// <summary>Entries with n in [from, from + max), at most <paramref name="maxBytes"/> of canonical JSON (peer pull).</summary>
    public List<JsonObject> Read(long from, int max, int maxBytes)
    {
        var list = new List<JsonObject>();
        List<(long FirstN, string Path)> segs;
        lock (_gate) segs = _segments.ToList();
        var start = segs.FindLastIndex(s => s.FirstN <= from);
        if (start < 0) start = 0;
        var bytes = 0;
        foreach (var (_, path) in segs.Skip(start))
            foreach (var e in ReadSegment(path))
            {
                long n;
                try { n = (long?)e["n"] ?? 0; } catch (Exception) { continue; }
                if (n < from) continue;
                var size = FedCanonical.Bytes(e, null).Length;
                if (list.Count >= max || (list.Count > 0 && bytes + size > maxBytes)) return list;
                bytes += size;
                list.Add(e);
            }
        return list;
    }

    public sealed record VerifyResult(bool Ok, long Entries, long FirstN, long HeadN, string HeadHash, string? Error, long? BadAt);

    /// <summary>Walk the whole retained chain: contiguous n, prev = hash of the previous entry (the first retained
    /// entry against the pruned marker, or genesis), the owner's signature on every entry, and a head equal to what this
    /// process appended. Reports the first problem; changes nothing.</summary>
    public VerifyResult Verify()
    {
        List<(long FirstN, string Path)> segs;
        long headN; string headHash;
        lock (_gate) { segs = _segments.ToList(); headN = _headN; headHash = _headHash; }
        long count = 0, expect = -1, first = 0;
        string? prev = null;
        foreach (var (segFirst, path) in segs)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = r.ReadLine()) != null)
            {
                var e = ParseLine(line);
                if (e is null) return new VerifyResult(false, count, first, headN, headHash, $"unreadable entry after n={expect - 1} in {Path.GetFileName(path)}", expect);
                if (expect < 0)
                {
                    expect = segFirst; first = segFirst;
                    prev = segFirst == 1 ? Genesis : _prunedN == segFirst - 1 ? _prunedHash : null;   // null: start anchor unknown
                }
                var spki = (string?)e["log"] == _key.ServerId ? _key.PublicSpki : null;
                if (spki is null) return new VerifyResult(false, count, first, headN, headHash, $"entry n={expect} signed by another key ({(string?)e["log"]})", expect);
                if (!Check(e, expect, prev, spki, out var err)) return new VerifyResult(false, count, first, headN, headHash, err, expect);
                prev = HashOf(e);
                expect++;
                count++;
            }
        }
        if (count > 0 && (expect - 1 != headN || prev != headHash))
            return new VerifyResult(false, count, first, headN, headHash, $"head mismatch: file ends at n={expect - 1}, server appended up to n={headN}", expect - 1);
        return new VerifyResult(true, count, count > 0 ? first : headN + 1, headN, headHash, null, null);
    }

    /// <summary>The signed head (log, n, hash, at) a peer can compare with what others saw.</summary>
    public JsonObject SignedHead()
    {
        JsonObject h;
        lock (_gate)
            h = new JsonObject
            {
                ["type"] = "exvs2.log-head", ["v"] = 1, ["log"] = _key.ServerId, ["n"] = _headN, ["hash"] = _headHash, ["at"] = _headAt,
                ["first"] = _segments.Count > 0 ? _segments[0].FirstN : _headN + 1,
            };
        h["sig"] = _key.Sign(FedCanonical.Bytes(h));
        return h;
    }
}
