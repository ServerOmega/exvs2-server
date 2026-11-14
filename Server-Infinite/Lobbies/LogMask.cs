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
}
