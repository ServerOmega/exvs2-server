using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using ServerInfinite.AutoUpdate;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-12-13 auto-update] The opt-in matchmaker updater, end to end against a fake network/systemd.</summary>
public sealed class AutoUpdateTests : IDisposable
{
    private const string Rid = "linux-x64";
    private const string Feed = "https://feed.test/releases";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autoupd-" + Guid.NewGuid().ToString("n")[..10]);
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa _otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private string Install => Path.Combine(_root, "exvs2-mm");
    private string State => Path.Combine(_root, "exvs2-mm-update");
    private string PubKey(ECDsa k) => Convert.ToBase64String(k.ExportSubjectPublicKeyInfo());

    public AutoUpdateTests()
    {
        Directory.CreateDirectory(Path.Combine(Install, "Configurations"));
        Directory.CreateDirectory(Path.Combine(Install, "wwwroot"));
        File.WriteAllText(Path.Combine(Install, "Server-Infinite"), "old-exe");
        File.WriteAllText(Path.Combine(Install, "Lib.dll"), "old-lib");
        File.WriteAllText(Path.Combine(Install, "OnlyOld.dll"), "old-only");
        File.WriteAllText(Path.Combine(Install, "wwwroot", "app.js"), "old-js");
        File.WriteAllText(Path.Combine(Install, "BUILD_COMMIT"), "aaaaaaa");
        File.WriteAllText(Path.Combine(Install, "Configurations", "server.json"), "{\"operator\":\"config\"}");
        File.WriteAllText(Path.Combine(Install, "appsettings.json"), "{\"operator\":\"appsettings\"}");
        File.WriteAllText(Path.Combine(Install, "ServerInfinite.db"), "operator-db");
        File.WriteAllText(Path.Combine(Install, "friends.json"), "operator-friends");
    }

