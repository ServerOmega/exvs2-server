using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Operator;

/// <summary>
/// Reads and edits Configurations/server.json for the operator pages. Every write: edit a copy, validate it the way the
/// server binds it at startup, back up the current file (server.json.bak-web-*, last <see cref="KeepBackups"/>), write
/// to a temp file and move it over. The file's BOM and other keys are kept. Secrets are never logged or returned.
/// </summary>
public sealed class ServerJsonStore
{
    public const string BackupMarker = ".bak-web-";
    public const int KeepBackups = 20;
    private readonly object _lock = new();
    private readonly Func<DateTime> _now;

    public ServerJsonStore(string path, Func<DateTime>? now = null)
    {
        Path = System.IO.Path.GetFullPath(path);
        _now = now ?? (() => DateTime.Now);
    }

    public string Path { get; }

    public sealed record WriteResult(bool Ok, string? Error, string? BackupName, CardServerConfig? Config);

    private static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public JsonObject ReadSection()
    {
        lock (_lock) return Section(Parse(File.ReadAllText(Path)));
    }

    /// <summary>The file bound like the server binds it (TagSecret and the password hash included).</summary>
    public CardServerConfig ReadConfig()
    {
        lock (_lock) return Bind(File.ReadAllText(Path)) ?? throw new InvalidDataException("server.json has no CardServerConfig.");
    }

    public static JsonObject Parse(string text) =>
        JsonNode.Parse(text, documentOptions: ReadOptions) as JsonObject ?? throw new InvalidDataException("server.json is not a JSON object.");

    /// <summary>The CardServerConfig section (created if missing).</summary>
    public static JsonObject Section(JsonObject root)
    {
        if (root[CardServerConfig.CARD_SERVER_SECTION] is JsonObject s) return s;
        var n = new JsonObject();
        root[CardServerConfig.CARD_SERVER_SECTION] = n;
        return n;
    }

    public static JsonObject Obj(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject o) return o;
        var n = new JsonObject();
        parent[name] = n;
        return n;
    }

    public static CardServerConfig? Bind(string json)
    {
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var conf = new ConfigurationBuilder().AddJsonStream(ms).Build();
        return conf.GetSection(CardServerConfig.CARD_SERVER_SECTION).Get<CardServerConfig>();
    }

    public WriteResult Update(Action<JsonObject> edit)
    {
        lock (_lock)
        {
            string text;
            byte[] raw;
            try { raw = File.ReadAllBytes(Path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(false, "Could not read server.json: " + ex.Message, null, null); }
            var bom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
            text = new UTF8Encoding(false).GetString(raw, bom ? 3 : 0, raw.Length - (bom ? 3 : 0));

            JsonObject root;
            try { root = Parse(text); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { return new(false, "server.json is not valid JSON, so nothing was changed: " + ex.Message, null, null); }
            edit(Section(root));
            var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

            CardServerConfig? cfg;
            try { cfg = Bind(json); }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException) { return new(false, "That value doesn't fit server.json, so nothing was changed: " + ex.Message, null, null); }
            if (cfg is null) return new(false, "server.json has no CardServerConfig.", null, null);
            if (!MiniValidation.MiniValidator.TryValidate(cfg, true, out var errors))
                return new(false, "Not valid: " + string.Join("; ", errors.SelectMany(e => e.Value.Select(v => e.Key + ": " + v))), null, null);

            var dir = System.IO.Path.GetDirectoryName(Path)!;
            var backup = Path + BackupMarker + _now().ToString("yyyyMMdd-HHmmss-fff");
            try
            {
                File.Copy(Path, backup, overwrite: false);
                UserOnly(backup);
                var tmp = Path + ".web-tmp";
                var bytes = (bom ? new byte[] { 0xEF, 0xBB, 0xBF } : Array.Empty<byte>()).Concat(new UTF8Encoding(false).GetBytes(json + Environment.NewLine)).ToArray();
                File.WriteAllBytes(tmp, bytes);
                UserOnly(tmp);
                File.Move(tmp, Path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new(false, "Could not write server.json: " + ex.Message, null, null);
            }
            Prune(dir);
            return new(true, null, System.IO.Path.GetFileName(backup), cfg);
        }
    }

    public IReadOnlyList<string> Backups() =>
        Directory.GetFiles(System.IO.Path.GetDirectoryName(Path)!, System.IO.Path.GetFileName(Path) + BackupMarker + "*").OrderBy(f => f, StringComparer.Ordinal).ToList();

    private void Prune(string dir)
    {
        var all = Backups();
        foreach (var old in all.Take(Math.Max(0, all.Count - KeepBackups)))
            try { File.Delete(old); } catch (IOException) { }
    }

    private static void UserOnly(string file)
    {
        if (!OperatingSystem.IsWindows())
            try { File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch (IOException) { }
    }
}
