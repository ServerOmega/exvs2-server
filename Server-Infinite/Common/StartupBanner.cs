namespace ServerInfinite.Common;

/// <summary>The one line the server prints when it starts: its name and version. Credits for the projects this server
/// grew from are kept in CREDITS.md, not on the console.</summary>
public static class StartupBanner
{
    public const string Name = "EXVS2 Server";

    public static string Line() => Line(ServerInfinite.Matchmaking.BuildInfo.Version);

    public static string Line(string version) => $"{Name} {version}";
}