    public void Dispose()
    {
        _key.Dispose(); _otherKey.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    // ------------------------------------------------------------------ helpers

    private static AutoUpdateConfigurations Cfg() => new()
    {
        Enabled = true, FeedUrl = Feed, CheckIntervalMinutes = 60, IdleSeconds = 15, MaxWaitMinutes = 1, HealthTimeoutSeconds = 30,
    };

    /// <summary>A release archive like make-server-release.ps1 builds (optionally with extra entries).</summary>
    private static byte[] Archive(string version, Action<TarWriter>? extra = null)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tw = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            void Dir(string n) => tw.WriteEntry(new PaxTarEntry(TarEntryType.Directory, n));
            void F(string n, string text, UnixFileMode mode = (UnixFileMode)0b110_100_100)
            {
                var e = new PaxTarEntry(TarEntryType.RegularFile, n) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)), Mode = mode };
                tw.WriteEntry(e);
            }
            Dir("exvs2-server-linux-x64/");
            F("exvs2-server-linux-x64/Server-Infinite", "new-exe", (UnixFileMode)0b111_101_101);
            F("exvs2-server-linux-x64/Lib.dll", "new-lib");
            F("exvs2-server-linux-x64/NewOnly.dll", "new-only");
            Dir("exvs2-server-linux-x64/wwwroot/");
            F("exvs2-server-linux-x64/wwwroot/app.js", "new-js");
            F("exvs2-server-linux-x64/BUILD_COMMIT", "bbbbbbb\n");
            F("exvs2-server-linux-x64/BUILD_VERSION", version + "\n");
            extra?.Invoke(tw);
        }
        return ms.ToArray();
    }

    private sealed record Rel(string Tag, bool Pre, byte[] Archive, string Sums, string Sig);

    private Rel Release(string version, ECDsa? signer = null, bool pre = false, Action<TarWriter>? extra = null, byte[]? tamper = null)
    {
        var a = Archive(version, extra);
        var sums = Convert.ToHexString(SHA256.HashData(a)).ToLowerInvariant() + "  exvs2-server-linux-x64.tar.gz\n";
        var sig = ReleaseSignature.Sign(Encoding.ASCII.GetBytes(sums), signer ?? _key);
        return new Rel("v" + version, pre, tamper ?? a, sums, sig);
    }

    private sealed class FakeHost : IUpdateHost
    {
        public DateTime Now = new(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
        public readonly Dictionary<string, byte[]> Files = new();
        public string FeedJson = "[]";
        public int FeedCalls, Downloads;
        public readonly List<string> Service = new();
        public readonly List<string> Logs = new();
        public bool Running = true;
        public Func<FakeHost, StatusSnapshot?> Status = _ => null;
        public Func<Task<int>>? Apply;
        public Func<Task<int>>? RollbackApply;

        public DateTime UtcNow => Now;
        public Task DelayAsync(TimeSpan d, CancellationToken ct) { Now += d; return Task.CompletedTask; }
        public Task<string> GetStringAsync(string url, CancellationToken ct) { FeedCalls++; return Task.FromResult(FeedJson); }
        public Task DownloadAsync(string url, string path, long max, CancellationToken ct)
        {
            Downloads++;
            if (!Files.TryGetValue(url, out var b)) throw new IOException("404 " + url);
            File.WriteAllBytes(path, b);
            return Task.CompletedTask;
        }
        public Task<StatusSnapshot?> GetStatusAsync(string url, CancellationToken ct) => Task.FromResult(Running ? Status(this) : null);
        public Task<bool> ServiceAsync(string verb, string service, CancellationToken ct)
        {
            Service.Add(verb);
            if (verb == "stop") Running = false;
            if (verb == "start") Running = true;
            return Task.FromResult(verb != "is-active" || Running);
        }
        public Task<int> RunApplyAsync(string runner, IReadOnlyList<string> args, CancellationToken ct)
        {
            if (args[1] == "rollback-apply")
            {
                Assert.EndsWith(Path.Combine("previous-next", "Server-Infinite"), runner);
                return RollbackApply!();
            }
            Assert.EndsWith(Path.Combine("previous", "Server-Infinite"), runner);
            Assert.Equal("apply", args[1]);
            return Apply!();
        }
        public void Log(string line) => Logs.Add(line);
        public string AllLogs => string.Join("\n", Logs);
    }

    private FakeHost Host(params Rel[] releases)
    {
        var h = new FakeHost();
        var json = new StringBuilder("[");
        for (int i = 0; i < releases.Length; i++)
        {
            var r = releases[i];
            var b = "https://dl.test/" + r.Tag + "/";
            h.Files[b + "exvs2-server-linux-x64.tar.gz"] = r.Archive;
            h.Files[b + "SHA256SUMS"] = Encoding.ASCII.GetBytes(r.Sums);
            h.Files[b + "SHA256SUMS.sig"] = Encoding.ASCII.GetBytes(r.Sig);
            if (i > 0) json.Append(',');
            json.Append($$"""{"tag_name":"{{r.Tag}}","draft":false,"prerelease":{{(r.Pre ? "true" : "false")}},"assets":[""");
            json.Append($$"""{"name":"exvs2-server-linux-x64.tar.gz","browser_download_url":"{{b}}exvs2-server-linux-x64.tar.gz","size":1},""");
            json.Append($$"""{"name":"SHA256SUMS","browser_download_url":"{{b}}SHA256SUMS","size":1},""");
            json.Append($$"""{"name":"SHA256SUMS.sig","browser_download_url":"{{b}}SHA256SUMS.sig","size":1}]}""");
        }
        h.FeedJson = json.Append(']').ToString();
        // what the running server reports: BUILD_VERSION of the install (none = the old 0.7.0 build), idle by default
        h.Status = x => new StatusSnapshot("exvs2-matchmaking", InstalledVersion() + "+abc1234", 0, 0, 0, 0);
        return h;
    }

    private string InstalledVersion()
    {
        var f = Path.Combine(Install, "BUILD_VERSION");
        return File.Exists(f) ? File.ReadAllText(f).Trim() : "0.7.0";
    }

    private AutoUpdater Updater(FakeHost h, AutoUpdateConfigurations? cfg = null, string current = "0.7.0", string[]? keys = null)
    {
        cfg ??= Cfg();
        keys ??= new[] { PubKey(_key) };
        var u = new AutoUpdater(cfg, Install, State, h, keys, ReleaseVersion.Parse(current), Rid);
        // the swap runs from previous/ in real life: the same code, the same (old) version
        h.Apply = () => new AutoUpdater(cfg, Install, State, h, keys, ReleaseVersion.Parse(current), Rid).ApplyAsync();
        h.RollbackApply = () => new AutoUpdater(cfg, Install, State, h, keys, ReleaseVersion.Parse(current), Rid) { StableFor = TimeSpan.Zero }.RollbackApplyAsync();
        return u;
    }

    private string Read(string rel) => File.ReadAllText(Path.Combine(Install, rel));

    private void AssertOperatorFilesUntouched()
    {
        Assert.Equal("{\"operator\":\"config\"}", Read("Configurations/server.json"));
        Assert.Equal("{\"operator\":\"appsettings\"}", Read("appsettings.json"));
        Assert.Equal("operator-db", Read("ServerInfinite.db"));
        Assert.Equal("operator-friends", Read("friends.json"));
    }

    private void AssertOldBuild()
    {
        Assert.Equal("old-exe", Read("Server-Infinite"));
        Assert.Equal("old-lib", Read("Lib.dll"));
        Assert.Equal("old-js", Read("wwwroot/app.js"));
        Assert.Equal("aaaaaaa", Read("BUILD_COMMIT"));
        Assert.False(File.Exists(Path.Combine(Install, "NewOnly.dll")));
        Assert.False(File.Exists(Path.Combine(Install, "BUILD_VERSION")));
    }

    // ------------------------------------------------------------------ tests

    [Fact]
    public void Defaults_AreOff_Stable_Hourly_GitHubFeed()
    {
        var c = new CardServerConfig().AutoUpdate;
        Assert.False(c.Enabled);
        Assert.Equal("stable", c.Channel);
        Assert.Equal(60, c.CheckIntervalMinutes);
        Assert.Equal("https://api.github.com/repos/ServerOmega/exvs2-server/releases", c.FeedUrl);
        Assert.Equal("exvs2-mm", c.ServiceName);
    }

    /// <summary>Server releases are signed with the Client release keys: key 1 and spare key 2 are built in (fingerprints =
    /// SHA-256 of the DER public key, first 16 hex).</summary>
    [Fact]
    public void BuiltInKeys_AreTheTwoClientReleaseKeys()
    {
        var fps = ReleaseSignature.TrustedKeys.Select(k => Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(k))).ToLowerInvariant()[..16]).ToArray();
        Assert.Equal(new[] { "07227c891873fc23", "66969506b39f2cca" }, fps);
        Assert.All(ReleaseSignature.TrustedKeys, k => Assert.True(ReleaseSignature.IsP256PublicKey(k)));
        // a signature by any other key (e.g. a test key) is not accepted by the built-in list
        var sums = Encoding.ASCII.GetBytes("abc  exvs2-server-linux-x64.tar.gz\n");
        Assert.False(ReleaseSignature.Verify(sums, ReleaseSignature.Sign(sums, _key)));
        Assert.False(ReleaseSignature.Verify(sums, ReleaseSignature.Sign(sums, _otherKey)));
    }

    [Fact]
    public void Config_IsReadFromServerJson()
    {
        File.WriteAllText(Path.Combine(Install, "Configurations", "server.json"),
            "{\"CardServerConfig\":{\"AutoUpdate\":{\"Enabled\":true,\"Channel\":\"prerelease\",\"CheckIntervalMinutes\":30,\"QuietHoursUtc\":\"10:00-13:00\"}}}");
        var c = AutoUpdateCli.LoadConfig(Install);
        Assert.True(c.Enabled);
        Assert.Equal("prerelease", c.Channel);
        Assert.Equal(30, c.CheckIntervalMinutes);
        Assert.Equal("10:00-13:00", c.QuietHoursUtc);
    }

    [Fact]
    public async Task Disabled_ContactsNothing()
    {
        var h = Host(Release("0.7.1"));
        var cfg = Cfg(); cfg.Enabled = false;
        Assert.Equal(0, await Updater(h, cfg).RunAsync(checkNow: true));
        Assert.Equal(0, h.FeedCalls);
        Assert.Empty(h.Service);
        Assert.False(Directory.Exists(State));
        AssertOldBuild();
    }

    [Fact]
    public async Task NoBuiltInKey_RefusesToRun()
    {
        var h = Host(Release("0.7.1"));
        Assert.Equal(AutoUpdater.ExitError, await Updater(h, keys: Array.Empty<string>()).RunAsync(true));
        Assert.Equal(0, h.FeedCalls);
        Assert.Contains("no server release signing key", h.AllLogs);
        AssertOldBuild();
    }

    [Fact]
    public async Task Signature_ByUntrustedKey_IsRejected_NothingInstalled()
    {
        var h = Host(Release("0.7.1", signer: _otherKey));
        var u = Updater(h);
        Assert.Equal(0, await u.RunAsync(true));
        Assert.Contains("REJECTED v0.7.1", h.AllLogs);
        Assert.Contains("not a valid signature", h.AllLogs);
        Assert.Null(u.LoadState().Pending);
        Assert.Empty(h.Service);
        Assert.False(Directory.Exists(Path.Combine(State, "staging")));
        AssertOldBuild();
        AssertOperatorFilesUntouched();
    }

    [Fact]
    public async Task Signature_Good_ButArchiveTampered_IsRejected()
    {
        var tampered = Archive("0.7.1", tw => tw.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "exvs2-server-linux-x64/evil.so")
            { DataStream = new MemoryStream(new byte[] { 1, 2, 3 }) }));
        var h = Host(Release("0.7.1", tamper: tampered));
        var u = Updater(h);
        await u.RunAsync(true);
        Assert.Contains("doesn't match its checksum", h.AllLogs);
        Assert.Null(u.LoadState().Pending);
        Assert.Empty(h.Service);
        AssertOldBuild();
    }

    [Fact]
    public void Signature_Verify_RejectsGarbageAndWrongPrefix()
    {
        var sums = Encoding.ASCII.GetBytes("x\n");
        var good = ReleaseSignature.Sign(sums, _key);
        Assert.True(ReleaseSignature.Verify(sums, good, new[] { PubKey(_key) }));
        Assert.False(ReleaseSignature.Verify(sums, good, new[] { PubKey(_otherKey) }));
        Assert.False(ReleaseSignature.Verify(Encoding.ASCII.GetBytes("y\n"), good, new[] { PubKey(_key) }));
        Assert.False(ReleaseSignature.Verify(sums, good.Replace("exvs2-sig-v1 ", "minisign "), new[] { PubKey(_key) }));
        Assert.False(ReleaseSignature.Verify(sums, "exvs2-sig-v1 AAAA", new[] { PubKey(_key) }));
        // a private key pasted into the key list is never accepted as a key
        Assert.Empty(ReleaseSignature.ParseKeys(Convert.ToBase64String(_key.ExportPkcs8PrivateKey())));
        Assert.Single(ReleaseSignature.ParseKeys("# comment\n" + PubKey(_key) + "\n" + PubKey(_key)));
    }

    [Theory]
    [InlineData("0.7.0", "0.7.0+abc1234", 0)]
    [InlineData("v0.7.1", "0.7.0", 1)]
    [InlineData("server-v0.8.0", "0.7.9", 1)]
    [InlineData("0.7.1-pre.2", "0.7.1-pre.10", -1)]
    [InlineData("0.7.1", "0.7.1-pre.9", 1)]
    [InlineData("0.6.9", "0.7.0", -1)]
    public void Versions_Compare(string a, string b, int sign) =>
        Assert.Equal(sign, Math.Sign(ReleaseVersion.Parse(a).CompareTo(ReleaseVersion.Parse(b))));

    [Fact]
    public async Task NeverDowngrades_NorReinstallsTheSameVersion()
    {
        var h = Host(Release("0.6.9"), Release("0.7.0"), Release("0.7.1-pre.1", pre: true));
        var u = Updater(h, current: "0.7.0");
        Assert.Equal(0, await u.RunAsync(true));
        Assert.Equal(1, h.FeedCalls);
        Assert.Equal(0, h.Downloads);
        Assert.Contains("up to date: running 0.7.0", h.AllLogs);
        Assert.Contains("never downgrades", h.AllLogs);
        Assert.Empty(h.Service);
        AssertOldBuild();

        // even a staged older build handed straight to apply is refused
        u.SaveState(new AutoUpdateState { Pending = new PendingUpdate { Version = "0.6.9", Staged = Path.Combine(State, "staging", "0.6.9", "build") } });
        Assert.Equal(AutoUpdater.ExitError, await u.ApplyAsync());
        Assert.Contains("never downgrades", h.Logs.Last());
        Assert.Empty(h.Service);
    }

    [Fact]
    public async Task Prerelease_OnlyOnThePrereleaseChannel()
    {
        var h = Host(Release("0.7.1-pre.1", pre: true));
        await Updater(h).RunAsync(true);
        Assert.Equal(0, h.Downloads);
        var cfg = Cfg(); cfg.Channel = "prerelease";
        var h2 = Host(Release("0.7.1-pre.1", pre: true));
        Assert.Equal(0, await Updater(h2, cfg).RunAsync(true));
        Assert.Equal("0.7.1-pre.1", InstalledVersion());
    }

    [Fact]
    public async Task WaitsWhileMatchesAreBusy_ThenInstallsWhenIdle()
    {
        var h = Host(Release("0.7.1"));
        bool busy = true;
        h.Status = x => busy
            ? new StatusSnapshot("exvs2-matchmaking", "0.7.0+abc1234", 4, 0, 4, 1)
            : new StatusSnapshot("exvs2-matchmaking", InstalledVersion() + "+bbbbbbb", 0, 0, 0, 0);
        var u = Updater(h);

        Assert.Equal(0, await u.RunAsync(true));
        Assert.Contains("waiting: server busy (in match 4, matches 1", h.AllLogs);
        Assert.Empty(h.Service);
        Assert.Equal("0.7.1", u.LoadState().Pending?.Version);
        AssertOldBuild();

        // searching players also count as busy (a restart would drop them)
        h.Status = x => new StatusSnapshot("exvs2-matchmaking", "0.7.0", 2, 2, 0, 0);
        h.Now += TimeSpan.FromMinutes(5);
        await u.RunAsync();
        Assert.Empty(h.Service);
        Assert.Equal(1, h.FeedCalls); // pending: no new feed check needed

        busy = false;
        h.Status = x => new StatusSnapshot("exvs2-matchmaking", InstalledVersion() + "+bbbbbbb", 0, 0, 0, 0);
        h.Now += TimeSpan.FromMinutes(5);
        Assert.Equal(0, await u.RunAsync());
        Assert.Equal(new[] { "stop", "start" }, h.Service.Where(s => s != "is-active"));
        Assert.Equal("new-exe", Read("Server-Infinite"));
        Assert.Equal("new-lib", Read("Lib.dll"));
        Assert.Equal("new-only", Read("NewOnly.dll"));
        Assert.Equal("new-js", Read("wwwroot/app.js"));
        Assert.Equal("0.7.1", InstalledVersion());
        Assert.Equal("old-only", Read("OnlyOld.dll")); // never deletes files it doesn't know
        AssertOperatorFilesUntouched();
        var st = u.LoadState();
        Assert.Null(st.Pending); Assert.Null(st.Swap);
        Assert.Contains(st.History, l => l.EndsWith("0.7.0 -> 0.7.1"));
        Assert.Equal("old-exe", File.ReadAllText(Path.Combine(State, "previous", "Server-Infinite")));
        Assert.False(File.Exists(Path.Combine(State, "previous", "ServerInfinite.db")));
        Assert.False(Directory.Exists(Path.Combine(State, "previous", "Configurations")));
        Assert.Contains("UPDATED 0.7.0 -> 0.7.1", h.AllLogs);
    }

    [Fact]
    public async Task QuietHours_HoldTheInstall()
    {
        var h = Host(Release("0.7.1"));
        var cfg = Cfg(); cfg.QuietHoursUtc = "11:00-13:00"; // fake clock starts at 10:00 UTC
        var u = Updater(h, cfg);
        await u.RunAsync(true);
        Assert.Contains("waiting for the quiet hours", h.AllLogs);
        Assert.Empty(h.Service);
        h.Now = h.Now.AddHours(1.5);
        await u.RunAsync();
        Assert.Equal("0.7.1", InstalledVersion());
        Assert.True(AutoUpdater.InQuietHours("22:00-02:00", new DateTime(2026, 1, 1, 1, 0, 0)));
        Assert.False(AutoUpdater.InQuietHours("22:00-02:00", new DateTime(2026, 1, 1, 3, 0, 0)));
        Assert.False(AutoUpdater.InQuietHours("nonsense", new DateTime(2026, 1, 1, 3, 0, 0)));
    }

    [Fact]
    public async Task FailedHealthCheck_Reverts_AndThatVersionIsSkippedLater()
    {
        var h = Host(Release("0.7.1"));
        // the new build never answers /status (crash on start); the old one does
        h.Status = x => InstalledVersion() == "0.7.1" ? null : new StatusSnapshot("exvs2-matchmaking", "0.7.0+aaaaaaa", 0, 0, 0, 0);
        var u = Updater(h);
        Assert.Equal(AutoUpdater.ExitReverted, await u.RunAsync(true));
        Assert.Contains("health check FAILED", h.AllLogs);
        Assert.Contains("REVERTED to 0.7.0", h.AllLogs);
        Assert.Equal(new[] { "stop", "start", "stop", "start" }, h.Service.Where(s => s != "is-active"));
        AssertOldBuild();
        Assert.Equal("old-only", Read("OnlyOld.dll"));
        AssertOperatorFilesUntouched();
        var st = u.LoadState();
        Assert.Contains("0.7.1", st.Failed);
        Assert.Null(st.Swap); Assert.Null(st.Pending);

        // next hourly check: 0.7.1 is not tried again
        h.Service.Clear();
        h.Now += TimeSpan.FromHours(2);
        Assert.Equal(0, await u.RunAsync());
        Assert.Equal(2, h.FeedCalls);
        Assert.Contains("failed its health check here before", h.Logs.Last());
        Assert.Empty(h.Service);
    }

    [Fact]
    public async Task WrongVersionAfterRestart_AlsoReverts()
    {
        var h = Host(Release("0.7.1"));
        h.Status = x => new StatusSnapshot("exvs2-matchmaking", "0.7.0+aaaaaaa", 0, 0, 0, 0); // still reports the old version
        Assert.Equal(AutoUpdater.ExitReverted, await Updater(h).RunAsync(true));
        AssertOldBuild();
    }

    [Fact]
    public async Task CustomStatusVersionText_StillPassesWhenTheServiceAnswers()
    {
        var h = Host(Release("0.7.1"));
        h.Status = x => new StatusSnapshot("exvs2-matchmaking", "LA main", 0, 0, 0, 0);
        Assert.Equal(0, await Updater(h).RunAsync(true));
        Assert.Equal("0.7.1", InstalledVersion());
    }

    [Fact]
    public async Task InterruptedSwap_IsUndoneOnTheNextRun()
    {
        var h = Host(Release("0.7.1"));
        var u = Updater(h);
        Assert.True(u.PreparePrevious());
        // simulate power loss half way: one file swapped, one new file created
        File.WriteAllText(Path.Combine(Install, "Lib.dll"), "new-lib");
        File.WriteAllText(Path.Combine(Install, "NewOnly.dll"), "new-only");
        u.SaveState(new AutoUpdateState { Swap = new SwapJournal { Version = "0.7.1", From = "0.7.0",
            Written = new() { "Lib.dll", "NewOnly.dll", "Server-Infinite" }, Created = new() { "NewOnly.dll" } } });
        Assert.Equal(AutoUpdater.ExitReverted, await u.RunAsync());
        AssertOldBuild();
        Assert.Contains("0.7.1", u.LoadState().Failed);
    }

    [Fact]
    public async Task PackageCarryingConfigOrData_NeverOverwritesThem()
    {
        var h = Host(Release("0.7.1", extra: tw =>
        {
            tw.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "exvs2-server-linux-x64/Configurations/"));
            tw.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "exvs2-server-linux-x64/Configurations/server.json") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes("{}")) });
            tw.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "exvs2-server-linux-x64/appsettings.json") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes("{}")) });
            tw.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "exvs2-server-linux-x64/ServerInfinite.db") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes("x")) });
        }));
        await Updater(h).RunAsync(true);
        Assert.Equal("0.7.1", InstalledVersion());
        AssertOperatorFilesUntouched();
        Assert.Contains("not unpacked", h.AllLogs);
    }

    [Theory]
    [InlineData("exvs2-server-linux-x64/../../etc/passwd")]
    [InlineData("/etc/passwd")]
    [InlineData("other-top/Server-Infinite")]
    public void Extract_RefusesUnsafePaths(string name)
    {
        var p = Path.Combine(_root, "bad.tar.gz");
        using (var fs = File.Create(p))
        using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
        using (var tw = new TarWriter(gz, TarEntryFormat.Pax))
            tw.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(new byte[] { 1 }) });
        Assert.NotNull(ReleasePackage.Extract(p, "exvs2-server-linux-x64", Path.Combine(_root, "x"), new List<string>()));
    }

    [Fact]
    public void Extract_RefusesLinks()
    {
        var p = Path.Combine(_root, "link.tar.gz");
        using (var fs = File.Create(p))
        using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
        using (var tw = new TarWriter(gz, TarEntryFormat.Pax))
        {
            tw.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "exvs2-server-linux-x64/"));
            tw.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "exvs2-server-linux-x64/Server-Infinite") { LinkName = "/bin/sh" });
        }
        Assert.Contains("link", ReleasePackage.Extract(p, "exvs2-server-linux-x64", Path.Combine(_root, "y"), new List<string>()));
    }

    [Fact]
    public async Task BuildVersionMustMatchTheTag()
    {
        var a = Archive("0.9.9"); // labeled v0.7.1 but built as 0.9.9
        var sums = Convert.ToHexString(SHA256.HashData(a)).ToLowerInvariant() + "  exvs2-server-linux-x64.tar.gz\n";
        var h = Host(new Rel("v0.7.1", false, a, sums, ReleaseSignature.Sign(Encoding.ASCII.GetBytes(sums), _key)));
        await Updater(h).RunAsync(true);
        Assert.Contains("doesn't match its tag", h.AllLogs);
        AssertOldBuild();
    }

    [Fact]
    public void ProtectedNames_CoverDeployShKeepList()
    {
        foreach (var n in new[] { "Configurations/server.json", "appsettings.json", "ServerInfinite.db-wal", "mms_nodeids.json", "tag_invites.json.bak-1",
                     "tag_keys.json", "friends.json", "friends_outbox.json", "leaderboard_confirmed.json", "leaderboard_salt.txt", "tag_server_id.txt",
                     "master_server.key", "custom_rooms.json", "lm_pair_secret.txt", "redecide-x.json", "Data/federation/identity.key", "Logs/a.txt" })
            Assert.True(ReleasePackage.IsProtected(n), n);
        foreach (var n in new[] { "Server-Infinite", "Server-Infinite.dll", "wwwroot/index.html", "BUILD_COMMIT", "BUILD_VERSION", "libe_sqlite3mc.so", "createdump" })
            Assert.False(ReleasePackage.IsProtected(n), n);
    }

    // ------------------------------------------------------------------ web-UI rollback

    private void WriteBuild(string dir, string version)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Server-Infinite"), "exe-" + version);
        File.WriteAllText(Path.Combine(dir, "BUILD_VERSION"), version + "\n");
    }

    [Fact]
    public async Task Rollback_RunsFromACopy_RestartsAndSwapsTheKeptBuilds()
    {
        WriteBuild(Install, "0.7.1");
        WriteBuild(Path.Combine(State, "previous"), "0.7.0");
        var h = Host();
        var (ok, msg) = await Updater(h, current: "0.7.1").RollbackToPreviousAsync();
        Assert.True(ok, msg + "\n" + h.AllLogs);
        Assert.Equal("0.7.0", InstalledVersion());
        Assert.Equal("exe-0.7.0", Read("Server-Infinite"));
        Assert.Equal("0.7.1", File.ReadAllText(Path.Combine(State, "previous", "BUILD_VERSION")).Trim());
        Assert.False(Directory.Exists(Path.Combine(State, "previous-next")));
        Assert.Equal(new[] { "stop", "start" }, h.Service.Where(v => v != "is-active"));
        Assert.True(h.Running);
        Assert.Empty(Directory.GetFiles(Install, "*.tmp", SearchOption.AllDirectories));
        AssertOperatorFilesUntouched();
    }

    /// <summary>
    /// Review P1 #8: the web-request helper is the install's own Server-Infinite, so copying over it fails (Linux: ETXTBSY
    /// "Text file busy"; simulated by keeping the file open). That used to throw out of the rollback's own recovery and
    /// leave exvs2-mm stopped. Now the swap runs from a copy, and when a file can't be replaced the current build is kept
    /// and the service is always started again.
    /// </summary>
    [Fact]
    public async Task ReviewInfra_Rollback_CopyFailureLeavesServiceStopped()
    {
        WriteBuild(Install, "0.7.1");
        WriteBuild(Path.Combine(State, "previous"), "0.7.0");
        var h = Host();
        var u = Updater(h, current: "0.7.1");

        using (new FileStream(Path.Combine(Install, "Server-Infinite"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Exception? thrown = null;
            (bool Ok, string Message) res = default;
            try { res = await u.RollbackToPreviousAsync(); } catch (Exception e) { thrown = e; }
            Assert.True(thrown is null && h.Service.LastOrDefault(v => v != "is-active") == "start",
                $"service verbs: [{string.Join(", ", h.Service)}], exception: {thrown?.GetType().Name}: {thrown?.Message}");
            Assert.False(res.Ok);
            Assert.True(h.Running);
        }
        Assert.Equal("0.7.1", InstalledVersion());
        Assert.Equal("exe-0.7.1", Read("Server-Infinite"));
        Assert.Equal("0.7.0", File.ReadAllText(Path.Combine(State, "previous", "BUILD_VERSION")).Trim());
        Assert.Empty(Directory.GetFiles(Install, "*.tmp", SearchOption.AllDirectories));
        AssertOperatorFilesUntouched();
    }

    [Fact]
    public async Task Rollback_SwapProcessThatDiesWithTheServiceStopped_StillStartsIt()
    {
        WriteBuild(Install, "0.7.1");
        WriteBuild(Path.Combine(State, "previous"), "0.7.0");
        var h = Host();
        var u = Updater(h, current: "0.7.1");
        h.RollbackApply = async () => { await h.ServiceAsync("stop", "exvs2-mm", default); throw new IOException("killed"); };
        await Assert.ThrowsAsync<IOException>(() => u.RollbackToPreviousAsync());
        Assert.Equal("start", h.Service.Last());
        Assert.True(h.Running);
    }}
