using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Operator;

/// <summary>One server.json option as the "All options" page shows it.</summary>
public sealed record ConfigOption(
    string Path, string Section, string Name, string Kind, string Description, string Group,
    bool Secret, bool Locked, string? LockReason, bool Live, IReadOnlyList<string>? Choices, double? Min, double? Max,
    PropertyInfo[] Chain);

/// <summary>
/// [2026-12-17 all options] Every option of the card server config (CardServerConfig and everything under it: online
/// matching, LM hub and browser, relay, federation...), found by reflection once at startup. Scalars, enums and simple
/// lists can be edited; lists of objects (server list, game folders, peers...) are edited on their own panels or in
/// server.json. Groups decide which permission can change an option. Secrets are write-only. A few options are locked
/// (see <see cref="Locks"/>). Descriptions come from the XML doc comments shipped beside the server (first sentence).
/// </summary>
public static class ConfigOptions
{
    public const string GroupMatchmaking = "matchmaking", GroupLm = "lm", GroupCard = "card", GroupAdmin = "admin";

    /// <summary>Options that can't be changed from the web UI, and why.</summary>
    public static readonly IReadOnlyDictionary<string, string> Locks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Relay.ForwardData"] = "Game-packet relaying stays off. Players who can't connect need their own connection fixed (VPN, CGNAT...), not the relay.",
        ["NetcodeCheck"] = "Netcode checks protect every match. Change them in server.json only, with care.",
        ["HookLock"] = "Hook version rules protect netcode for every player. Change them in server.json only, with care.",
        ["WebSetup.Completed"] = "Set by the Setup page.",
        ["WebSetup.StepsDone"] = "Set by the Setup page.",
        ["WebSetup.OperatorPasswordHash"] = "Retired: each person has their own account now.",
        ["WebSetup.LoopbackIsOperator"] = "Retired: everyone signs in with an account, including on the PC running the server.",
        ["AutoUpdate.ServiceName"] = "The updater runs as root; change the systemd service name in server.json on the server only.",
        ["AutoUpdate.FeedUrl"] = "Change the release feed address in server.json on the server only.",
    };

    /// <summary>Top-level sections and the group (permission) that changes them; anything else top-level is "card".</summary>
    private static readonly Dictionary<string, string> Groups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["OnlineMatching"] = GroupMatchmaking, ["ConnectionFilter"] = GroupMatchmaking, ["LoadBlackList"] = GroupMatchmaking,
        ["CustomRooms"] = GroupMatchmaking, ["Federation"] = GroupMatchmaking, ["Relay"] = GroupMatchmaking, ["Status"] = GroupMatchmaking,
        ["PlayerList"] = GroupMatchmaking, ["Friends"] = GroupMatchmaking, ["Leaderboard"] = GroupMatchmaking, ["OnlineTag"] = GroupMatchmaking,
        ["HookLock"] = GroupMatchmaking, ["NetcodeCheck"] = GroupMatchmaking, ["MasterServer"] = GroupMatchmaking,
        ["LmHub"] = GroupLm, ["LmBrowser"] = GroupLm, ["GameFolders"] = GroupLm,
        ["Security"] = GroupAdmin, ["WebSetup"] = GroupAdmin, ["HubPass"] = GroupAdmin, ["AutoUpdate"] = GroupAdmin,
    };

    /// <summary>Options the running server reads on every use, so a save applies right away. Everything else is saved
    /// to server.json and applies after a restart (shown as "applies after restart").</summary>
    public static readonly IReadOnlySet<string> LivePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ServerName", "RegionCode", "WebSetup.ImagesFolder", "GameConfigurations.TrainingMinutes",
        "LoadBlackList.ThresholdDelayedRtt", "LoadBlackList.ThresholdDelayedFrame", "PlayerList.PublicPlayerList", "PlayerList.ListPublicRooms",
    };

    private static readonly string[] SecretWords = { "secret", "password", "token", "salt", "passphrase", "privatekey", "apikey" };

    public static bool IsSecretName(string name)
    {
        var n = name.ToLowerInvariant();
        if (n.EndsWith("file") || n.EndsWith("path") || n.EndsWith("dir") || n.EndsWith("directory") || n.EndsWith("url") || n.EndsWith("set")) return false;
        return SecretWords.Any(n.Contains) || n.EndsWith("hash") || n.EndsWith("pass") || (n.EndsWith("key") && !n.EndsWith("hookkey"));
    }

    private static readonly Lazy<IReadOnlyList<ConfigOption>> _all = new(() => Discover(LoadDocs()));
    public static IReadOnlyList<ConfigOption> All => _all.Value;
    public static ConfigOption? Find(string path) => All.FirstOrDefault(o => string.Equals(o.Path, path, StringComparison.OrdinalIgnoreCase));

    public static List<ConfigOption> Discover(IReadOnlyDictionary<string, string>? docs = null)
    {
        var list = new List<ConfigOption>();
        Walk(typeof(CardServerConfig), "", new List<PropertyInfo>(), list, docs ?? new Dictionary<string, string>(), 0);
        return list;
    }

    private static void Walk(Type t, string prefix, List<PropertyInfo> chain, List<ConfigOption> list, IReadOnlyDictionary<string, string> docs, int depth)
    {
        if (depth > 6) return;
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!p.CanRead || !p.CanWrite || p.GetIndexParameters().Length > 0 || p.GetSetMethod() is null) continue;
            var path = prefix.Length == 0 ? p.Name : prefix + "." + p.Name;
            var kind = KindOf(p.PropertyType);
            var next = new List<PropertyInfo>(chain) { p };
            if (kind == "object")
            {
                Walk(p.PropertyType, path, next, list, docs, depth + 1);
                continue;
            }
            var top = path.Split('.')[0];
            var section = prefix.Length == 0 ? "General" : prefix;
            var group = prefix.Length == 0 ? GroupCard : Groups.TryGetValue(top, out var g) ? g : GroupCard;
            var lockReason = Locks.TryGetValue(path, out var lr) ? lr : Locks.TryGetValue(top, out var lt) ? lt : null;
            // [JsonIgnore] keeps secrets out of logs and the config dump; IConfiguration still binds them from server.json, so a
            // secret text field stays editable (write-only). Anything else marked [JsonIgnore] isn't meant for this page.
            if (p.GetCustomAttribute<JsonIgnoreAttribute>() is not null && lockReason is null && !(IsSecretName(p.Name) && kind == "text"))
                lockReason = "Not settable here.";
            if (kind == "unsupported") lockReason ??= "This is a list of entries: edit it on its own panel or in server.json.";
            var under = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            IReadOnlyList<string>? choices = under.IsEnum ? Enum.GetNames(under) : null;
            var (min, max) = Range(under, p.Name);
            docs.TryGetValue("P:" + p.DeclaringType!.FullName + "." + p.Name, out var doc);
            list.Add(new ConfigOption(path, section, p.Name, kind, doc ?? "", group, IsSecretName(p.Name) && kind == "text",
                lockReason is not null, lockReason, LivePaths.Contains(path), choices, min, max, next.ToArray()));
        }
    }

    public static string KindOf(Type t)
    {
        var u = Nullable.GetUnderlyingType(t) ?? t;
        if (u == typeof(bool)) return "toggle";
        if (u == typeof(int) || u == typeof(uint) || u == typeof(long) || u == typeof(short) || u == typeof(ushort) || u == typeof(byte)) return "integer";
        if (u == typeof(double) || u == typeof(float) || u == typeof(decimal)) return "number";
        if (u == typeof(string)) return "text";
        if (u.IsEnum) return "choice";
        if (u == typeof(List<string>) || u == typeof(string[]) || u == typeof(List<int>) || u == typeof(uint[]) || u == typeof(int[]) || u == typeof(double[])) return "list";
        if (typeof(IEnumerable).IsAssignableFrom(u)) return "unsupported";
        if (u.IsClass && u.Namespace?.StartsWith("ServerInfinite", StringComparison.Ordinal) == true) return "object";
        return "unsupported";
    }

    private static (double?, double?) Range(Type u, string name)
    {
        double? min = null, max = null;
        if (u == typeof(uint) || u == typeof(ushort) || u == typeof(byte)) min = 0;
        if (u == typeof(uint)) max = uint.MaxValue;
        if (u == typeof(int)) { min = int.MinValue; max = int.MaxValue; }
        var n = name.ToLowerInvariant();
        if (n.EndsWith("port")) { min = 0; max = 65535; }
        else if (n.EndsWith("seconds") || n.EndsWith("ms") || n.EndsWith("minutes") || n.EndsWith("hours") || n.EndsWith("days") || n.StartsWith("max") || n.EndsWith("count")) min = Math.Max(min ?? 0, 0);
        return (min, max);
    }

    // ---------- values ----------

    public static object? Get(object root, ConfigOption o)
    {
        object? cur = root;
        foreach (var p in o.Chain)
        {
            if (cur is null) return null;
            cur = p.GetValue(cur);
        }
        return cur;
    }

    /// <summary>Sets the value on a live config object (only for <see cref="LivePaths"/>).</summary>
    public static void Set(object root, ConfigOption o, object? value)
    {
        object? cur = root;
        for (var i = 0; i < o.Chain.Length - 1; i++)
        {
            var next = o.Chain[i].GetValue(cur);
            if (next is null) { next = Activator.CreateInstance(o.Chain[i].PropertyType); o.Chain[i].SetValue(cur, next); }
            cur = next;
        }
        o.Chain[^1].SetValue(cur, value);
    }

    public static string Show(object? v) => v switch
    {
        null => "",
        bool b => b ? "true" : "false",
        IFormattable f when v is not Enum => f.ToString(null, CultureInfo.InvariantCulture),
        string s => s,
        IEnumerable e => string.Join(", ", e.Cast<object?>().Select(Show)),
        _ => v.ToString() ?? "",
    };

    /// <summary>Parses the text the page sent into the option's type, or explains what's wrong (one line).</summary>
    public static bool TryParse(ConfigOption o, string? text, out object? value, out JsonNode? json, out string? error)
    {
        value = null; json = null; error = null;
        var type = o.Chain[^1].PropertyType;
        var u = Nullable.GetUnderlyingType(type) ?? type;
        var s = (text ?? "").Trim();
        try
        {
            switch (o.Kind)
            {
                case "toggle":
                    if (!bool.TryParse(s, out var b)) { error = "Choose on or off."; return false; }
                    value = b; json = JsonValue.Create(b); return true;
                case "integer":
                {
                    if (!long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) { error = "Enter a whole number."; return false; }
                    if (o.Min is { } mn && l < mn || o.Max is { } mx && l > mx) { error = $"Use a number from {o.Min} to {o.Max}."; return false; }
                    value = Convert.ChangeType(l, u, CultureInfo.InvariantCulture);
                    json = JsonValue.Create(l); return true;
                }
                case "number":
                {
                    if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || double.IsNaN(d) || double.IsInfinity(d)) { error = "Enter a number."; return false; }
                    if (o.Min is { } mn && d < mn || o.Max is { } mx && d > mx) { error = $"Use a number from {o.Min} to {o.Max}."; return false; }
                    value = Convert.ChangeType(d, u, CultureInfo.InvariantCulture);
                    json = JsonValue.Create(d); return true;
                }
                case "text":
                    if (s.Length > 4096) { error = "That's too long."; return false; }
                    value = s; json = JsonValue.Create(s); return true;
                case "choice":
                    if (!Enum.TryParse(u, s, true, out var ev) || !Enum.IsDefined(u, ev!) || int.TryParse(s, out _)) { error = "Choose one of the listed values."; return false; }
                    value = ev; json = JsonValue.Create(ev!.ToString()); return true;
                case "list":
                {
                    var parts = s.Split(new[] { ',', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    var arr = new JsonArray();
                    if (u == typeof(List<string>) || u == typeof(string[]))
                    {
                        foreach (var x in parts) arr.Add(x);
                        value = u == typeof(string[]) ? parts : parts.ToList();
                    }
                    else if (u == typeof(double[]))
                    {
                        var ds = new List<double>();
                        foreach (var x in parts) { if (!double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) { error = "Enter numbers separated by commas."; return false; } ds.Add(d); arr.Add(d); }
                        value = ds.ToArray();
                    }
                    else
                    {
                        var ls = new List<long>();
                        foreach (var x in parts) { if (!long.TryParse(x, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) || (u == typeof(uint[]) && (l < 0 || l > uint.MaxValue)) || (u != typeof(uint[]) && (l < int.MinValue || l > int.MaxValue))) { error = "Enter whole numbers separated by commas."; return false; } ls.Add(l); arr.Add(l); }
                        value = u == typeof(uint[]) ? ls.Select(x => (uint)x).ToArray() : u == typeof(int[]) ? ls.Select(x => (int)x).ToArray() : ls.Select(x => (int)x).ToList();
                    }
                    json = arr; return true;
                }
                default:
                    error = "This option can't be edited here."; return false;
            }
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException or ArgumentException)
        {
            error = "That value doesn't fit this option."; return false;
        }
    }

    // ---------- descriptions ----------

    private static IReadOnlyDictionary<string, string> LoadDocs()
    {
        var map = new Dictionary<string, string>();
        try
        {
            var asm = typeof(CardServerConfig).Assembly;
            var name = asm.GetName().Name + ".xml";
            var file = new[] { AppContext.BaseDirectory, Path.GetDirectoryName(Environment.ProcessPath) ?? "" }
                .Where(d => d.Length > 0).Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
            if (file is null) return map;
            foreach (var m in XDocument.Load(file).Descendants("member"))
            {
                var key = (string?)m.Attribute("name");
                var summary = m.Element("summary");
                if (key is null || summary is null || !key.StartsWith("P:ServerInfinite.Models.Config", StringComparison.Ordinal)) continue;
                var text = string.Join(" ", summary.DescendantNodes().OfType<XText>().Select(x => x.Value)).Replace('\n', ' ');
                text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
                text = System.Text.RegularExpressions.Regex.Replace(text, @"^\[[^\]]*\]\s*", ""); // drop "[2026-11-18 ...]" tags
                var cut = text.IndexOf(". ", StringComparison.Ordinal);
                if (cut > 0) text = text[..(cut + 1)];
                if (text.Length > 200) text = text[..197] + "...";
                map[key] = text;
            }
        }
        catch (Exception) { }
        return map;
    }
}
