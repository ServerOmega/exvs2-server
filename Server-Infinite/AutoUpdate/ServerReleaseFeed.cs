using System.Runtime.InteropServices;
using System.Text.Json;

namespace ServerInfinite.AutoUpdate;

public sealed record ServerReleaseAsset(string Name, string Url, long Size);
public sealed record ServerRelease(ReleaseVersion Version, string Tag, bool Prerelease, DateTimeOffset? Published,
    IReadOnlyList<ServerReleaseAsset> Assets, string? Page);

/// <summary>
/// [2026-12-13 auto-update] The GitHub Releases feed of the server repository (GET /repos/{owner}/{repo}/releases), read
/// the same way the EXVS2 Client reads its own: drafts and tags that aren't versions are ignored, and a release is only
/// usable when it carries the archive for this system plus SHA256SUMS and SHA256SUMS.sig.
/// </summary>
public static class ServerReleaseFeed
{
    public static IReadOnlyList<ServerRelease> Parse(string json)
    {
        var list = new List<ServerRelease>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.Object) continue;
            if (r.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) continue;
            var tag = r.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (!ReleaseVersion.TryParse(tag, out var v)) continue;
            var pre = r.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True;
            var assets = new List<ServerReleaseAsset>();
            if (r.TryGetProperty("assets", out var a) && a.ValueKind == JsonValueKind.Array)
                foreach (var x in a.EnumerateArray())
                {
                    var name = x.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                    var url = x.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                    if (name is null || url is null) continue;
                    assets.Add(new ServerReleaseAsset(name, url, x.TryGetProperty("size", out var s) && s.TryGetInt64(out var sz) ? sz : 0));
                }
            DateTimeOffset? pub = r.TryGetProperty("published_at", out var pa) && pa.ValueKind == JsonValueKind.String
                                  && DateTimeOffset.TryParse(pa.GetString(), out var dt) ? dt : null;
            list.Add(new ServerRelease(v, tag!, pre || v.IsPrerelease, pub, assets,
                r.TryGetProperty("html_url", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null));
        }
        return list;
    }

    /// <summary>"stable" takes normal releases only; "prerelease" (or "beta") also takes pre-releases.</summary>
    public static bool ChannelAllows(string? channel, bool prerelease)
    {
        var c = (channel ?? "").Trim().ToLowerInvariant();
        return !prerelease || c is "prerelease" or "pre-release" or "beta";
    }

    /// <summary>
    /// The newest release this channel may install that is strictly newer than <paramref name="current"/> (never the
    /// same version, never older: no downgrades) and isn't in <paramref name="skip"/> (versions that failed their health
    /// check here), or null.
    /// </summary>
    public static ServerRelease? Pick(IEnumerable<ServerRelease> releases, string? channel, ReleaseVersion current, string rid,
        IEnumerable<string>? skip = null)
    {
        var skipSet = new HashSet<string>(skip ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        return releases.Where(r => ChannelAllows(channel, r.Prerelease))
            .Where(r => r.Version > current)
            .Where(r => !skipSet.Contains(r.Version.ToString()))
            .Where(r => AssetFor(r, rid) is not null && r.Assets.Any(a => a.Name == ReleaseSignature.SumsName)
                        && r.Assets.Any(a => a.Name == ReleaseSignature.SigName))
            .OrderByDescending(r => r.Version)
            .FirstOrDefault();
    }

    public static string ArchiveName(string rid) => $"exvs2-server-{rid}.tar.gz";
    public static string TopFolder(string rid) => $"exvs2-server-{rid}";
    public static ServerReleaseAsset? AssetFor(ServerRelease r, string rid) => r.Assets.FirstOrDefault(a => a.Name == ArchiveName(rid));

    /// <summary>linux-x64 or linux-arm64 for this process; null elsewhere (auto-update is for Linux servers).</summary>
    public static string? CurrentRid()
    {
        if (!OperatingSystem.IsLinux()) return null;
        return RuntimeInformation.ProcessArchitecture switch { Architecture.X64 => "linux-x64", Architecture.Arm64 => "linux-arm64", _ => null };
    }

    /// <summary>https only, except http to 127.0.0.1 / localhost (tests, a local mirror).</summary>
    public static bool IsAllowedUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u)
        && (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback));
}
