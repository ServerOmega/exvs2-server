using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Operator;

public sealed record ConfigHistoryRow(string Id, DateTime Utc, long Bytes, string Summary);
public sealed record ConfigBackupResult(bool Success, string Message, string? Backup = null);

/// <summary>
/// [2026-12-17 config backup] Full server.json backup download, restore from an uploaded file, and change history with
/// revert. Every write goes through <see cref="ServerJsonStore.Update"/> (validated, backed up, atomic). History is the
/// server.json.bak-web-* copies the store already makes before each save, plus copies made before a restore.
/// Restored or reverted files keep the current locked values (Relay.ForwardData, NetcodeCheck, HookLock, retired
/// WebSetup keys), so a backup can't turn relaying or netcode changes on.
/// </summary>
public sealed class ConfigBackupService
{
    public const int MaxUploadBytes = 2 * 1024 * 1024;
    private readonly ServerJsonStore _store;
    private readonly OperatorAuditLog? _audit;

    public ConfigBackupService(ServerJsonStore store, OperatorAuditLog? audit = null) { _store = store; _audit = audit; }

    public string Path_ => _store.Path;

    public byte[] Download() => File.ReadAllBytes(_store.Path);

    /// <summary>Zip with server.json and the operator data files that hold no passwords? Accounts are included only as
    /// hashes; callers must be admins.</summary>
    public byte[] FullBundle(string dataDir)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            zip.CreateEntryFromFile(_store.Path, "Configurations/server.json");
            foreach (var name in new[] { "operator-accounts.json", "operator-maintenance.json", "operator-security.json" })
            {
                var p = Path.Combine(dataDir, name);
                if (File.Exists(p)) zip.CreateEntryFromFile(p, "Data/" + name);
            }
        }
        return ms.ToArray();
    }

    public List<ConfigHistoryRow> History()
    {
        var rows = new List<ConfigHistoryRow>();
        var current = SafeRead(_store.Path);
        foreach (var b in _store.Backups().OrderByDescending(x => x, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(b);
            var stamp = name[(name.IndexOf(ServerJsonStore.BackupMarker, StringComparison.Ordinal) + ServerJsonStore.BackupMarker.Length)..];
            var utc = DateTime.TryParseExact(stamp, "yyyyMMdd-HHmmss-fff", null, System.Globalization.DateTimeStyles.AssumeLocal, out var t) ? t.ToUniversalTime() : File.GetLastWriteTimeUtc(b);
            rows.Add(new ConfigHistoryRow(name, utc, new FileInfo(b).Length, Summarize(SafeRead(b), current)));
        }
        return rows;
    }

    private static string SafeRead(string p) { try { return File.ReadAllText(p); } catch (IOException) { return ""; } }

    /// <summary>Which options differ between a saved copy and the current file.</summary>
    public static string Summarize(string before, string after)
    {
        try
        {
            var a = Flat(ServerJsonStore.Section(ServerJsonStore.Parse(before.TrimStart('﻿'))));
            var b = Flat(ServerJsonStore.Section(ServerJsonStore.Parse(after.TrimStart('﻿'))));
            var changed = a.Keys.Union(b.Keys).Where(k => a.GetValueOrDefault(k) != b.GetValueOrDefault(k)).OrderBy(k => k).ToList();
            if (changed.Count == 0) return "no differences";
            return string.Join(", ", changed.Take(8)) + (changed.Count > 8 ? $" and {changed.Count - 8} more" : "");
        }
        catch (Exception) { return ""; }
    }

    private static Dictionary<string, string> Flat(JsonObject o)
    {
        var d = new Dictionary<string, string>();
        void Walk(JsonNode? n, string path)
        {
            if (n is JsonObject obj) { foreach (var kv in obj) Walk(kv.Value, path.Length == 0 ? kv.Key : path + "." + kv.Key); }
            else d[path] = n?.ToJsonString() ?? "null";
        }
        Walk(o, "");
        return d;
    }

    private string? BackupPath(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Contains('/') || id.Contains('\\') || id.Contains("..")) return null;
        return _store.Backups().FirstOrDefault(b => Path.GetFileName(b) == id);
    }

    public ConfigBackupResult Revert(string who, string id)
    {
        var p = BackupPath(id);
        if (p is null) return new(false, "That saved copy doesn't exist.");
        return ReplaceFrom(who, File.ReadAllText(p), "reverted settings", id);
    }

    public ConfigBackupResult Restore(string who, string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > MaxUploadBytes) return new(false, "That file is too big to be a server.json.");
        return ReplaceFrom(who, text, "restored settings", "uploaded file");
    }

    private ConfigBackupResult ReplaceFrom(string who, string text, string action, string source)
    {
        JsonObject incoming;
        try { incoming = ServerJsonStore.Parse(text.TrimStart('﻿')); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return new(false, "That file isn't valid JSON, so nothing was changed."); }
        JsonObject incomingSection;
        try { incomingSection = ServerJsonStore.Section(incoming); }
        catch (Exception) { return new(false, "That file has no CardServerConfig section, so nothing was changed."); }
        if (ServerJsonStore.Bind(incoming.ToJsonString()) is null) return new(false, "That file isn't a server.json, so nothing was changed.");

        var kept = new List<string>();
        var w = _store.Update(current =>
        {
            // remember locked values
            var locked = new Dictionary<string, JsonNode?>();
            foreach (var path in LockedPaths())
                locked[path] = GetPath(current, path)?.DeepClone();
            foreach (var key in current.Select(kv => kv.Key).ToList()) current.Remove(key);
            foreach (var kv in incomingSection.ToList()) current[kv.Key] = kv.Value?.DeepClone();
            foreach (var (path, value) in locked)
            {
                var now = GetPath(current, path);
                if ((now?.ToJsonString() ?? "null") == (value?.ToJsonString() ?? "null")) continue;
                kept.Add(path);
                SetPath(current, path, value?.DeepClone());
            }
        });
        if (!w.Ok) return new(false, w.Error ?? "Couldn't write server.json.");
        _audit?.Add(who, action, source, kept.Count == 0 ? "" : "kept locked: " + string.Join(", ", kept));
        return new(true, "Saved. Options that don't apply right away take effect after a restart." + (kept.Count == 0 ? "" : " Kept locked settings: " + string.Join(", ", kept) + "."), w.BackupName);
    }

    private static IEnumerable<string> LockedPaths()
    {
        foreach (var o in ConfigOptions.All.Where(o => o.Locked)) yield return o.Path;
    }

    private static JsonNode? GetPath(JsonObject root, string path)
    {
        JsonNode? n = root;
        foreach (var part in path.Split('.'))
        {
            if (n is not JsonObject o) return null;
            n = o.FirstOrDefault(kv => string.Equals(kv.Key, part, StringComparison.OrdinalIgnoreCase)).Value;
        }
        return n;
    }

    private static void SetPath(JsonObject root, string path, JsonNode? value)
    {
        var parts = path.Split('.');
        var o = root;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var key = o.Select(kv => kv.Key).FirstOrDefault(k => string.Equals(k, parts[i], StringComparison.OrdinalIgnoreCase)) ?? parts[i];
            if (o[key] is JsonObject next) { o = next; continue; }
            var made = new JsonObject();
            o[key] = made;
            o = made;
        }
        var last = o.Select(kv => kv.Key).FirstOrDefault(k => string.Equals(k, parts[^1], StringComparison.OrdinalIgnoreCase)) ?? parts[^1];
        if (value is null) o.Remove(last); else o[last] = value;
    }
}
