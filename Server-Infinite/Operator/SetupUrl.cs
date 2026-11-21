namespace ServerInfinite.Operator;

/// <summary>The one console line shown while web setup isn't finished.</summary>
public static class SetupUrl
{
    public static string Line(IEnumerable<string>? listenAddresses) => "Open " + Url(listenAddresses);

    /// <summary>http://localhost:PORT/setup from the first http listen address (https if that's all there is).</summary>
    public static string Url(IEnumerable<string>? listenAddresses)
    {
        var list = listenAddresses?.ToList() ?? new();
        var pick = list.FirstOrDefault(a => a.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) ?? list.FirstOrDefault();
        var port = 28080;
        var scheme = "http";
        if (pick is not null)
        {
            var normalized = pick.Replace("://*", "://localhost").Replace("://+", "://localhost").Replace("://0.0.0.0", "://localhost").Replace("://[::]", "://localhost");
            if (Uri.TryCreate(normalized, UriKind.Absolute, out var u)) { port = u.Port; scheme = u.Scheme; }
        }
        return $"{scheme}://localhost:{port}/setup";
    }
}
