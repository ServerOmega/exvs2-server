using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ServerInfinite.LmHubAdmin;

/// <summary>One LM as written in the hub's lms.json (exvs2-lm-standin relay 0.3.1+, docs/RELAY.md section 10.2).
/// <see cref="JoinCode"/> / <see cref="JoinCodeFile"/> / <see cref="SerialFile"/> are kept exactly as found so an
/// operator's hand-made layout survives a save; new codes go to their own user-only files.</summary>
public sealed class LmEntry
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public string? Description { get; set; }
    public bool Public { get; set; } = true;
    public string? JoinCode { get; set; }
    public string? JoinCodeFile { get; set; }
    public int? MaxCabs { get; set; }
    public uint? Group { get; set; }
    public string? SerialFile { get; set; }
    /// <summary>null = isolated (the hub default).</summary>
    public string? Sharing { get; set; }
    /// <summary>null = keep (the hub default).</summary>
    public string? SeatConflict { get; set; }
    /// <summary>Not a hub key: disabled LMs are parked in the side file (the hub would refuse an unknown key).</summary>
    public bool Enabled { get; set; } = true;

    public LmEntry Clone() => (LmEntry)MemberwiseClone();
}

public sealed class LmCatalogDoc
{
    public string? Default { get; set; }
    public List<LmEntry> Lms { get; set; } = new();

    public LmEntry? Find(string id) => Lms.FirstOrDefault(l => l.Id == id);
    public IEnumerable<LmEntry> Enabled => Lms.Where(l => l.Enabled);

    /// <summary>The LM relays get when they ask for none: "default", else the first enabled one (like the hub).</summary>
    public string? EffectiveDefault => Default is { } d && Enabled.Any(l => l.Id == d) ? d : Enabled.FirstOrDefault()?.Id;

    public LmCatalogDoc Clone() => new() { Default = Default, Lms = Lms.Select(l => l.Clone()).ToList() };
}

/// <summary>
/// [exvs2-lobbies 2026-11-19] Reads and writes the relay hub's LM catalog (the file given to <c>hub --lms-file</c>).
/// The hub refuses unknown keys, so the file only ever gets hub keys; LMs switched off are parked in
/// <c>&lt;name&gt;.disabled.json</c> next to it (same format; the hub never reads it). Every write validates the whole
/// catalog the way the hub does, backs up the current files (<c>.bak-web-*</c>), writes a temp file and moves it over.
/// Join codes and serials are never returned or logged.
/// </summary>
public sealed class LmCatalogFile
{
    public const int MaxSeats = 16;
    public const int MaxLms = 64;
    public const string BackupMarker = ".bak-web-";
    public const string Header = "// Named LMs for the LM relay hub (Exvs2LmStandin.Host hub --lms-file). Edited by the card server's\n" +
                                 "// Settings page (backups: <this file>.bak-web-*). Join codes live in the *.code files next to it.\n";

    private static readonly string[] HubKeys = { "id", "name", "description", "visibility", "public", "joinCode", "joinCodeFile", "maxCabs", "group", "serialFile", "sharing", "seatConflict" };
    private static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private readonly object _lock = new();
    private readonly Func<DateTime> _now;
    private readonly int _keepBackups;

    public LmCatalogFile(string path, int keepBackups = 20, Func<DateTime>? now = null)
    {
        Path = System.IO.Path.GetFullPath(path);
        _keepBackups = Math.Clamp(keepBackups, 1, 200);
        _now = now ?? (() => DateTime.Now);
    }

    public string Path { get; }
    public string Dir => System.IO.Path.GetDirectoryName(Path)!;
    public string DisabledPath => System.IO.Path.Combine(Dir, System.IO.Path.GetFileNameWithoutExtension(Path) + ".disabled.json");
    public bool Exists => File.Exists(Path);

    public sealed record WriteResult(bool Ok, string? Error, string? BackupName);

    // ---------- reading ----------

    /// <summary>The catalog (enabled LMs from the hub file + disabled ones from the side file). Throws InvalidDataException
    /// with a short reason when the file isn't something the hub would accept.</summary>
    public LmCatalogDoc Read()
    {
        lock (_lock)
        {
            var doc = ParseFile(Path, enabled: true);
            if (File.Exists(DisabledPath))
            {
                var off = ParseFile(DisabledPath, enabled: false);
                doc.Lms.AddRange(off.Lms);
            }
            return doc;
        }
    }

