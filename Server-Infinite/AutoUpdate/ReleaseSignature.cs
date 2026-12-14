using System.Security.Cryptography;
using System.Text;

namespace ServerInfinite.AutoUpdate;

/// <summary>
/// [2026-12-13 auto-update] Server release signatures, the same scheme as the EXVS2 Client's update feed
/// (exvs2-client UpdateSignature): ECDSA P-256 / SHA-256 over the exact bytes of SHA256SUMS; SHA256SUMS.sig is one line,
/// "exvs2-sig-v1 " + base64(IEEE P1363 r||s, 64 bytes). Only public keys compiled into this build are trusted (from
/// config/release/server-release-public-keys.txt or -p:ServerReleasePublicKeys=KEY1,KEY2 at build time); a feed can't
/// bring its own key. With no key built in, the updater refuses to install anything.
/// The private key never touches this repository, a build box or a VPS: releases are signed by hand on the owner's PC
/// (tools/release/sign-server-release.ps1, docs/AUTO-UPDATE.md).
/// </summary>
public static class ReleaseSignature
{
    public const string Prefix = "exvs2-sig-v1 ";
    public const string SumsName = "SHA256SUMS", SigName = "SHA256SUMS.sig";

    /// <summary>The server release public keys built into this program (SubjectPublicKeyInfo, base64, P-256).</summary>
    public static readonly string[] TrustedKeys = ParseKeys(BuildMetadata("Exvs2.ServerReleasePublicKeys"));

    public const string NoKeyMessage =
        "This build has no server release signing key built in, so it can't verify updates. Auto-update stays off; update by hand.";

    internal static string BuildMetadata(string key) =>
        typeof(ReleaseSignature).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .OfType<System.Reflection.AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value ?? "";

    /// <summary>Lines (or ; , separated parts) of public keys: comments (#) and blanks skipped, only valid P-256 public
    /// keys kept, no duplicates. A private key is never accepted.</summary>
    public static string[] ParseKeys(string? raw)
    {
        var list = new List<string>();
        foreach (var part in (raw ?? "").Split(new[] { ';', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith('#') || list.Contains(part, StringComparer.Ordinal)) continue;
            if (IsP256PublicKey(part)) list.Add(part);
        }
        return list.ToArray();
    }

    public static bool IsP256PublicKey(string spki)
    {
        try
        {
            var der = Convert.FromBase64String(spki);
            using var k = ECDsa.Create();
            k.ImportSubjectPublicKeyInfo(der, out var read);
            return read == der.Length && k.KeySize == 256;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return false; }
    }

    /// <summary>True when <paramref name="sigText"/> is a valid signature of <paramref name="sums"/> by one of
    /// <paramref name="keys"/> (default: <see cref="TrustedKeys"/>).</summary>
    public static bool Verify(byte[] sums, string sigText, IEnumerable<string>? keys = null)
    {
        var line = (sigText ?? "").Trim();
        if (!line.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        byte[] sig;
        try { sig = Convert.FromBase64String(line[Prefix.Length..].Trim()); } catch (FormatException) { return false; }
        if (sig.Length != 64) return false;
        foreach (var spki in keys ?? TrustedKeys)
        {
            try
            {
                using var k = ECDsa.Create();
                k.ImportSubjectPublicKeyInfo(Convert.FromBase64String(spki), out _);
                if (k.VerifyData(sums, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) return true;
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { }
        }
        return false;
    }

    /// <summary>Signs like tools/release/sign-server-release.ps1 does. Used by the tests with a throwaway key.</summary>
    public static string Sign(byte[] sums, ECDsa key) =>
        Prefix + Convert.ToBase64String(key.SignData(sums, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) + "\n";

    /// <summary>"sha256  name" lines (sha256sum format, optional '*' binary marker). Names must be plain file names.</summary>
    public static Dictionary<string, string> ParseSums(byte[] sums)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in Encoding.UTF8.GetString(sums).Split('\n'))
        {
            var l = raw.TrimEnd('\r').Trim();
            if (l.Length == 0) continue;
            var sp = l.IndexOf(' ');
            if (sp != 64) continue;
            var hash = l[..64].ToLowerInvariant();
            var name = l[sp..].Trim().TrimStart('*');
            if (!hash.All(Uri.IsHexDigit) || name.Length == 0 || name.Contains('/') || name.Contains('\\') || name.Contains("..")) continue;
            d[name] = hash;
        }
        return d;
    }

    public static string Sha256Hex(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant();
    }
}
