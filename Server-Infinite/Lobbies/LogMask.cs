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

    // ---- fix2 2026-11-15: card secrets inside WebUI / API request paths and query strings ----

    // /ui/<controller>/<action>/{accessCode}/{chipId} (getTeams, getBasicDisplayProfile, get-recent-battle-histories, …)
    private static readonly Regex UiPair = new(
        @"(?i)(/ui/[A-Za-z\-/]+?/(?:get|get\-recent\-battle\-histories|getAllFavouriteMs|getBasicDisplayProfile|getCpuTriadPartner|getCustomMessageGroupSetting|getDefaultSticker|getGamepadConfig|getMobileSuitStickers|getNaviProfile|getPlayerLevelProfile|getTeams|getTriadCourseOverallResult|getUsedMobileSuitData)/)([^/?#\s]+)/([^/?#\s]+)(?=$|[/?#\s""'])", RegexOptions.Compiled);
    // /ui/card/getBy/{accessCode}
    private static readonly Regex UiGetBy = new(@"(?i)(/ui/card/getBy/)([^/?#\s]+)", RegexOptions.Compiled);
    // /ui/team/checkPlayerExistence/{partnerId}/{partnerToken} and /upload/uploadImage/{cardId}/{accessToken}
    private static readonly Regex IdThenToken = new(
        @"(?i)(/(?:checkPlayerExistence|uploadImage)/[^/?#\s]+/)([^/?#\s]+)", RegexOptions.Compiled);
    // ?accessCode=…&chipId=…&token=…
    private static readonly Regex QuerySecret = new(
        @"(?i)([?&;](?:access_?code|chip_?id|session_?id|boot_?token|access_?token|partner_?token|upload_?token|token)=)([^&#\s""']+)",
        RegexOptions.Compiled);
    // 2026-11-15 Teams tab: WebUI page routes carry the chip id (/Cards/Teams/{chipId}, /Cards/Friends/{chipId}, …)
    private static readonly Regex CardsPage = new(
        @"(?i)(/Cards/(?:Teams|Friends|Customize|ViewDetail|SingularCardMenu)/)([^/?#\s""']+)", RegexOptions.Compiled);
    // fallback: any URL path segment that looks like a chip id (16+ hex) or an access code (16+ digits)
    private static readonly Regex LongHexSegment = new(@"(?<=/)([0-9A-Fa-f]{16,})(?=$|[/?#\s""'])", RegexOptions.Compiled);

    private static string M(string v) => v.StartsWith("<masked:") ? v : $"<masked:{v.Length}>";

    /// <summary>Mask access codes, chip ids and tokens in URL paths / query strings (request logs, HttpClient logs).</summary>
    public static string MaskUrlSecrets(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('/') < 0 && text.IndexOf('=') < 0) return text ?? "";
        var s = UiGetBy.Replace(text, m => m.Groups[1].Value + M(m.Groups[2].Value));
        s = UiPair.Replace(s, m => m.Groups[1].Value + M(m.Groups[2].Value) + "/" + M(m.Groups[3].Value));
        s = IdThenToken.Replace(s, m => m.Groups[1].Value + M(m.Groups[2].Value));
        s = QuerySecret.Replace(s, m => m.Groups[1].Value + M(m.Groups[2].Value));
        s = CardsPage.Replace(s, m => m.Groups[1].Value + M(m.Groups[2].Value));
        return LongHexSegment.Replace(s, m => M(m.Groups[1].Value));
    }
}
