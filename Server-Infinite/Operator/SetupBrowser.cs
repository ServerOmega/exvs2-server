using System.Diagnostics;

namespace ServerInfinite.Operator;

public enum SetupBrowserAction { None, WindowsShell, XdgOpen }

/// <summary>
/// [exvs2-lobbies 2026-11-18] While setup is incomplete, open the setup page in the server PC's default browser at
/// start. Windows: the URL through the shell. Linux: xdg-open, only with a desktop session (DISPLAY / WAYLAND_DISPLAY).
/// Otherwise (services, containers, SSH, macOS…) the console line is all. Off with WebSetup.OpenSetupInBrowser=false or
/// --no-browser. Never fails startup.
/// </summary>
public static class SetupBrowser
{
    public const string NoBrowserFlag = "--no-browser";

    /// <summary>Removes --no-browser so the rest go to the normal command-line configuration.</summary>
    public static (string[] Args, bool NoBrowser) StripFlag(string[]? args)
    {
        var list = args ?? Array.Empty<string>();
        var rest = list.Where(a => !string.Equals(a, NoBrowserFlag, StringComparison.OrdinalIgnoreCase)).ToArray();
        return (rest, rest.Length != list.Length);
    }

    public static SetupBrowserAction Decide(bool setupCompleted, bool openSetting, bool noBrowserFlag,
        bool isWindows, bool isLinux, bool userInteractive, string? display, string? waylandDisplay, string? xdgOpenPath)
    {
        if (setupCompleted || !openSetting || noBrowserFlag || !userInteractive) return SetupBrowserAction.None;
        if (isWindows) return SetupBrowserAction.WindowsShell;
        if (isLinux && (!string.IsNullOrWhiteSpace(display) || !string.IsNullOrWhiteSpace(waylandDisplay)) && xdgOpenPath is not null)
            return SetupBrowserAction.XdgOpen;
        return SetupBrowserAction.None;
    }

    /// <summary>Finds xdg-open on PATH.</summary>
    public static string? FindXdgOpen(string? pathEnv)
    {
        if (string.IsNullOrEmpty(pathEnv)) return null;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var f = Path.Combine(dir, "xdg-open");
                if (File.Exists(f)) return f;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    public static SetupBrowserAction DecideForThisMachine(bool setupCompleted, bool openSetting, bool noBrowserFlag) =>
        Decide(setupCompleted, openSetting, noBrowserFlag, OperatingSystem.IsWindows(), OperatingSystem.IsLinux(),
            Environment.UserInteractive, Environment.GetEnvironmentVariable("DISPLAY"),
            Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"),
            OperatingSystem.IsLinux() ? FindXdgOpen(Environment.GetEnvironmentVariable("PATH")) : null);

    /// <summary>Starts the browser without waiting. Returns null on success, or why it couldn't (never throws).</summary>
    public static string? TryOpen(string url, SetupBrowserAction action, string? xdgOpenPath)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
                return "not a web address";
            switch (action)
            {
                case SetupBrowserAction.WindowsShell:
                    using (Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true })) { }
                    return null;
                case SetupBrowserAction.XdgOpen:
                    if (xdgOpenPath is null) return "xdg-open not found";
                    var psi = new ProcessStartInfo(xdgOpenPath) { UseShellExecute = false };
                    psi.ArgumentList.Add(u.AbsoluteUri);
                    using (Process.Start(psi)) { }
                    return null;
                default:
                    return "no browser on this machine";
            }
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
}
