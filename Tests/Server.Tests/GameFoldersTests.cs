using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ServerInfinite.Controllers.UI;
using ServerInfinite.GameFolders;
using ServerInfinite.LmRelay;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;
using WebUIInfinite.Shared.Validation;
using Xunit;

namespace Server.Tests;

/// <summary>exvs2-lobbies 2026-11-19: operator "Game folders" (config.ini / lmnfig.ini / 29\testmode_pcb.json edits).
/// Fixtures follow the real files' layout (CRLF ini without BOM, svd1-wrapped JSON) with made-up values only.</summary>
public static class GameFixtures
{
    public const string FakeSerial = "X0AA-FAKE-0000";
    public const string FakeToken = "BootToken-FAKE-1234";

    public static readonly string ConfigIni = string.Join("\r\n", new[]
    {
        "[config]",
        "mode=client",
        "serial=" + FakeSerial,
        "Server=127.0.0.1:28080",
        "Windowed=True",
        "Region=1",
        "DisableSocketHook=False",
        "BorderlessWindow=False",
        "OpeningScreenSkip=None",
        "# IpAddress=192.168.1.20",
        "CardReaderComPort=COM1",
        "UseRealCardReader=False",
        "EnableQuickSkinChange=True",
        "BootToken=" + FakeToken,
        "IpAddress=192.168.1.20",
        "",
        "[keyboard]",
        "Test=F1",
        "Service=F2",
        "",
        "[controller]",
        "; buttons use XInput names",
        "A=Button1",
        "",
        "[display]",
        "Resolution=1080p",
        "FramerateLimit=True",
        "",
        "[controller-1]",
        "A=Button1",
        "",
        "[xinput]",
        "Enabled=True",
        "",
    });

    public static readonly string LmnfigIni = string.Join("\r\n", new[]
    {
        "[config]",
        "BorderlessWindow=False",
        "Windowed=True",
        "DisableSocketHook=True",
        "OpeningScreenSkip=None",
        "Server=127.0.0.1:28080",
        "BootToken=" + FakeToken,
        "Mode=lm",
        "IpAddress=192.168.1.21",
        "",
        "[display]",
        "Resolution=720p",
        "",
        "[keyboard]",
        "Test=F1",
        "",
        "[controller]",
        "A=Button1",
        "",
    });

    public static readonly string[] BattleKeys =
    {
        ".TestModeParam.gameServerPcb.settingFile.[0].group.[0].battleMode",
        ".TestModeParam.gameServerPcb.settingFile.[1].group.[0].battleMode",
        ".TestModeParam.gameServerPcb.settingFile.[3].group.[0].battleMode",
        ".TestModeParam.gameServerPcb.settingFile.[3].group.[1].battleMode",
    };

    public static readonly byte[] Trailing = Enumerable.Range(0, 30).Select(i => (byte)(i * 7 + 1)).ToArray();

    public static byte[] Pcb(int networkId = 2, long battle = 1)
    {
        var sb = new StringBuilder();
        sb.Append("{\n  \"format_version\": 1,\n  \"storage\": {\n");
        sb.Append("    \".TestModeParam.game.networkId\": {\n      \"value\": ").Append(networkId).Append(",\n      \"type\": 1\n    },\n");
        sb.Append("    \".TestModeParam.game.soundCabinetType\": {\n      \"value\": 0,\n      \"type\": 1\n    },\n");
        sb.Append("    \".TestModeParam.version\": {\n      \"value\": \"1.10\",\n      \"type\": 2\n    },\n");
        sb.Append("    \".TestModeParam.clockSetting.timeOffset\": {\n      \"value\": 12.5,\n      \"type\": 3\n    },\n");
        for (var i = 0; i < BattleKeys.Length; i++)
            sb.Append("    \"").Append(BattleKeys[i]).Append("\": {\n      \"value\": ").Append(i == 0 ? 0 : battle).Append(",\n      \"type\": 1\n    }")
              .Append(i == BattleKeys.Length - 1 ? "\n" : ",\n");
        sb.Append("  }\n}\n");
        return Svd1File.Pack(1, Encoding.UTF8.GetBytes(sb.ToString()), Trailing);
    }

    /// <summary>A cab folder like EXVS2IB_V29 with a dummy exe (never written by the code under test).</summary>
    public static string MakeCab(string parent, string name, bool lm = true, bool pcb = true)
    {
        var d = Path.Combine(parent, name);
        Directory.CreateDirectory(Path.Combine(d, "29"));
        File.WriteAllBytes(Path.Combine(d, "vsac29_Release.exe"), new byte[] { (byte)'M', (byte)'Z', 0, 1 });
        File.WriteAllBytes(Path.Combine(d, "card.ini"), Encoding.ASCII.GetBytes("[card]\r\naccesscode=00000000000000000000\r\n"));
        File.WriteAllBytes(Path.Combine(d, "config.ini"), Encoding.UTF8.GetBytes(ConfigIni));
        if (lm) File.WriteAllBytes(Path.Combine(d, "lmnfig.ini"), Encoding.UTF8.GetBytes(LmnfigIni));
        if (pcb) File.WriteAllBytes(Path.Combine(d, "29", "testmode_pcb.json"), Pcb());
        return d;
    }
}