    private static LmCatalogDoc ParseFile(string path, bool enabled)
    {
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new InvalidDataException($"Can't read {System.IO.Path.GetFileName(path)}: {ex.Message}"); }
        return Parse(text, enabled, System.IO.Path.GetFileName(path));
    }

    public static LmCatalogDoc Parse(string text, bool enabled = true, string name = "lms.json")
    {
        JsonObject root;
        try { root = JsonNode.Parse(text, documentOptions: ReadOptions) as JsonObject ?? throw new InvalidDataException($"{name} is not a JSON object."); }
        catch (JsonException ex) { throw new InvalidDataException($"{name} is not valid JSON ({ex.Message})."); }
        var doc = new LmCatalogDoc();
        foreach (var (key, value) in root)
        {
            if (key.Equals("default", StringComparison.OrdinalIgnoreCase)) doc.Default = Str(value, name, key);
            else if (key.Equals("lms", StringComparison.OrdinalIgnoreCase))
            {
                if (value is not JsonArray arr) throw new InvalidDataException($"{name}: \"lms\" must be a list.");
                foreach (var n in arr)
                {
                    if (n is not JsonObject o) throw new InvalidDataException($"{name}: every LM must be an object.");
                    var e = Entry(o, name);
                    e.Enabled = enabled;
                    doc.Lms.Add(e);
                }
            }
            else throw new InvalidDataException($"{name}: unknown key \"{key}\" (the hub refuses unknown keys).");
        }
        return doc;
    }

    private static LmEntry Entry(JsonObject o, string file)
    {
        var e = new LmEntry();
        string? visibility = null;
        bool? pub = null;
        foreach (var (rawKey, v) in o)
        {
            var key = HubKeys.FirstOrDefault(k => k.Equals(rawKey, StringComparison.OrdinalIgnoreCase))
                      ?? throw new InvalidDataException($"{file}: unknown LM key \"{rawKey}\" (the hub refuses unknown keys).");
            try
            {
                switch (key)
                {
                    case "id": e.Id = Str(v, file, key) ?? ""; break;
                    case "name": e.Name = Str(v, file, key); break;
                    case "description": e.Description = Str(v, file, key); break;
                    case "visibility": visibility = Str(v, file, key); break;
                    case "public": pub = v?.GetValue<bool>(); break;
                    case "joinCode": e.JoinCode = Str(v, file, key); break;
                    case "joinCodeFile": e.JoinCodeFile = Str(v, file, key); break;
                    case "maxCabs": e.MaxCabs = v is null ? null : v.GetValue<int>(); break;
                    case "group": e.Group = v is null ? null : v.GetValue<uint>(); break;
                    case "serialFile": e.SerialFile = Str(v, file, key); break;
                    case "sharing": e.Sharing = Str(v, file, key); break;
                    case "seatConflict": e.SeatConflict = Str(v, file, key); break;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException or OverflowException)
            {
                throw new InvalidDataException($"{file}: LM \"{e.Id}\" has a bad \"{key}\" value.");
            }
        }
        if (string.IsNullOrEmpty(e.Id)) throw new InvalidDataException($"{file}: every LM needs an id.");
        var vis = (visibility ?? (pub is false ? "private" : "public")).ToLowerInvariant();
        if (vis is not ("public" or "private")) throw new InvalidDataException($"LM '{e.Id}': visibility must be public or private.");
        if (pub is bool p && visibility is not null && (vis == "public") != p) throw new InvalidDataException($"LM '{e.Id}': \"public\" contradicts \"visibility\".");
        e.Public = vis == "public";
        return e;
    }

    private static string? Str(JsonNode? v, string file, string key)
    {
        if (v is null) return null;
        try { return v.GetValue<string>(); }
        catch (InvalidOperationException) { throw new InvalidDataException($"{file}: \"{key}\" must be text."); }
    }

    // ---------- secrets next to the file ----------

    public string Resolve(string relative) => System.IO.Path.GetFullPath(System.IO.Path.Combine(Dir, relative));

    /// <summary>A join code is set: inline, or a non-empty joinCodeFile. The code itself is never returned.</summary>
    public bool HasJoinCode(LmEntry e) => !string.IsNullOrEmpty(e.JoinCode) || FileHasText(e.JoinCodeFile);

    public bool HasSerial(LmEntry e) => FileHasText(e.SerialFile);

    private bool FileHasText(string? rel)
    {
        if (string.IsNullOrWhiteSpace(rel)) return false;
        try { var p = Resolve(rel); return File.Exists(p) && File.ReadAllText(p).Trim().Length > 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    /// <summary>The secret file name for an LM: &lt;id&gt;.code / &lt;id&gt;.serial next to lms.json.</summary>
    public static string SecretFileName(string id, string kind) => id + "." + kind;

    // ---------- validation (the hub's rules + ours) ----------

    public static bool ValidId(string id) => id.Length is > 0 and <= 32 && id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_');

    public static string? NormSharing(string? s) => (s ?? "isolated").Trim().ToLowerInvariant() switch
    {
        "isolated" => "isolated",
        "shared-experimental" or "shared" => "shared-experimental",
        _ => null,
    };

    public static string? NormSeatConflict(string? s) => (s ?? "keep").Trim().ToLowerInvariant() switch
    {
        "keep" or "keep-existing" or "refuse" => "keep",
        "replace" or "replace-existing" => "replace",
        _ => null,
    };

    /// <summary>Why the hub would refuse this catalog (null = fine). <paramref name="pendingCodes"/>: LM ids whose new
    /// code is about to be written (they count as having one).</summary>
    public string? Problem(LmCatalogDoc doc, ISet<string>? pendingCodes = null)
    {
        if (doc.Lms.Count > MaxLms) return $"At most {MaxLms} LMs.";
        if (!doc.Enabled.Any()) return "The hub needs at least one LM that is switched on.";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var lm in doc.Lms)
        {
            if (!ValidId(lm.Id)) return $"LM id '{lm.Id}' must be 1-32 of a-z 0-9 - _.";
            if (!seen.Add(lm.Id)) return $"LM id '{lm.Id}' is listed twice.";
            if (lm.MaxCabs is < 1 or > MaxSeats) return $"LM '{lm.Id}': max cabs must be 1-{MaxSeats}.";
            if (NormSharing(lm.Sharing) is null) return $"LM '{lm.Id}': sharing must be isolated or shared-experimental.";
            if (NormSeatConflict(lm.SeatConflict) is null) return $"LM '{lm.Id}': seat conflict must be keep or replace.";
            if (lm.Enabled && lm.JoinCodeFile is { Length: > 0 } && string.IsNullOrEmpty(lm.JoinCode) && pendingCodes?.Contains(lm.Id) != true && !FileHasText(lm.JoinCodeFile))
                return $"LM '{lm.Id}': its join code file {lm.JoinCodeFile} is missing or empty (the hub would not start).";
            if (lm.Enabled && !lm.Public && !HasJoinCode(lm) && pendingCodes?.Contains(lm.Id) != true)
                return $"LM '{lm.Id}' is private but has no join code.";
        }
        if (doc.Default is { Length: > 0 } d && !doc.Enabled.Any(l => l.Id == d))
            return $"The default LM '{d}' is not in the list or is switched off.";
        return null;
    }

    // ---------- writing ----------

    /// <summary>Validate, back up, write secrets (user-only), write the catalog and its side file atomically.</summary>
    public WriteResult Write(LmCatalogDoc doc, IReadOnlyDictionary<string, string>? newCodes = null, IReadOnlyDictionary<string, string>? newSerials = null)
    {
        lock (_lock)
        {
            doc = doc.Clone();
            var problem = Problem(doc, newCodes?.Keys.ToHashSet());
            if (problem is not null) return new(false, problem, null);
            try
            {
                Directory.CreateDirectory(Dir);
                foreach (var (id, code) in newCodes ?? new Dictionary<string, string>())
                {
                    var lm = doc.Find(id)!;
                    var rel = SecretFileName(id, "code");
                    WriteSecret(Resolve(rel), code.Trim() + "\n");
                    lm.JoinCodeFile = rel;
                    lm.JoinCode = null;
                }
                foreach (var (id, serial) in newSerials ?? new Dictionary<string, string>())
                {
                    var lm = doc.Find(id)!;
                    var rel = SecretFileName(id, "serial");
                    WriteSecret(Resolve(rel), serial.Trim() + "\n");
                    lm.SerialFile = rel;
                }
                var stamp = _now().ToString("yyyyMMdd-HHmmss-fff");
                string? backup = null;
                if (File.Exists(Path))
                {
                    backup = Path + BackupMarker + stamp;
                    File.Copy(Path, backup, overwrite: true);
                    UserOnly(backup);
                }
                var off = doc.Lms.Where(l => !l.Enabled).ToList();
                if (File.Exists(DisabledPath))
                {
                    var ob = DisabledPath + BackupMarker + stamp;
                    File.Copy(DisabledPath, ob, overwrite: true);
                    UserOnly(ob);
                }
                // The side file first: if the main write fails, the hub file is untouched and nothing is lost.
                if (off.Count > 0 || File.Exists(DisabledPath))
                    Atomic(DisabledPath, Serialize(new LmCatalogDoc { Lms = off }, header: "// LMs switched off in the card server's Settings page. The hub does not read this file.\n"));
                var on = new LmCatalogDoc { Default = doc.Default is { Length: > 0 } ? doc.Default : null, Lms = doc.Lms.Where(l => l.Enabled).ToList() };
                Atomic(Path, Serialize(on, Header));
                Prune();
                return new(true, null, backup is null ? null : System.IO.Path.GetFileName(backup));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new(false, "Could not write the LM list: " + ex.Message, null);
            }
        }
    }

    /// <summary>The hub's JSON for this catalog (only hub keys; defaults left out).</summary>
    public static string Serialize(LmCatalogDoc doc, string header = Header)
    {
        var root = new JsonObject();
        if (doc.Default is { Length: > 0 } d) root["default"] = d;
        var arr = new JsonArray();
        foreach (var l in doc.Lms)
        {
            var o = new JsonObject { ["id"] = l.Id };
            if (!string.IsNullOrEmpty(l.Name)) o["name"] = l.Name;
            if (!string.IsNullOrEmpty(l.Description)) o["description"] = l.Description;
            o["visibility"] = l.Public ? "public" : "private";
            if (!string.IsNullOrEmpty(l.JoinCode)) o["joinCode"] = l.JoinCode;
            if (!string.IsNullOrEmpty(l.JoinCodeFile)) o["joinCodeFile"] = l.JoinCodeFile;
            if (l.MaxCabs is int m) o["maxCabs"] = m;
            if (l.Group is uint g) o["group"] = g;
            if (!string.IsNullOrEmpty(l.SerialFile)) o["serialFile"] = l.SerialFile;
            if (NormSharing(l.Sharing) is "shared-experimental") o["sharing"] = "shared-experimental";
            if (NormSeatConflict(l.SeatConflict) is "replace") o["seatConflict"] = "replace";
            arr.Add(o);
        }
        root["lms"] = arr;
        return header + root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n";
    }

    public IReadOnlyList<string> Backups() =>
        Directory.Exists(Dir)
            ? Directory.GetFiles(Dir, System.IO.Path.GetFileName(Path) + BackupMarker + "*").OrderBy(f => f, StringComparer.Ordinal).ToList()
            : Array.Empty<string>();

    private void Prune()
    {
        foreach (var file in new[] { Path, DisabledPath })
        {
            var all = Directory.GetFiles(Dir, System.IO.Path.GetFileName(file) + BackupMarker + "*").OrderBy(f => f, StringComparer.Ordinal).ToList();
            foreach (var old in all.Take(Math.Max(0, all.Count - _keepBackups)))
                try { File.Delete(old); } catch (IOException) { }
        }
    }

    private static void Atomic(string path, string text)
    {
        var tmp = path + ".web-tmp";
        var mode = ModeFor(path, secret: false);
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        SetMode(tmp, mode);
        File.Move(tmp, path, overwrite: true);
    }

    private void WriteSecret(string path, string text)
    {
        var tmp = path + ".web-tmp";
        // A secret file may be read by the hub's group (if lms.json is), never by others.
        var mode = ModeFor(Path, secret: true);
        // Create the temp file with its final mode before any secret byte is written.
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            SetMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var b = new UTF8Encoding(false).GetBytes(text);
            fs.Write(b, 0, b.Length);
        }
        SetMode(tmp, mode);
        File.Move(tmp, path, overwrite: true);
    }

    private const UnixFileMode UserRw = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Keep the mode an operator gave the file (a standalone hub running as another user may need group read);
    /// a new file is user-only. Secrets never get more than user rw + group read.</summary>
    private static UnixFileMode? ModeFor(string existing, bool secret)
    {
        if (OperatingSystem.IsWindows()) return null;
        UnixFileMode m;
        try { m = File.Exists(existing) ? File.GetUnixFileMode(existing) : UserRw; }
        catch (IOException) { m = UserRw; }
        m &= secret ? UserRw | UnixFileMode.GroupRead : UserRw | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead;
        return m | UserRw;
    }

    private static void SetMode(string file, UnixFileMode? mode)
    {
        if (mode is { } m && !OperatingSystem.IsWindows())
            try { File.SetUnixFileMode(file, m); } catch (IOException) { }
    }

    private static void UserOnly(string file) => SetMode(file, OperatingSystem.IsWindows() ? null : UserRw);
}
