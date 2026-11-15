using System.Text.RegularExpressions;

namespace ServerInfinite.Lobbies;

/// <summary>
/// exvs2-lobbies: masks card secrets in upstream's full request dump ("Request is (Stringified) ..."), which otherwise
/// logs AccessCode / ChipId / SessionId / Token values in clear text. CardServerConfig.MaskCardSecretsInLog (default
/// true, logging only). Values become "&lt;masked:N&gt;" (N = length), so a log can be shared without card data.
/// </summary>
public static class LogMask
{
    private static readonly Regex Field = new(
        @"(?m)^(\s*(?:AccessCode|ChipId|SessionId|Token|BootToken|UploadToken|access_code|chip_id|session_id|boot_token)\s*:[ \t]*)(\S[^\r\n]*)$",
        RegexOptions.Compiled);

    private static readonly Regex Inline = new(
        @"(?i)\b(access_?code|chip_?id|session_?id|boot_?token)(\s*[=:]\s*)([0-9A-Za-z_\-]{4,})", RegexOptions.Compiled);

    public static string Mask(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var s = Field.Replace(text, m => m.Groups[1].Value + Masked(m.Groups[2].Value.TrimEnd()));
        return Inline.Replace(s, m => m.Groups[1].Value + m.Groups[2].Value + Masked(m.Groups[3].Value));
    }

    private static string Masked(string v) => v.StartsWith("<masked:") || v == "(null)" ? v : $"<masked:{v.Length}>";

    // ---- security hardening 2026-11-15: network addresses and partner codes ----

    private static readonly Regex Ipv4 = new(@"(?<![\d.])(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})(?![\d])", RegexOptions.Compiled);

    // /tag/invites/ABCD2345 (request paths) and tag=ABCD2345,EFGH6789 (matchmaker lines)
    private static readonly Regex TagPath = new(@"(?i)(/tag/invites/)([0-9A-Z]{8})(?![0-9A-Z])", RegexOptions.Compiled);
    private static readonly Regex TagList = new(@"(?i)(\btag=)([0-9A-Z]{8}(?:,[0-9A-Z]{8})*)", RegexOptions.Compiled);

    /// <summary>"ABCD2345" -> "AB******". Enough to tell two codes apart in a log, not enough to join one.</summary>
    public static string MaskCode(string? code)
    {
        var c = (code ?? "").Trim();
        if (c.Length == 0) return "";
        return c.Length <= 2 ? new string('*', c.Length) : c[..2] + new string('*', c.Length - 2);
    }

    /// <summary>Mask public IPv4 addresses (a.b.x.x) and partner codes in free text. Private / loopback IPs are kept.</summary>
    public static string MaskNetwork(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var s = Ipv4.Replace(text, m =>
        {
            for (var i = 1; i <= 4; i++)
                if (!int.TryParse(m.Groups[i].Value, out var o) || o > 255) return m.Value;
            return NetworkAccess.MaskIp(m.Value);
        });
        s = TagPath.Replace(s, m => m.Groups[1].Value + MaskCode(m.Groups[2].Value));
        return TagList.Replace(s, m => m.Groups[1].Value + string.Join(",", m.Groups[2].Value.Split(',').Select(MaskCode)));
    }
}
