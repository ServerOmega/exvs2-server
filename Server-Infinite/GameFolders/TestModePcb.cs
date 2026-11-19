using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ServerInfinite.GameFolders;

/// <summary>
/// [exvs2-lobbies 2026-11-19] Test-menu values in 29\testmode_pcb.json (svd1 body:
/// {"format_version":1,"storage":{"&lt;dotted key&gt;":{"value":N,"type":1},...}}). Reads TERMINAL No.
/// (.TestModeParam.game.networkId, 1-16) and every ...battleMode value, and changes them by replacing only the digits
/// of those numbers: every other byte of the body and the trailing bytes stay as they were, the hash is recomputed.
/// </summary>
public static class TestModePcb
{
    public const string RelativePath = "29/testmode_pcb.json";
    public const string TerminalKey = ".TestModeParam.game.networkId";
    public const int MinTerminal = 1, MaxTerminal = 16;
    public const long OnlineBattleMode = 0;

    public sealed record Value(string Key, long Number, int Start, int Length);

    public sealed class State
    {
        public bool Ok { get; init; }
        public string? Error { get; init; }
        public int? Terminal { get; init; }
        public List<(string Key, long Value)> BattleModes { get; init; } = new();
        internal Svd1File? File { get; init; }
        internal List<Value> Values { get; init; } = new();
    }

    public static bool IsBattleModeKey(string key) => key.EndsWith(".battleMode", StringComparison.Ordinal);

    /// <summary>".TestModeParam.gameServerPcb.settingFile.[4].group.[0].battleMode" → "settingFile[4] group[0]".</summary>
    public static string ShortKey(string key)
    {
        var t = key.Replace(".TestModeParam.gameServerPcb.", "", StringComparison.Ordinal).Replace(".[", "[", StringComparison.Ordinal);
        if (t.EndsWith(".battleMode", StringComparison.Ordinal)) t = t[..^".battleMode".Length];
        return t.Replace('.', ' ');
    }

    public static State Read(byte[] data)
    {
        var f = Svd1File.TryParse(data, out var err);
        if (f is null) return new State { Error = err };
        if (f.Version != 1) return new State { Error = $"svd1 version {f.Version} can't be changed safely" };
        if (!f.HashOk) return new State { Error = "the svd1 checksum doesn't match, so the file isn't changed" };
        if (!TryValues(f.Body, out var values, out err)) return new State { Error = err };
        var term = values.FirstOrDefault(v => v.Key == TerminalKey);
        return new State
        {
            Ok = true, File = f, Values = values,
            Terminal = term is null ? null : (int)Math.Clamp(term.Number, int.MinValue, int.MaxValue),
            BattleModes = values.Where(v => IsBattleModeKey(v.Key)).Select(v => (v.Key, v.Number)).ToList(),
        };
    }

    /// <summary>Finds every storage entry's numeric "value" and where its digits are in the body.</summary>
    private static bool TryValues(byte[] body, out List<Value> values, out string? error)
    {
        values = new();
        error = null;
        try
        {
            var r = new Utf8JsonReader(body, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow });
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) { error = "the body isn't a JSON object"; return false; }
            var sawStorage = false;
            while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
            {
                var name = r.GetString();
                r.Read();
                if (name != "storage" || r.TokenType != JsonTokenType.StartObject) { r.Skip(); continue; }
                sawStorage = true;
                while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
                {
                    var key = r.GetString()!;
                    r.Read();
                    if (r.TokenType != JsonTokenType.StartObject) { r.Skip(); continue; }
                    while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
                    {
                        var p = r.GetString();
                        r.Read();
                        if (p == "value" && r.TokenType == JsonTokenType.Number && IsPlainInteger(body, (int)r.TokenStartIndex, out var len)
                            && long.TryParse(Encoding.ASCII.GetString(body, (int)r.TokenStartIndex, len), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n))
                            values.Add(new Value(key, n, (int)r.TokenStartIndex, len));
                        else r.Skip();
                    }
                }
            }
            if (!sawStorage) { error = "no storage object"; return false; }
            if (values.Select(v => v.Key).Distinct(StringComparer.Ordinal).Count() != values.Count) { error = "a storage key appears twice"; return false; }
            return true;
        }
        catch (JsonException e) { error = "the JSON body can't be read (" + e.Message + ")"; return false; }
    }

    private static bool IsPlainInteger(byte[] body, int start, out int len)
    {
        len = 0;
        var i = start;
        if (i < body.Length && body[i] == (byte)'-') i++;
        var digits = i;
        while (i < body.Length && body[i] >= (byte)'0' && body[i] <= (byte)'9') i++;
        if (i == digits) return false;
        if (i < body.Length && (body[i] == (byte)'.' || body[i] == (byte)'e' || body[i] == (byte)'E')) return false;
        len = i - start;
        return true;
    }

    /// <summary>New file bytes with the given values replaced (key → number). Null + error if a key is missing.</summary>
    public static byte[]? Patch(State s, IReadOnlyDictionary<string, long> changes, out string? error)
    {
        error = null;
        if (!s.Ok || s.File is null) { error = s.Error ?? "can't read the file"; return null; }
        var targets = new List<Value>();
        foreach (var (k, _) in changes)
        {
            var v = s.Values.FirstOrDefault(x => x.Key == k);
            if (v is null) { error = "the file has no " + k; return null; }
            targets.Add(v);
        }
        var body = s.File.Body;
        var sb = new List<byte>(body.Length + 16);
        var pos = 0;
        foreach (var v in targets.OrderBy(t => t.Start))
        {
            sb.AddRange(body.AsSpan(pos, v.Start - pos).ToArray());
            sb.AddRange(Encoding.ASCII.GetBytes(changes[v.Key].ToString(CultureInfo.InvariantCulture)));
            pos = v.Start + v.Length;
        }
        sb.AddRange(body.AsSpan(pos).ToArray());
        return Svd1File.Pack(s.File.Version, sb.ToArray(), s.File.Trailing);
    }

    /// <summary>Read-back check: parses, hash right, trailing bytes kept, the changed keys have the new values and
    /// every other storage value is unchanged. Null when fine.</summary>
    public static string? VerifyOnlyChanged(byte[] before, byte[] after, IReadOnlyDictionary<string, long> changes)
    {
        var a = Read(before);
        var b = Read(after);
        if (!b.Ok) return b.Error ?? "the written file can't be read";
        if (!a.Ok) return a.Error;
        if (!a.File!.Trailing.AsSpan().SequenceEqual(b.File!.Trailing)) return "trailing bytes changed";
        if (a.Values.Count != b.Values.Count) return "the number of settings changed";
        foreach (var av in a.Values)
        {
            var bv = b.Values.FirstOrDefault(x => x.Key == av.Key);
            if (bv is null) return "a setting disappeared";
            var expect = changes.TryGetValue(av.Key, out var n) ? n : av.Number;
            if (bv.Number != expect) return $"{av.Key} is {bv.Number}, expected {expect}";
        }
        // Outside the replaced digits the body must be byte-for-byte the same.
        var ai = 0; var bi = 0;
        foreach (var av in a.Values.OrderBy(v => v.Start))
        {
            var bv = b.Values.First(x => x.Key == av.Key);
            if (!a.File.Body.AsSpan(ai, av.Start - ai).SequenceEqual(b.File.Body.AsSpan(bi, bv.Start - bi))) return "other bytes in the file changed";
            ai = av.Start + av.Length; bi = bv.Start + bv.Length;
        }
        if (!a.File.Body.AsSpan(ai).SequenceEqual(b.File.Body.AsSpan(bi))) return "other bytes in the file changed";
        return null;
    }
}
