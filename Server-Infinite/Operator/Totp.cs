using System.Security.Cryptography;
using System.Text;

namespace ServerInfinite.Operator;

/// <summary>
/// [2026-12-17 2FA] Time-based one-time codes (RFC 6238, SHA-1, 6 digits, 30 s steps) for authenticator apps.
/// A code is accepted for the step before and after the current one (clock drift), and never twice.
/// </summary>
public static class Totp
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string NewSecret() => Base32(RandomNumberGenerator.GetBytes(20));

    public static string Uri(string secret, string username) =>
        $"otpauth://totp/EXVS2%20Server:{System.Uri.EscapeDataString(username)}?secret={secret}&issuer=EXVS2%20Server&digits=6&period=30";

    public static bool Verify(string secret, string? code, DateTime utcNow, long lastStep, out long usedStep)
    {
        usedStep = 0;
        var c = (code ?? "").Replace(" ", "");
        if (c.Length != 6 || !c.All(char.IsDigit) || string.IsNullOrEmpty(secret)) return false;
        byte[] key;
        try { key = FromBase32(secret); } catch (FormatException) { return false; }
        var step = (long)(utcNow - DateTime.UnixEpoch).TotalSeconds / 30;
        for (var d = -1; d <= 1; d++)
        {
            var s = step + d;
            if (s <= lastStep) continue;
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(key, s)), Encoding.ASCII.GetBytes(c)))
            {
                usedStep = s;
                return true;
            }
        }
        return false;
    }

    public static string Code(byte[] key, long step)
    {
        var msg = BitConverter.GetBytes(step);
        if (BitConverter.IsLittleEndian) Array.Reverse(msg);
        var h = HMACSHA1.HashData(key, msg);
        var o = h[^1] & 0x0F;
        var bin = ((h[o] & 0x7F) << 24) | (h[o + 1] << 16) | (h[o + 2] << 8) | h[o + 3];
        return (bin % 1_000_000).ToString("D6");
    }

    public static List<string> NewRecoveryCodes() =>
        Enumerable.Range(0, 8).Select(_ => Convert.ToHexString(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant()).Select(s => s[..5] + "-" + s[5..]).ToList();

    public static string RecoveryHash(string? code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((code ?? "").Trim().ToLowerInvariant().Replace(" ", ""))));

    public static string Base32(byte[] data)
    {
        var sb = new StringBuilder();
        int bits = 0, value = 0;
        foreach (var b in data)
        {
            value = (value << 8) | b; bits += 8;
            while (bits >= 5) { sb.Append(Alphabet[(value >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) sb.Append(Alphabet[(value << (5 - bits)) & 31]);
        return sb.ToString();
    }

    public static byte[] FromBase32(string s)
    {
        var bytes = new List<byte>();
        int bits = 0, value = 0;
        foreach (var ch in s.Trim().TrimEnd('=').ToUpperInvariant().Replace(" ", ""))
        {
            var i = Alphabet.IndexOf(ch);
            if (i < 0) throw new FormatException("bad base32");
            value = (value << 5) | i; bits += 5;
            if (bits >= 8) { bytes.Add((byte)((value >> (bits - 8)) & 255)); bits -= 8; }
        }
        return bytes.ToArray();
    }
}