public class IniTextTests
{
    [Fact]
    public void Unchanged_RoundTripsByteForByte()
    {
        foreach (var text in new[] { GameFixtures.ConfigIni, GameFixtures.LmnfigIni, "a=1\nb=2", "\uFEFF[x]\r\nk=v\r\n" })
        {
            var bytes = text.StartsWith('\uFEFF') ? new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(text[1..])).ToArray() : Encoding.UTF8.GetBytes(text);
            Assert.Equal(bytes, IniText.Parse(bytes).ToBytes());
        }
    }

    [Fact]
    public void Set_ChangesOnlyThatLine_KeepsCrlfNoBomAndComments()
    {
        var bytes = Encoding.UTF8.GetBytes(GameFixtures.ConfigIni);
        var ini = IniText.Parse(bytes);
        Assert.False(ini.Bom);
        Assert.Equal("\r\n", ini.NewLine);
        Assert.Equal("192.168.1.20", ini.Get("config", "IpAddress")); // the real one, not the "# IpAddress=" comment
        Assert.Equal("1080p", ini.Get("DISPLAY", "resolution"));
        Assert.True(ini.Set("config", "Server", "203.0.113.10:28080"));
        Assert.True(ini.Set("display", "Resolution", "720p"));
        Assert.False(ini.Set("config", "Windowed", "True")); // same value: no change
        var outText = Encoding.UTF8.GetString(ini.ToBytes());
        var before = GameFixtures.ConfigIni.Split("\r\n");
        var after = outText.Split("\r\n");
        Assert.Equal(before.Length, after.Length);
        var diff = before.Zip(after).Where(p => p.First != p.Second).ToList();
        Assert.Equal(new[] { ("Server=127.0.0.1:28080", "Server=203.0.113.10:28080"), ("Resolution=1080p", "Resolution=720p") }, diff);
        Assert.Contains("# IpAddress=192.168.1.20", outText);
        Assert.Contains("serial=" + GameFixtures.FakeSerial, outText);
        Assert.DoesNotContain("\n\n", outText.Replace("\r\n", "\r"));
    }

    [Fact]
    public void Set_AddsMissingKeyAfterTheSectionsLastKey_AndMissingSectionAtTheEnd()
    {
        var ini = IniText.Parse(Encoding.UTF8.GetBytes("[config]\r\nA=1\r\n\r\n[display]\r\nResolution=1080p\r\n"));
        ini.Set("config", "Server", "h:1");
        ini.Set("display", "FramerateLimit", "False");
        ini.Set("new", "K", "V");
        Assert.Equal("[config]\r\nA=1\r\nServer=h:1\r\n\r\n[display]\r\nResolution=1080p\r\nFramerateLimit=False\r\n\r\n[new]\r\nK=V\r\n",
            Encoding.UTF8.GetString(ini.ToBytes()));
    }
}

public class TestModePcbTests
{
    [Fact]
    public void Read_FindsTerminalAndBattleModes_SkipsNonIntegers()
    {
        var st = TestModePcb.Read(GameFixtures.Pcb(networkId: 3));
        Assert.True(st.Ok, st.Error);
        Assert.Equal(3, st.Terminal);
        Assert.Equal(GameFixtures.BattleKeys, st.BattleModes.Select(b => b.Key));
        Assert.Equal(new long[] { 0, 1, 1, 1 }, st.BattleModes.Select(b => b.Value));
    }

    [Fact]
    public void Patch_ChangesOnlyThoseDigits_KeepsTrailingAndHash()
    {
        var before = GameFixtures.Pcb(networkId: 2);
        var st = TestModePcb.Read(before);
        var changes = new Dictionary<string, long> { [TestModePcb.TerminalKey] = 12 };
        foreach (var k in GameFixtures.BattleKeys.Skip(1)) changes[k] = 0;
        var after = TestModePcb.Patch(st, changes, out var err)!;
        Assert.Null(err);
        Assert.Null(TestModePcb.VerifyOnlyChanged(before, after, changes));
        var f = Svd1File.TryParse(after, out _)!;
        Assert.True(f.HashOk);
        Assert.Equal(GameFixtures.Trailing, f.Trailing);
        var r = TestModePcb.Read(after);
        Assert.Equal(12, r.Terminal);
        Assert.All(r.BattleModes, b => Assert.Equal(0, b.Value));
        // Body text is identical apart from the digits.
        var b0 = Encoding.UTF8.GetString(Svd1File.TryParse(before, out _)!.Body);
        var b1 = Encoding.UTF8.GetString(f.Body);
        Assert.Equal(b0.Replace("\"value\": 2,", "\"value\": 12,").Replace("\"value\": 1,", "\"value\": 0,"), b1);
    }

    [Fact]
    public void Verify_CatchesOtherChanges_AndBrokenFilesAreRefused()
    {
        var before = GameFixtures.Pcb(2);
        var other = GameFixtures.Pcb(5);
        Assert.NotNull(TestModePcb.VerifyOnlyChanged(before, other, new Dictionary<string, long>()));
        var broken = (byte[])before.Clone();
        broken[^40] ^= 0xFF; // inside the body: checksum no longer matches
        Assert.False(TestModePcb.Read(broken).Ok);
        Assert.False(TestModePcb.Read(Encoding.UTF8.GetBytes("{\"storage\":{}}")).Ok);
        var dup = Svd1File.Pack(1, Encoding.UTF8.GetBytes("{\"storage\":{\"a\":{\"value\":1},\"a\":{\"value\":2}}}"), Array.Empty<byte>());
        Assert.False(TestModePcb.Read(dup).Ok);
    }
}

public sealed class GameFolderCheckTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gfcheck-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void RealLayout_IsAGameFolder_OthersAreNot()
    {
        var cab = GameFixtures.MakeCab(_dir, "EXVS2IB_V29");
        var ok = GameFolderCheck.Check(cab);
        Assert.True(ok.Ok, string.Join(" ", ok.Issues));
        Assert.True(ok.HasConfig && ok.HasLmnfig && ok.HasPcb && ok.HasExe);
        var empty = Directory.CreateDirectory(Path.Combine(_dir, "Empty")).FullName;
        Assert.False(GameFolderCheck.Check(empty).Ok);
        var noExe = Directory.CreateDirectory(Path.Combine(_dir, "NoExe")).FullName;
        File.WriteAllText(Path.Combine(noExe, "config.ini"), "[config]");
        Assert.False(GameFolderCheck.Check(noExe).Ok);
        Assert.False(GameFolderCheck.Check(Path.Combine(_dir, "missing")).Ok);
        Assert.False(GameFolderCheck.Check("relative/path").Ok);
        Assert.False(GameFolderCheck.Check(@"\\server\share\EXVS2IB_V29").Ok);
        Assert.False(GameFolderCheck.Check("").Ok);
    }
}

