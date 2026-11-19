namespace WebUIInfinite.Shared.Setup;

/// <summary>
/// [exvs2-lobbies 2026-11-18] While web setup isn't finished (or skipped), someone allowed to change settings (this PC,
/// or signed in as operator) who opens a web UI page is sent to /setup. Used by the server (first page load) and the
/// web app (navigation inside the app). Only the web UI's own pages count: never the cabs' card server routes, /match,
/// /status, /tag, the /ui JSON APIs, Blazor framework files or other static files.
/// </summary>
public static class SetupRedirectRules
{
    public const string SetupPath = "/setup";

    /// <summary>The web UI's pages (Client/Pages @page routes). /setup itself is not here.</summary>
    private static readonly string[] Pages =
    {
        "/", "/index", "/Cards", "/GlobalLeaderboards", "/ServerBrowser", "/ServerMobileSuitUsages",
        "/ServerPlayerLevelRanks", "/SingularCardLogin", "/settings",
    };

    private static readonly string[] PagePrefixes = { "/Cards/" };

    public static bool IsWebUiPage(string? path)
    {
        var p = string.IsNullOrEmpty(path) ? "/" : path;
        var cut = p.IndexOfAny(new[] { '?', '#' });
        if (cut >= 0) p = p[..cut];
        if (!p.StartsWith('/')) p = "/" + p;
        if (p.Length > 1) p = p.TrimEnd('/');
        if (p.Length == 0) p = "/";
        // Static files and framework files have an extension in the last segment.
        var last = p[(p.LastIndexOf('/') + 1)..];
        if (last.Contains('.')) return false;
        foreach (var page in Pages)
            if (string.Equals(p, page, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var prefix in PagePrefixes)
            if (p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>A browser asking for a page: GET/HEAD that accepts HTML. Cabs, scripts and fetch() calls don't.</summary>
    public static bool IsPageRequest(string? method, string? accept) =>
        (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
        && accept is not null && accept.Contains("text/html", StringComparison.OrdinalIgnoreCase);

    public static bool ShouldRedirect(string? path, bool canChangeSettings, bool setupCompleted) =>
        !setupCompleted && canChangeSettings && IsWebUiPage(path);
}