public class CabProcessCheckTests
{
    [Theory]
    [InlineData("/games/EXVS2IB_V29/vsac29_Release.exe", true)]
    [InlineData("wine\nZ:\\games\\EXVS2IB_V29\\vsac29_Release.exe", true)]
    [InlineData("wine\nZ:/games/EXVS2IB_V29/vsac29_Release_LM.exe\n-x", true)]
    [InlineData("/games/EXVS2IB_V29_P2/vsac29_Release.exe", false)]   // sibling folder, not this cab
    [InlineData("wine\nZ:\\games\\EXVS2IB_V29_P2\\vsac29_Release.exe", false)]
    [InlineData("vsac29_Release.exe", true)]                          // folder unknown: treat as running
    [InlineData("/usr/bin/bash\n-c\nls", false)]
    public void Classify_MatchesThisFolderOnly(string args, bool running) =>
        Assert.Equal(running, CabProcessCheck.Classify(args, "/games/EXVS2IB_V29", "vsac29_Release") is not null);
}

public class FakeCabCheck : ICabProcessCheck
{
    public string? RunningNow { get; set; }
    public string? Running(string gameRoot) => RunningNow;
}

public sealed class GameFoldersServiceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gfsvc-").FullName;
    private readonly string _cab;
    private readonly CardServerConfig _live;
    private readonly FakeCabCheck _check = new();
    private readonly ListLogger<GameFoldersService> _log = new();
    private DateTime _now = new(2026, 11, 19, 10, 0, 0);
    private readonly GameFoldersService _svc;

    public GameFoldersServiceTests()
    {
        var path = Path.Combine(_dir, "server.json");
        File.Copy(Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json"), path);
        var store = new ServerJsonStore(path);
        _live = store.ReadConfig();
        _cab = GameFixtures.MakeCab(_dir, "EXVS2IB_V29");
        _svc = new GameFoldersService(store, Options.Create(_live), _check, _log, () => new[] { "http://0.0.0.0:28080" }, () => _now);
        Assert.True(_svc.EditFolders(new GameFolderEditRequest { Op = "add", Name = "Main", Path = _cab }).Success);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private string Cfg => File.ReadAllText(Path.Combine(_cab, "config.ini"));
    private string Lm => File.ReadAllText(Path.Combine(_cab, "lmnfig.ini"));
    private byte[] PcbBytes => File.ReadAllBytes(Path.Combine(_cab, "29", "testmode_pcb.json"));

    private GameCabChangeRequest Change() => new()
    {
        Name = "Main", CardServerMode = "custom", CardServerCustom = "203.0.113.7", AlsoLm = true, Terminal = 4, BattleModeOnline = true,
        Resolution = "720p", OpeningScreenSkip = "skipall", LmSocketHookOn = true,
    };

    private GameCabChangeResponse PreviewApply(GameCabChangeRequest r)
    {
        var p = _svc.Preview(r);
        Assert.Equal("Preview", p.Status);
        r.Fingerprint = p.Fingerprint;
        return _svc.Apply(r);
    }

    [Fact]
    public void Folders_AddRenameRemove_AreSaved_AndRemoveNeverTouchesFiles()
    {
        Assert.False(_svc.EditFolders(new GameFolderEditRequest { Op = "add", Name = "main", Path = _cab }).Success); // same name
        Assert.False(_svc.EditFolders(new GameFolderEditRequest { Op = "add", Name = "Again", Path = _cab }).Success); // same folder
        Assert.False(_svc.EditFolders(new GameFolderEditRequest { Op = "add", Name = "Bad", Path = _dir }).Success); // not a game folder
        var p2 = GameFixtures.MakeCab(_dir, "EXVS2IB_V29_P2");
        Assert.True(_svc.EditFolders(new GameFolderEditRequest { Op = "add", Name = "P2", Path = p2 }).Success);
        Assert.True(_svc.EditFolders(new GameFolderEditRequest { Op = "rename", Name = "P2", NewName = "Cab 2" }).Success);
        Assert.Equal(new[] { "Main", "Cab 2" }, new ServerJsonStore(Path.Combine(_dir, "server.json")).ReadConfig().GameFolders.Folders.Select(f => f.Name));
        var before = Directory.GetFiles(p2, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);
        Assert.True(_svc.EditFolders(new GameFolderEditRequest { Op = "remove", Name = "Cab 2" }).Success);
        Assert.Equal(before.Keys.OrderBy(x => x), Directory.GetFiles(p2, "*", SearchOption.AllDirectories).OrderBy(x => x));
        Assert.All(before, kv => Assert.Equal(kv.Value, File.ReadAllBytes(kv.Key)));
        Assert.Single(_svc.List().Cabs);
    }

    [Fact]
    public void View_ShowsSettings_NeverSerialCardOrBootToken()
    {
        var l = _svc.List();
        var c = Assert.Single(l.Cabs);
        Assert.True(c.Valid);
        Assert.True(c.SerialSet);
        Assert.Equal("127.0.0.1:28080", c.ClientServer);
        Assert.Equal(2, c.Terminal);
        Assert.Equal("this", c.CardServerMatch);
        var json = JsonSerializer.Serialize(l);
        Assert.DoesNotContain(GameFixtures.FakeSerial, json);
        Assert.DoesNotContain(GameFixtures.FakeToken, json);
        Assert.DoesNotContain("00000000000000000000", json);
        Assert.Contains(l.CardServers, o => o.Id == "this" && o.Value == "127.0.0.1:28080");
    }

    [Fact]
    public void Preview_ListsChanges_WritesNothing()
    {
        var cfg0 = Cfg; var pcb0 = PcbBytes;
        var p = _svc.Preview(Change());
        Assert.Equal("Preview", p.Status);
        Assert.Equal(cfg0, Cfg);
        Assert.Equal(pcb0, PcbBytes);
        var settings = p.Changes.Select(c => c.File + " " + c.Setting).ToList();
        Assert.Contains("config.ini [config] Server", settings);
        Assert.Contains("lmnfig.ini [config] Server", settings);
        Assert.Contains("lmnfig.ini [config] DisableSocketHook", settings);
        Assert.Contains("config.ini [config] OpeningScreenSkip", settings);
        Assert.Contains("config.ini [display] Resolution", settings);
        Assert.Contains(p.Changes, c => c.Setting.StartsWith("TERMINAL") && c.Before == "2" && c.After == "4");
        Assert.Equal(3, p.Changes.Count(c => c.Setting.StartsWith("battleMode")));
        Assert.Empty(Directory.GetFiles(_cab, "*.bak-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Apply_NeedsTheFingerprint_WritesBacksUpAndVerifies()
    {
        var r = Change();
        var noPreview = _svc.Apply(r);
        Assert.Equal("Stale", noPreview.Status);
        var cfg0 = Cfg; var lm0 = Lm; var pcb0 = PcbBytes;
        var ok = PreviewApply(r);
        Assert.True(ok.Success, string.Join(" ", ok.Messages));
        var cfg = IniText.Parse(Encoding.UTF8.GetBytes(Cfg));
        Assert.Equal("203.0.113.7:28080", cfg.Get("config", "Server"));
        Assert.Equal("720p", cfg.Get("display", "Resolution"));
        Assert.Equal("SkipAll", cfg.Get("config", "OpeningScreenSkip"));
        Assert.Equal(GameFixtures.FakeSerial, cfg.Get("config", "serial"));
        Assert.Contains("\r\n", Cfg);
        var lm = IniText.Parse(Encoding.UTF8.GetBytes(Lm));
        Assert.Equal("203.0.113.7:28080", lm.Get("config", "Server"));
        Assert.Equal("False", lm.Get("config", "DisableSocketHook"));
        var st = TestModePcb.Read(PcbBytes);
        Assert.Equal(4, st.Terminal);
        Assert.All(st.BattleModes, b => Assert.Equal(0, b.Value));
        // One backup per file, same stamp, holding the old bytes.
        const string stamp = ".bak-web-20261119-100000-000";
        Assert.Equal(cfg0, File.ReadAllText(Path.Combine(_cab, "config.ini" + stamp)));
        Assert.Equal(lm0, File.ReadAllText(Path.Combine(_cab, "lmnfig.ini" + stamp)));
        Assert.Equal(pcb0, File.ReadAllBytes(Path.Combine(_cab, "29", "testmode_pcb.json" + stamp)));
        // exe / card.ini untouched, no temp files left.
        Assert.Equal(new byte[] { (byte)'M', (byte)'Z', 0, 1 }, File.ReadAllBytes(Path.Combine(_cab, "vsac29_Release.exe")));
        Assert.Empty(Directory.GetFiles(_cab, "*.tmp-web", SearchOption.AllDirectories));
        // A stale fingerprint is refused.
        var r2 = new GameCabChangeRequest { Name = "Main", Terminal = 5 };
        r2.Fingerprint = _svc.Preview(r2).Fingerprint;
        File.AppendAllText(Path.Combine(_cab, "config.ini"), "x=1\r\n");
        Assert.Equal("Stale", _svc.Apply(r2).Status);
        Assert.Equal(4, TestModePcb.Read(PcbBytes).Terminal);
        // Log: keys only, never values.
        var log = string.Join("\n", _log.Lines);
        Assert.Contains("Server", log);
        Assert.DoesNotContain("203.0.113.7", log);
        Assert.DoesNotContain(GameFixtures.FakeSerial, log);
    }

    [Fact]
    public void RunningCab_IsRefused_ForApplyAndUndo()
    {
        var r = Change();
        r.Fingerprint = _svc.Preview(r).Fingerprint;
        _check.RunningNow = "vsac29_Release.exe (pid 1234)";
        var cfg0 = Cfg;
        var res = _svc.Apply(r);
        Assert.Equal("Running", res.Status);
        Assert.False(res.Success);
        Assert.Equal(cfg0, Cfg);
        Assert.Empty(Directory.GetFiles(_cab, "*.bak-*", SearchOption.AllDirectories));
        Assert.NotNull(_svc.Preview(r).Running);

        _check.RunningNow = null;
        Assert.True(_svc.Apply(r).Success);
        _check.RunningNow = "vsac29_Release.exe (pid 1234)";
        var cfg1 = Cfg;
        Assert.Equal("Running", _svc.Undo("Main").Status);
        Assert.Equal(cfg1, Cfg);
    }

    [Fact]
    public void Undo_RestoresTheLatestSave_ThenTheOneBefore()
    {
        var cfg0 = Cfg; var pcb0 = PcbBytes;
        Assert.Equal("NoBackup", _svc.Undo("Main").Status);
        Assert.True(PreviewApply(new GameCabChangeRequest { Name = "Main", Terminal = 7 }).Success);
        var pcb1 = PcbBytes;
        _now = _now.AddMinutes(1);
        Assert.True(PreviewApply(new GameCabChangeRequest { Name = "Main", Terminal = 9, CardServerMode = "custom", CardServerCustom = "h.example.org:28081" }).Success);
        Assert.Equal(9, TestModePcb.Read(PcbBytes).Terminal);
        _now = _now.AddMinutes(1);
        var u1 = _svc.Undo("Main");
        Assert.True(u1.Success, string.Join(" ", u1.Messages));
        Assert.Equal(pcb1, PcbBytes);
        Assert.Equal(cfg0, Cfg); // config.ini was only changed by the second save
        Assert.True(File.Exists(Path.Combine(_cab, "config.ini.bak-preundo-20261119-100200-000")));
        _now = _now.AddMinutes(1);
        Assert.True(_svc.Undo("Main").Success);
        Assert.Equal(pcb0, PcbBytes);
        Assert.Equal("NoBackup", _svc.Undo("Main").Status);
    }

    [Fact]
    public void Backups_KeepTheLast20()
    {
        for (var i = 0; i < 25; i++)
        {
            _now = _now.AddSeconds(1);
            Assert.True(PreviewApply(new GameCabChangeRequest { Name = "Main", Terminal = i % 2 == 0 ? 5 : 6 }).Success);
        }
        var pcb = Path.Combine(_cab, "29", "testmode_pcb.json");
        Assert.Equal(GameFolderBackups.Keep, GameFolderBackups.Stamps(pcb, GameFolderBackups.Web).Count);
        Assert.Equal(GameFolderBackups.Keep, Directory.GetFiles(Path.Combine(_cab, "29"), "testmode_pcb.json.bak-web-*").Length);
    }

    [Fact]
    public void ReadBackMismatch_PutsEveryFileBack()
    {
        var cfg0 = Cfg; var lm0 = Lm; var pcb0 = PcbBytes;
        // The pcb is written last; corrupt it after its write to simulate a disk that didn't keep it.
        _svc.AfterWriteForTests = p => { if (p.EndsWith("testmode_pcb.json")) File.WriteAllBytes(p, GameFixtures.Pcb(networkId: 11)); };
        var r = Change();
        r.Fingerprint = _svc.Preview(r).Fingerprint;
        var res = _svc.Apply(r);
        Assert.Equal("WriteFailed", res.Status);
        Assert.Equal(cfg0, Cfg);
        Assert.Equal(lm0, Lm);
        Assert.Equal(pcb0, PcbBytes);
    }

    [Fact]
    public void BadValues_AreRefused_BeforeAnyWrite()
    {
        foreach (var r in new[]
        {
            new GameCabChangeRequest { Name = "Main", Terminal = 17 },
            new GameCabChangeRequest { Name = "Main", ClientIp = "300.1.1.1" },
            new GameCabChangeRequest { Name = "Main", LmIp = "fe80::1" },
            new GameCabChangeRequest { Name = "Main", Resolution = "big" },
            new GameCabChangeRequest { Name = "Main", OpeningScreenSkip = "SkipEverything" },
            new GameCabChangeRequest { Name = "Main", CardServerMode = "custom", CardServerCustom = "bad host!:1" },
            new GameCabChangeRequest { Name = "Main", CardServerMode = "custom", CardServerCustom = "h:99999" },
            new GameCabChangeRequest { Name = "Main", CardServerMode = "list", CardServerList = "nope" },
        })
        {
            var p = _svc.Preview(r);
            Assert.Equal("Invalid", p.Status);
            r.Fingerprint = p.Fingerprint;
            Assert.Equal("Invalid", _svc.Apply(r).Status);
        }
        Assert.Equal("NotFound", _svc.Preview(new GameCabChangeRequest { Name = "Nope" }).Status);
        Assert.Empty(Directory.GetFiles(_cab, "*.bak-*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("192.168.1.10", "192.168.1.10:28080")]
    [InlineData("http://card.example.org:28090/x", "card.example.org:28090")]
    [InlineData("10.0.0.2:1234", "10.0.0.2:1234")]
    public void CardServer_Normalizes(string raw, string expected) => Assert.Equal(expected, GameFoldersService.NormalizeCardServer(raw, out _));

    [Fact]
    public void MatchmakerAndList_CardServers_UseTheirHostAndPort()
    {
        Assert.Equal("la.example.org:28090", GameFoldersService.HostPort("http://la.example.org:28090/match"));
        Assert.Equal("la.example.org:80", GameFoldersService.HostPort("la.example.org"));
    }

    [Fact]
    public void Browse_ListsDirectoriesOnly_AndCanBeTurnedOff()
    {
        File.WriteAllText(Path.Combine(_dir, "file.txt"), "x");
        Directory.CreateDirectory(Path.Combine(_dir, ".hidden"));
        _live.GameFolders.AllowBrowse = true;
        _live.Security.AccessMode = "LanOnly";
        var b = _svc.Browse(_dir);
        Assert.True(b.Success);
        Assert.Contains(b.Entries, e => e.Name == "EXVS2IB_V29" && e.LooksLikeGame);
        Assert.DoesNotContain(b.Entries, e => e.Name == "file.txt" || e.Name == ".hidden");
        _live.GameFolders.AllowBrowse = false;
        Assert.False(_svc.Browse(_dir).Success);
    }

    [Fact]
    public void ConfigWithoutLm_ServerGoesToConfigOnly()
    {
        var p3 = GameFixtures.MakeCab(_dir, "EXVS2IB_V29_P3", lm: false);
        Assert.True(_svc.EditFolders(new GameFolderEditRequest { Op = "add", Name = "P3", Path = p3 }).Success);
        var r = new GameCabChangeRequest { Name = "P3", CardServerMode = "this", AlsoLm = true };
        var p = _svc.Preview(r);
        Assert.Equal("Unchanged", p.Status); // already 127.0.0.1:28080
        r.CardServerCustom = "198.51.100.1"; r.CardServerMode = "custom";
        Assert.True(PreviewApply(r).Success);
        Assert.False(File.Exists(Path.Combine(p3, "lmnfig.ini")));
    }
}

public sealed class GameFoldersControllerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gfctl-").FullName;
    private readonly OperatorAccess _access;
    private readonly GameFoldersService _svc;

    public GameFoldersControllerTests()
    {
        var path = Path.Combine(_dir, "server.json");
        File.Copy(Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json"), path);
        var store = new ServerJsonStore(path);
        var live = store.ReadConfig();
        live.WebSetup.OperatorPasswordHash = OperatorPassword.Hash("operator-pass", 20_000);
        _access = TestOperators.With(live);
        _svc = new GameFoldersService(store, Options.Create(live), new FakeCabCheck(), new ListLogger<GameFoldersService>());
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private GameFoldersController Ctl(string ip, string? session = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        if (session is not null) ctx.Request.Headers[OperatorAccess.SessionHeader] = session;
        return new GameFoldersController(_access, _svc) { ControllerContext = new ControllerContext { HttpContext = ctx } };
    }

    private static int Code<T>(ActionResult<T> r) => r.Result is ObjectResult o ? o.StatusCode ?? 200 : 200;

    [Fact]
    public void Players_AreRefusedEverywhere()
    {
        var cab = GameFixtures.MakeCab(_dir, "EXVS2IB_V29");
        var c = Ctl("192.168.1.50");
        Assert.Equal(403, Code(c.List()));
        Assert.Equal(403, Code(c.Folders(new GameFolderEditRequest { Op = "add", Name = "Main", Path = cab })));
        Assert.Equal(403, Code(c.Preview(new GameCabChangeRequest { Name = "Main" })));
        Assert.Equal(403, Code(c.Apply(new GameCabChangeRequest { Name = "Main" })));
        Assert.Equal(403, Code(c.Undo(new GameCabNameRequest { Name = "Main" })));
        Assert.Equal(403, Code(c.Browse(_dir)));
        Assert.Equal(403, Code(Ctl("192.168.1.50", "not-a-session").List()));
        Assert.Empty(_svc.List().Cabs);
    }

    [Fact]
    public void Operator_Session_IsAllowed_ServerPcWithoutSignIn_IsNot()
    {
        var cab = GameFixtures.MakeCab(_dir, "EXVS2IB_V29");
        Assert.Equal(403, Code(Ctl("127.0.0.1").Folders(new GameFolderEditRequest { Op = "add", Name = "Nope", Path = cab })));
        Assert.Equal(200, Code(Ctl("127.0.0.1", TestOperators.AdminSession(_access)).Folders(new GameFolderEditRequest { Op = "add", Name = "Main", Path = cab })));
        _access.Login(IPAddress.Parse("192.168.1.50"), "admin", "operator-pass", out var s);
        Assert.Single(Ctl("192.168.1.50", s).List().Value!.Cabs);
    }

    [Fact]
    public void Requests_TakeNoCardCredentials()
    {
        foreach (var t in new[] { typeof(GameFolderEditRequest), typeof(GameCabChangeRequest), typeof(GameCabNameRequest), typeof(ServerProbeRequest) })
            Assert.DoesNotContain(t.GetProperties(), p => p.Name is "AccessCode" or "ChipId" or "Serial" or "BootToken");
        foreach (var t in new[] { typeof(GameCabView), typeof(GameFolderListResponse) })
            Assert.DoesNotContain(t.GetProperties(), p => p.Name is "Serial" or "BootToken" or "AccessCode");
    }
}

public class StatusProbeTests
{
    [Theory]
    [InlineData("10.1.2.3")] [InlineData("127.0.0.1")] [InlineData("0.0.0.0")] [InlineData("169.254.169.254")]
    [InlineData("172.16.0.1")] [InlineData("172.31.255.255")] [InlineData("192.168.1.1")] [InlineData("100.64.0.1")]
    [InlineData("100.100.100.200")] [InlineData("192.0.0.192")] [InlineData("224.0.0.1")] [InlineData("255.255.255.255")]
    [InlineData("198.18.0.1")] [InlineData("::1")] [InlineData("::")] [InlineData("fe80::1")] [InlineData("fd00:ec2::254")]
    [InlineData("fc00::1")] [InlineData("ff02::1")] [InlineData("::ffff:10.0.0.1")] [InlineData("::ffff:169.254.169.254")]
    [InlineData("2002:0a00:0001::1")] [InlineData("64:ff9b::7f00:1")] [InlineData("2001:db8::1")]
    public void PrivateLocalAndMetadata_AreBlocked(string ip) => Assert.True(StatusProbe.IsBlocked(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("8.8.8.8")] [InlineData("172.32.0.1")] [InlineData("100.128.0.1")] [InlineData("2606:4700:4700::1111")] [InlineData("::ffff:1.1.1.1")]
    public void PublicAddresses_AreAllowed(string ip) => Assert.False(StatusProbe.IsBlocked(IPAddress.Parse(ip)));

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Calls;
        public Func<HttpRequestMessage, HttpResponseMessage> Reply = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"online\":3,\"searching\":1,\"inMatch\":2,\"matches\":9,\"version\":\"1.0\"}"),
        };
        public Uri? LastUri;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastUri = request.RequestUri;
            return Task.FromResult(Reply(request));
        }
    }

    [Fact]
    public async Task HostsResolvingToPrivate_AreBlockedForPlayers_ButNotTheOperator()
    {
        var h = new CountingHandler();
        IReadOnlyList<IPAddress>? pinned = null;
        var probe = new StatusProbe((host, _) => Task.FromResult(host == "rebind.example.org"
                ? new[] { IPAddress.Parse("93.184.216.34"), IPAddress.Parse("169.254.169.254") }
                : new[] { IPAddress.Parse("93.184.216.34") }),
            (addrs, _) => { pinned = addrs; return h; });
        var bad = await probe.ProbeAsync("X", "rebind.example.org:28090", allowPrivate: false, default);
        Assert.Equal(StatusProbe.Outcome.Blocked, bad.Outcome);
        Assert.Equal(0, h.Calls);
        Assert.Equal(StatusProbe.Outcome.Blocked, (await probe.ProbeAsync("X", "http://192.168.1.5:28090", false, default)).Outcome);
        Assert.Equal(StatusProbe.Outcome.Blocked, (await probe.ProbeAsync("X", "http://[::1]:28090", false, default)).Outcome);
        Assert.Equal(StatusProbe.Outcome.Blocked, (await probe.ProbeAsync("X", "http://public.example.org:22", false, default)).Outcome);
        Assert.Equal(0, h.Calls);
        Assert.Equal(StatusProbe.Outcome.Invalid, (await probe.ProbeAsync("X", "ftp://public.example.org", false, default)).Outcome);
        Assert.Equal(StatusProbe.Outcome.Invalid, (await probe.ProbeAsync("X", "file:///etc/passwd", false, default)).Outcome);

        var good = await probe.ProbeAsync("LA (Los Angeles)", "http://public.example.org:28090/admin?x=1", false, default);
        Assert.Equal(StatusProbe.Outcome.Ok, good.Outcome);
        Assert.Equal("/status", h.LastUri!.AbsolutePath);
        Assert.Equal("", h.LastUri.Query);
        Assert.Equal(new[] { IPAddress.Parse("93.184.216.34") }, pinned);
        Assert.Equal(3, good.Item!.Online);
        Assert.Equal("LA", good.Item.RegionCode);

        var lan = await probe.ProbeAsync("LAN", "http://192.168.1.5:28090", allowPrivate: true, default);
        Assert.Equal(StatusProbe.Outcome.Ok, lan.Outcome);
    }

    [Fact]
    public async Task Redirects_AreNotFollowed_AndBigRepliesAreCut()
    {
        var h = new CountingHandler { Reply = _ => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("http://169.254.169.254/latest") } } };
        var probe = new StatusProbe((_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }), (_, _) => h);
        var r = await probe.ProbeAsync("X", "http://public.example.org:28090", false, default);
        Assert.Equal(StatusProbe.Outcome.Unknown, r.Outcome);
        Assert.Equal(1, h.Calls);

        h.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"online\":1,\"searching\":0,\"inMatch\":0,\"pad\":\"" + new string('a', StatusProbe.MaxBytes) + "\"}") };
        Assert.Equal(StatusProbe.Outcome.Unknown, (await probe.ProbeAsync("X", "http://public.example.org:28090", false, default)).Outcome);
        h.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>hello</html>") };
        Assert.Equal(StatusProbe.Outcome.Unknown, (await probe.ProbeAsync("X", "http://public.example.org:28090", false, default)).Outcome);
    }

    /// <summary>The real handler (no injection) doesn't follow a redirect even to a valid /status.</summary>
    [Fact]
    public async Task RealHandler_DoesNotFollowRedirects()
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var served = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { return; }
                if (ctx.Request.Url!.AbsolutePath == "/status") { ctx.Response.StatusCode = 302; ctx.Response.RedirectLocation = "/real"; }
                else { var b = Encoding.UTF8.GetBytes("{\"online\":1,\"searching\":0,\"inMatch\":0}"); ctx.Response.OutputStream.Write(b); }
                ctx.Response.Close();
            }
        });
        var probe = new StatusProbe();
        var r = await probe.ProbeAsync("Local", $"http://127.0.0.1:{port}", allowPrivate: true, default);
        Assert.Equal(StatusProbe.Outcome.Unknown, r.Outcome);
        Assert.Equal(StatusProbe.Outcome.Blocked, (await probe.ProbeAsync("Local", $"http://127.0.0.1:{port}", allowPrivate: false, default)).Outcome);
        listener.Stop();
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    [Fact]
    public void Limiter_AllowsNPerMinutePerKey()
    {
        var now = new DateTime(2026, 11, 19, 10, 0, 0, DateTimeKind.Utc);
        var l = new PerMinuteLimiter(() => now);
        for (var i = 0; i < 12; i++) Assert.True(l.TryTake("probe:1.2.3.4", 12));
        Assert.False(l.TryTake("probe:1.2.3.4", 12));
        Assert.True(l.TryTake("probe:5.6.7.8", 12));
        now = now.AddSeconds(59);
        Assert.False(l.TryTake("probe:1.2.3.4", 12));
        now = now.AddSeconds(2);
        Assert.True(l.TryTake("probe:1.2.3.4", 12));
        Assert.False(l.TryTake("x", 0));
    }

    [Theory]
    [InlineData("eu", "EU", "Europe")]
    [InlineData("Japan", "JP", "Japan")]
    [InlineData("Brazil-South", "Brazil-S", "Brazil-South")]
    [InlineData("", "\u2014", "Unknown")]
    public void RegionFromCode_KnownCodesAndCustomText(string input, string code, string label) =>
        Assert.Equal((code, label), ServerBrowserService.RegionFromCode(input));

    private sealed class StatusHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"online\":1,\"searching\":0,\"inMatch\":0}") });
    }

    [Fact]
    public async Task OperatorRegion_OverridesTheNameGuess()
    {
        var cfg = new ServerBrowserConfigurations
        {
            Enabled = true, IncludeConfiguredMatchmaker = false,
            Servers = new() { new() { Name = "LA (Los Angeles)", Url = "la.example.org:28090", Region = "EU" }, new() { Name = "Tokyo JP", Url = "jp.example.org:28090" } },
        };
        var svc = new ServerBrowserService(new HttpClient(new StatusHandler()), cfg, null);
        var rows = (await svc.GetAsync(default)).Servers;
        Assert.Equal("EU", rows.Single(r => r.Name.StartsWith("LA")).RegionCode);
        Assert.True(rows.Single(r => r.Name.StartsWith("LA")).Listed);
        Assert.Equal("JP", rows.Single(r => r.Name.StartsWith("Tokyo")).RegionCode);
    }
}

public class ServerBrowserReloadTests
{
    private sealed class GateHandler : HttpMessageHandler
    {
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"online\":1,\"searching\":0,\"inMatch\":0}") };
        }
    }

    /// <summary>An add / region change during a probe round isn't hidden behind that round's cached (old) list.</summary>
    [Fact]
    public async Task ReloadDuringAProbe_IsNotHiddenByTheOldCache()
    {
        var h = new GateHandler();
        var cfg = new ServerBrowserConfigurations { Enabled = true, IncludeConfiguredMatchmaker = false, Servers = new() { new() { Name = "A", Url = "a.example.org:28090" } } };
        var svc = new ServerBrowserService(new HttpClient(h), cfg, null);
        var first = svc.GetAsync(default);
        await h.Entered.Task;
        svc.Reload(new ServerBrowserConfigurations { Enabled = true, IncludeConfiguredMatchmaker = false, Servers = new() { new() { Name = "A", Url = "a.example.org:28090", Region = "EU" } } }, null);
        h.Release.SetResult();
        await first;
        var next = await svc.GetAsync(default);
        Assert.Equal("EU", next.Servers.Single().RegionCode);
    }
}

public sealed class ServerProbeControllerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("probectl-").FullName;
    private readonly OperatorAccess _access;
    private readonly CardServerConfig _live;
    private readonly PerMinuteLimiter _limiter = new();
    private int _calls;
    private readonly StatusProbe _probe;

    public ServerProbeControllerTests()
    {
        var path = Path.Combine(_dir, "server.json");
        File.Copy(Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json"), path);
        _live = new ServerJsonStore(path).ReadConfig();
        _live.LmBrowser.ServerBrowser.Enabled = true;
        _access = TestOperators.With(_live);
        _probe = new StatusProbe((_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }), (_, _) => new Handler(this));
    }

    private sealed class Handler(ServerProbeControllerTests t) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref t._calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"online\":1,\"searching\":0,\"inMatch\":0}") });
        }
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private LmBrowserUiController Ctl(string ip)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        var browser = new ServerBrowserService(new HttpClient(), _live.LmBrowser.ServerBrowser, null);
        return new LmBrowserUiController(null!, browser, Options.Create(_live), _probe, _limiter, _access)
            { ControllerContext = new ControllerContext { HttpContext = ctx } };
    }

    /// <summary>A probe from the server PC by a signed-in operator.</summary>
    private LmBrowserUiController CtlOp()
    {
        var c = Ctl("127.0.0.1");
        c.ControllerContext.HttpContext.Request.Headers[OperatorAccess.SessionHeader] = TestOperators.AdminSession(_access);
        return c;
    }

    private static int Code<T>(ActionResult<T> r) => r.Result is ObjectResult o ? o.StatusCode ?? 200 : 200;

    [Fact]
    public async Task Players_AreRateLimited_AndCantProbeLan_OperatorIsNot()
    {
        var limit = _live.LmBrowser.ServerBrowser.PlayerProbesPerMinute;
        Assert.Equal(12, limit);
        var player = "203.0.113.50";
        for (var i = 0; i < limit; i++)
        {
            var r = await Ctl(player).Probe(new ServerProbeRequest { Name = "EU one", Url = "eu.example.org:28090", Region = "JP" }, default);
            Assert.Equal(200, Code(r));
            Assert.Equal("JP", r.Value!.Item!.RegionCode); // region override from the dialog
        }
        var limited = await Ctl(player).Probe(new ServerProbeRequest { Name = "EU", Url = "eu.example.org:28090" }, default);
        Assert.Equal(429, Code(limited));
        Assert.Equal(limit, _calls);

        var lan = await Ctl("203.0.113.51").Probe(new ServerProbeRequest { Name = "LAN", Url = "192.168.1.5:28090" }, default);
        Assert.Equal("Blocked", lan.Value!.Status);
        Assert.Equal(limit, _calls);

        for (var i = 0; i < limit + 3; i++)
            Assert.Equal(200, Code(await CtlOp().Probe(new ServerProbeRequest { Name = "LAN", Url = "192.168.1.5:28090" }, default)));
        var opLan = await CtlOp().Probe(new ServerProbeRequest { Name = "LAN", Url = "192.168.1.5:28090" }, default);
        Assert.True(opLan.Value!.Success);
    }
}

public class SetupGamesStepTests
{
    [Fact]
    public void GamesStep_IsASetupStep()
    {
        var steps = OperatorSettingsService.Steps;
        Assert.Contains("games", steps);
        Assert.True(Array.IndexOf(steps, "games") < Array.IndexOf(steps, "master"));
    }
}

/// <summary>Save / Save and continue should light up for a typed path, not only after Add folder.</summary>
public sealed class GameFolderDraftTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("foo", false)]
    [InlineData("Games\\EXVS2", false)]
    [InlineData("E:foo", false)]
    [InlineData("E:", true)]
    [InlineData(@"E:\Games\EXVS2IB_V29", true)]
    [InlineData("E:/Games/EXVS2IB_V29", true)]
    [InlineData("C:\\", true)]
    [InlineData("\\\\nas\\games\\cab", true)]
    [InlineData("//nas/games/cab", true)]
    [InlineData("/home/games/EXVS2IB_V29", true)]
    [InlineData("E:\\Games\\bad|path", false)]
    public void LooksLikePath(string? path, bool ok) => Assert.Equal(ok, GameFolderDraft.LooksLikePath(path));

    [Theory]
    [InlineData(0, "", false)]
    [InlineData(0, "foo", false)]
    [InlineData(0, @"E:\Games\EXVS2IB_V29", true)]
    [InlineData(1, "", true)]
    [InlineData(1, "foo", true)]
    public void CanSave_ListedOrTypedPath(int listed, string draft, bool ok) =>
        Assert.Equal(ok, GameFolderDraft.CanSave(listed, draft));

    [Theory]
    [InlineData(@"E:\Games\EXVS2IB_V29", "Main")]
    [InlineData(@"E:\Games\EXVS2IB_V29_P2", "P2")]
    [InlineData(@"E:\Games\EXVS2IB_V29_P3\\", "P3")]
    [InlineData("/home/games/EXVS2IB_V29_P4", "P4")]
    [InlineData("", "Main")]
    public void DefaultCabName_FromLeaf(string path, string name) =>
        Assert.Equal(name, GameFolderDraft.DefaultCabName(path));
}
