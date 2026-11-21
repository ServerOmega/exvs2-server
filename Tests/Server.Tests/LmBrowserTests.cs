using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ServerInfinite.Handlers.UI.LmBrowser;
using ServerInfinite.LmRelay;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;
using Xunit;

namespace Server.Tests;

/// <summary>exvs2-lobbies 2026-11-18: WebUI server browser, LM list with seats, LM picker and seat protection.</summary>
public static class LmFixtures
{
    public static readonly DateTime Since = new(2026, 11, 18, 7, 30, 0, DateTimeKind.Utc);

    public static HubLm Lm(string id, int max = 8, bool shared = true, bool isDefault = false, params HubSeat[] seats) =>
        new(id, id.ToUpperInvariant(), "desc " + id, seats.Length, Math.Max(0, max - seats.Length), max,
            seats.Select(s => s.RelayName).Distinct().Count(), shared, isDefault, seats);

    public static HubSeat Seat(int? n, string relay, bool held = false) => new(n, relay + (held ? HubSeat.ReconnectingSuffix : ""), Since);

    /// <summary>The hub's --json line for these LMs (as LmBrowser.Json prints it).</summary>
    public static string Json(params HubLm[] lms) =>
        JsonSerializer.Serialize(new { v = 1, ok = true, relayId = "webui-list", lms = lms.Select(l => new
        {
            id = l.Id, name = l.Name, description = l.Description, cabs = l.Cabs, seatsFree = l.SeatsFree, maxCabs = l.MaxCabs,
            relays = l.Relays, shared = l.Shared, isDefault = l.IsDefault,
            seats = l.SeatList.Select(s => new { seat = s.Seat, relay = s.Relay, sinceUtc = s.SinceUtc }),
        }) });
}

public sealed class FakeHubSource : ILmHubSource
{
    public List<HubLm> Lms { get; set; } = new();
    public HubListResult? Next { get; set; }
    public int Calls { get; private set; }
    public int PrivateCalls { get; private set; }
    public Dictionary<string, (string code, HubLm lm)> Private { get; } = new();
    public bool SupportsPrivate => true;
    public TimeSpan Delay { get; set; }

    public async Task<HubListResult> ListAsync(CancellationToken ct)
    {
        Calls++;
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
        return Next ?? HubListResult.Success(Lms.ToList());
    }

    public Task<HubListResult> CheckPrivateAsync(string lmId, string joinCode, CancellationToken ct)
    {
        PrivateCalls++;
        return Task.FromResult(Private.TryGetValue(lmId, out var p) && p.code == joinCode
            ? HubListResult.Success(new[] { p.lm })
            : HubListResult.Success(Array.Empty<HubLm>()));
    }
}

public class HubJsonTests
{
    [Fact]
    public void Parses_TheHubLine_SkippingBanners()
    {
        var line = LmFixtures.Json(LmFixtures.Lm("casual", 8, true, true, LmFixtures.Seat(1, "home-a"), LmFixtures.Seat(4, "home-b", held: true)));
        var r = HubJson.Parse("Exvs2LmStandin 0.3.2\n" + line + "\n");
        Assert.True(r.Ok);
        var lm = Assert.Single(r.Lms);
        Assert.Equal("casual", lm.Id);
        Assert.Equal(8, lm.MaxCabs);
        Assert.True(lm.IsDefault);
        Assert.True(lm.SeatList[1].IsHeld);
        Assert.Equal("home-b", lm.SeatList[1].RelayName);
    }

    [Fact]
    public void Parses_PrettyPrintedFile_AndPrivateFlag()
    {
        var json = "{\n  \"v\": 1,\n  \"ok\": true,\n  \"lms\": [ { \"id\": \"p\", \"name\": \"P\", \"maxCabs\": 4, \"seatsFree\": 4, \"private\": true } ]\n}";
        var r = HubJson.Parse(json);
        Assert.True(r.Ok);
        Assert.True(r.Lms[0].Private);
    }

    [Theory]
    [InlineData("{\"v\":1,\"ok\":false,\"error\":\"auth\",\"message\":\"hub.example.org:48100 refused\"}", HubError.Auth)]
    [InlineData("{\"v\":1,\"ok\":false,\"error\":\"timeout\",\"message\":\"x\"}", HubError.Timeout)]
    [InlineData("{\"v\":1,\"ok\":false,\"error\":\"unreachable\",\"message\":\"203.0.113.9\"}", HubError.Unreachable)]
    public void ErrorLine_KeepsOnlyTheKind_NotTheHubMessage(string line, HubError expected)
    {
        var r = HubJson.Parse(line);
        Assert.False(r.Ok);
        Assert.Equal(expected, r.Error);
        Assert.DoesNotContain("hub.example", r.Message);
        Assert.DoesNotContain("203.0", r.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"v\":2,\"ok\":true,\"lms\":[]}")]
    [InlineData("{\"v\":1,\"ok\":true,\"lms\":[{\"id\":5}]}")]
    public void BadOutput_IsRejected(string text) => Assert.Equal(HubError.BadOutput, HubJson.Parse(text).Error);
}

public class SeatRulesTests
{
    [Fact]
    public void Mask_MatchesTheLauncher()
    {
        Assert.Equal("ho\u2022\u2022\u2022a", NameMask.Mask("home-a"));
        Assert.Equal("ab\u2022\u2022\u2022", NameMask.Mask("abcde"));
        Assert.Equal("a\u2022\u2022", NameMask.Mask("abc"));
        Assert.Equal("someone", NameMask.Mask(""));
    }

    [Fact]
    public void States_Free_Taken_Held_Yours_Full()
    {
        var lm = LmFixtures.Lm("main", 16, true, false, LmFixtures.Seat(1, "home-a"), LmFixtures.Seat(2, "mine"),
            LmFixtures.Seat(3, "home-c", held: true), LmFixtures.Seat(null, "home-d"));
        var item = SeatRules.ToItem(lm, "mine", "main");
        Assert.Equal(16, item.Seats.Count);
        Assert.Equal("Taken", item.Seats[0].State);
        Assert.Equal("ho\u2022\u2022\u2022a", item.Seats[0].Who);
        Assert.False(item.Seats[0].CanPick);
        Assert.Equal("Yours", item.Seats[1].State);
        Assert.Equal("You", item.Seats[1].Who);
        Assert.True(item.Seats[1].CanPick);
        Assert.Equal("Held", item.Seats[2].State);
        Assert.False(item.Seats[2].CanPick);
        Assert.Equal("Free", item.Seats[3].State);
        Assert.True(item.YouAreHere);
        Assert.True(item.IsYourPick);
        Assert.Equal("ho\u2022\u2022\u2022d", Assert.Single(item.OtherCabs).Who);

        var full = SeatRules.ToItem(LmFixtures.Lm("tiny", 1, true, false, LmFixtures.Seat(5, "home-a")), null, null);
        Assert.Equal("Full", full.Seats[0].State);
        Assert.False(full.Seats[0].CanPick);
    }

    [Fact]
    public void NobodyIsYou_WithoutARelayName_AndNamesMatchExactly()
    {
        var lm = LmFixtures.Lm("main", 8, true, false, LmFixtures.Seat(1, "Home"));
        Assert.Equal("Taken", SeatRules.ToItem(lm, null, null).Seats[0].State);
        Assert.Equal("Taken", SeatRules.ToItem(lm, "home", null).Seats[0].State);
        Assert.Equal("Yours", SeatRules.ToItem(lm, "Home", null).Seats[0].State);
    }

    [Fact]
    public void Item_NeverCarriesRawRelayNames()
    {
        var lm = LmFixtures.Lm("main", 8, true, false, LmFixtures.Seat(1, "alice-house"), LmFixtures.Seat(2, "bobs-place", held: true));
        var json = JsonSerializer.Serialize(SeatRules.ToItem(lm, null, null));
        Assert.DoesNotContain("alice-house", json);
        Assert.DoesNotContain("bobs-place", json);
        Assert.DoesNotContain("reconnecting", json);
    }
}

public class PickRulesTests
{
    private static readonly List<HubLm> Lms = new()
    {
        LmFixtures.Lm("main", 16, true, true, LmFixtures.Seat(1, "home-a"), LmFixtures.Seat(2, "home-b", held: true)),
        LmFixtures.Lm("full", 2, true, false, LmFixtures.Seat(1, "home-a"), LmFixtures.Seat(2, "home-c")),
        LmFixtures.Lm("iso", 8, false, false, LmFixtures.Seat(3, "home-z")),
        LmFixtures.Lm("mine", 4, true, false, LmFixtures.Seat(6, "me")),
    };

    [Fact] public void TakenSeat_IsRefused() => Assert.Equal("SeatTaken", PickRules.Decide(Lms, "main", 1, null, false).Status);
    [Fact] public void HeldSeat_IsRefused() => Assert.Equal("SeatHeld", PickRules.Decide(Lms, "main", 2, null, false).Status);
    [Fact] public void FreeSeat_IsOk() => Assert.True(PickRules.Decide(Lms, "main", 3, null, false).Allowed);
    [Fact] public void NoSeat_IsOk() => Assert.True(PickRules.Decide(Lms, "main", null, null, false).Allowed);
    [Fact] public void FullLm_IsRefused() => Assert.Equal("LmFull", PickRules.Decide(Lms, "full", null, null, false).Status);
    [Fact] public void FullLm_FreeSeatNumber_IsRefused() => Assert.Equal("LmFull", PickRules.Decide(Lms, "full", 9, null, false).Status);
    [Fact] public void IsolatedLm_SeatUsedInAnotherHome_IsStillRefused() => Assert.Equal("SeatTaken", PickRules.Decide(Lms, "iso", 3, null, false).Status);
    [Fact] public void UnknownLm_IsNotFound() => Assert.Equal("NotFound", PickRules.Decide(Lms, "nope", null, null, false).Status);

    [Theory]
    [InlineData("Main")]
    [InlineData("a b")]
    [InlineData("")]
    public void BadLmId_IsInvalid(string id) => Assert.Equal("Invalid", PickRules.Decide(Lms, id, null, null, false).Status);

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    public void BadSeat_IsInvalid(int seat) => Assert.Equal("Invalid", PickRules.Decide(Lms, "main", seat, null, false).Status);

    [Fact]
    public void FullLm_IsOk_WhenYourCabIsAlreadyOnIt()
    {
        var lms = new List<HubLm> { LmFixtures.Lm("full", 2, true, false, LmFixtures.Seat(1, "me"), LmFixtures.Seat(2, "home-c")) };
        Assert.True(PickRules.Decide(lms, "full", null, "me", false).Allowed);
        Assert.True(PickRules.Decide(lms, "full", 1, "me", false).Allowed); // your own seat
    }

    [Fact]
    public void CabPlayingElsewhere_NeedsConfirm_ThenAppliesWhenIdle()
    {
        var first = PickRules.Decide(Lms, "main", 3, "me", false);
        Assert.Equal("CabPlaying", first.Status);
        Assert.Contains("stays", first.Message);
        var second = PickRules.Decide(Lms, "main", 3, "me", true);
        Assert.True(second.Allowed);
        Assert.True(second.ApplyWhenIdle);
    }

    [Fact]
    public void HeldOwnSeat_DoesNotCountAsPlaying()
    {
        var lms = new List<HubLm> { LmFixtures.Lm("a", 8, true, false, LmFixtures.Seat(1, "me", held: true)), LmFixtures.Lm("b") };
        var d = PickRules.Decide(lms, "b", null, "me", false);
        Assert.True(d.Allowed);
        Assert.False(d.ApplyWhenIdle);
    }

    [Fact]
    public void SameLm_WhileYourCabPlays_IsOk_WithoutConfirm() => Assert.True(PickRules.Decide(Lms, "mine", null, "me", false).Allowed);
}

public class LmDirectoryTests
{
    [Fact]
    public async Task Caches_ThenRefreshes()
    {
        var now = new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc);
        var src = new FakeHubSource { Lms = { LmFixtures.Lm("main") } };
        var dir = new LmDirectory(src, TimeSpan.FromSeconds(10), () => now);
        await dir.GetAsync(default);
        await dir.GetAsync(default);
        Assert.Equal(1, src.Calls);
        now = now.AddSeconds(3);
        await dir.GetAsync(default, TimeSpan.FromSeconds(2)); // a pick asks for fresher data
        Assert.Equal(2, src.Calls);
        now = now.AddSeconds(11);
        await dir.GetAsync(default);
        Assert.Equal(3, src.Calls);
    }

    [Fact]
    public async Task ConcurrentCallers_ShareOneFetch()
    {
        var src = new FakeHubSource { Lms = { LmFixtures.Lm("main") }, Delay = TimeSpan.FromMilliseconds(100) };
        var dir = new LmDirectory(src, TimeSpan.FromSeconds(10));
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => dir.GetAsync(default)));
        Assert.Equal(1, src.Calls);
    }

    [Fact]
    public async Task FailedRefresh_KeepsLastList_MarkedStale()
    {
        var now = DateTime.UtcNow;
        var src = new FakeHubSource { Lms = { LmFixtures.Lm("main") } };
        var dir = new LmDirectory(src, TimeSpan.FromSeconds(5), () => now);
        Assert.False((await dir.GetAsync(default)).Stale);
        src.Next = HubListResult.Fail(HubError.Timeout, "timeout");
        now = now.AddSeconds(6);
        var s = await dir.GetAsync(default);
        Assert.True(s.Ok);
        Assert.True(s.Stale);
        Assert.Single(s.Lms);
        Assert.Equal(HubError.Timeout, s.Error);
    }

    [Fact]
    public async Task NeverOk_IsNotOk()
    {
        var dir = new LmDirectory(new FakeHubSource { Next = HubListResult.Fail(HubError.Unreachable, "x") }, TimeSpan.FromSeconds(5));
        var s = await dir.GetAsync(default);
        Assert.False(s.Ok);
        Assert.Empty(s.Lms);
    }

    [Fact]
    public async Task PrivateLms_AreDropped()
    {
        var src = new FakeHubSource { Lms = { LmFixtures.Lm("main"), LmFixtures.Lm("secret") with { Private = true } } };
        var s = await new LmDirectory(src, TimeSpan.FromSeconds(5)).GetAsync(default);
        Assert.Equal("main", Assert.Single(s.Lms).Id);
    }
}

public sealed class LmPreferenceStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lmprefs-" + Guid.NewGuid().ToString("n"));

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Persists_ByOpaqueCardRef_WithoutCardSecrets()
    {
        Directory.CreateDirectory(_dir);
        var keyFile = Path.Combine(_dir, "key.txt");
        var file = Path.Combine(_dir, "prefs.json");
        var key = LmPreferenceStore.LoadOrCreateKey(keyFile);
        Assert.Equal(key, LmPreferenceStore.LoadOrCreateKey(keyFile)); // reused
        var s = new LmPreferenceStore(file, key);
        var cref = s.CardRef("12345678901234567890", "chip-abcdef");
        Assert.Equal(cref, s.CardRef("12345678901234567890", "chip-abcdef"));
        Assert.NotEqual(cref, s.CardRef("12345678901234567890", "chip-other"));
        Assert.Equal(32, cref.Length);
        s.Pair(cref, "home-a");
        s.SetPick(cref, "casual", "Casuals", 3, false, false);

        var text = File.ReadAllText(file);
        Assert.DoesNotContain("12345678901234567890", text);
        Assert.DoesNotContain("chip-abcdef", text);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyFile));
        }

        var again = new LmPreferenceStore(file, key).Get(cref)!;
        Assert.Equal("home-a", again.RelayName);
        Assert.Equal("casual", again.LmId);
        Assert.Equal(3, again.Seat);

        // A different server key gives different refs (the file alone can't be matched to cards).
        Assert.NotEqual(cref, new LmPreferenceStore(null, new byte[32]).CardRef("12345678901234567890", "chip-abcdef"));
    }

    [Fact]
    public void Clear_KeepsPairing_DropsPick()
    {
        var s = new LmPreferenceStore(null, new byte[32]);
        s.Pair("c1", "home-a");
        s.SetPick("c1", "main", "Main", null, false, true);
        var p = s.ClearPick("c1")!;
        Assert.Null(p.LmId);
        Assert.False(p.ApplyWhenIdle);
        Assert.Equal("home-a", p.RelayName);
        s.SetPick("c2", "main", "Main", null, false, false);
        s.ClearPick("c2");
        Assert.Null(s.Get("c2"));
    }

    [Fact]
    public void CodeLimiter_AllowsFive_PerTenMinutes()
    {
        var now = DateTime.UtcNow;
        var l = new PrivateCodeLimiter { UtcNow = () => now };
        for (var i = 0; i < 5; i++) Assert.True(l.TryAcquire("c"));
        Assert.False(l.TryAcquire("c"));
        Assert.True(l.TryAcquire("other"));
        now = now.AddMinutes(10);
        Assert.True(l.TryAcquire("c"));
    }
}

public sealed class LmBrowserUiServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ServerDbContext _db;
    private readonly FakeHubSource _src = new();
    private readonly LmPreferenceStore _prefs = new(null, new byte[32]);
    private readonly LmBrowserUiService _svc;
    private readonly CardServerConfig _cfg = new();

    public LmBrowserUiServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _db = new ServerDbContext(new DbContextOptionsBuilder<ServerDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
        _cfg.LmBrowser.Enabled = true;
        _cfg.LmBrowser.PickFreshSeconds = 0;
        _src.Lms = new()
        {
            LmFixtures.Lm("main", 16, true, true, LmFixtures.Seat(1, "alice-house"), LmFixtures.Seat(2, "bobs-place", held: true)),
            LmFixtures.Lm("casual", 2, true, false, LmFixtures.Seat(1, "carol-home"), LmFixtures.Seat(2, "dave-home")),
        };
        _src.Private["friends"] = ("S3cretCode", LmFixtures.Lm("friends", 4, true));
        _svc = new LmBrowserUiService(_db, new LmDirectory(_src, TimeSpan.FromSeconds(10)), _prefs, new PrivateCodeLimiter(),
            Options.Create(_cfg), NullLogger<LmBrowserUiService>.Instance);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private (string ac, string chip) NewCard(string key)
    {
        var card = new CardProfile
        {
            AccessCode = "5" + key.PadLeft(19, '0'), ChipId = "CHIP" + key.PadLeft(12, '0'), SessionId = key, UserName = key.ToUpperInvariant(),
            IsNewCard = false, DistinctTeamFormationToken = Guid.NewGuid().ToString("n")[..16],
        };
        _db.CardProfiles.Add(card);
        _db.SaveChangesAsync().GetAwaiter().GetResult();
        return (card.AccessCode, card.ChipId);
    }

    private static void AssertClean(object reply, params string[] secrets)
    {
        var json = JsonSerializer.Serialize(reply);
        foreach (var s in secrets) Assert.DoesNotContain(s, json);
        Assert.DoesNotMatch(@"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b", json);
        foreach (var raw in new[] { "alice-house", "bobs-place", "carol-home", "dave-home", "reconnecting", "webui-list" })
            Assert.DoesNotContain(raw, json);
    }

    [Fact]
    public async Task PublicList_IsMasked_AndHasNoYou()
    {
        var r = await _svc.PublicList(default);
        Assert.True(r.Success);
        Assert.Equal(2, r.Lms.Count);
        Assert.Null(r.You);
        Assert.DoesNotContain(r.Lms.SelectMany(l => l.Seats), s => s.State == "Yours");
        AssertClean(r);
    }

    [Fact]
    public async Task BadCard_IsRejected_Everywhere()
    {
        var bad = new LmMineRequest { AccessCode = "x", ChipId = "y" };
        Assert.Equal("Invalid", (await _svc.Mine(bad, default)).Status);
        Assert.Equal("Invalid", (await _svc.Prefer(new LmPickRequest { AccessCode = "x", ChipId = "y", LmId = "main" }, default)).Status);
        Assert.Equal("Invalid", _svc.Pair(new LmPairRequest { AccessCode = "x", ChipId = "y", RelayName = "home" }).Status);
        Assert.Equal(0, _prefs.Count);
    }

    [Fact]
    public async Task Pair_ThenPick_LauncherReadsItBack_AndSeesYou()
    {
        var (ac, chip) = NewCard("a");
        var pair = _svc.Pair(new LmPairRequest { AccessCode = ac, ChipId = chip, RelayName = "alice-house" });
        Assert.True(pair.Success);
        Assert.Null(pair.LmId);

        var mine = await _svc.Mine(new LmMineRequest { AccessCode = ac, ChipId = chip }, default);
        Assert.True(mine.You!.Paired);
        Assert.Equal("alice-house", mine.You.RelayName); // your own name, only to you
        Assert.Equal("main", mine.You.PlayingLmId);
        Assert.Equal(new[] { 1 }, mine.You.PlayingSeats);
        Assert.Equal("Yours", mine.Lms[0].Seats[0].State);

        var pick = await _svc.Prefer(new LmPickRequest { AccessCode = ac, ChipId = chip, LmId = "main", Seat = 3 }, default);
        Assert.True(pick.Success, pick.Message);
        var back = _svc.Pair(new LmPairRequest { AccessCode = ac, ChipId = chip, RelayName = "alice-house" });
        Assert.Equal("main", back.LmId);
        Assert.Equal(3, back.Seat);
        Assert.False(back.IsPrivate);
        AssertClean(back, ac, chip);
    }

    [Fact]
    public async Task SeatProtection_TakenHeldFull_AreRefused_AndNothingIsSaved()
    {
        var (ac, chip) = NewCard("b");
        Assert.Equal("SeatTaken", (await _svc.Prefer(new LmPickRequest { AccessCode = ac, ChipId = chip, LmId = "main", Seat = 1 }, default)).Status);
        Assert.Equal("SeatHeld", (await _svc.Prefer(new LmPickRequest { AccessCode = ac, ChipId = chip, LmId = "main", Seat = 2 }, default)).Status);
        Assert.Equal("LmFull", (await _svc.Prefer(new LmPickRequest { AccessCode = ac, ChipId = chip, LmId = "casual" }, default)).Status);
        Assert.Equal("NotFound", (await _svc.Prefer(new LmPickRequest { AccessCode = ac, ChipId = chip, LmId = "gone" }, default)).Status);
        Assert.Null(_prefs.Get(_prefs.CardRef(ac, chip)));
    }

    [Fact]
    public async Task Pick_UsesFreshData_SeatTakenSinceTheLastList_IsRefused()
    {
        var (ac, chip) = NewCard("c");
        await _svc.PublicList(default); // cached list: seat 5 free
        _src.Lms[0] = _src.Lms[0] with { Seats = _src.Lms[0].SeatList.Append(LmFixtures.Seat(5, "erin-home")).ToList() };
        var r = await _svc.Prefer(new LmPickRequest { AccessCode = ac, ChipId = chip, LmId = "main", Seat = 5 }, default);
        Assert.Equal("SeatTaken", r.Status);
    }

    [Fact]
    public async Task CabPlaying_NeedsConfirm_AndThenWaitsUntilIdle()
    {
        var (ac, chip) = NewCard("d");
        _svc.Pair(new LmPairRequest { AccessCode = ac, ChipId = chip, RelayName = "carol-home" }); // seated on 'casual'
        var r = await _svc.Prefer(new LmPickRequest { AccessCode = ac, ChipId = chip, LmId = "main" }, default);
        Assert.Equal("CabPlaying", r.Status);
        Assert.Null(_prefs.Get(_prefs.CardRef(ac, chip))!.LmId);
        var ok = await _svc.Prefer(new LmPickRequest { AccessCode = ac, ChipId = chip, LmId = "main", ConfirmMove = true }, default);
        Assert.True(ok.Success);
        Assert.True(ok.You!.ApplyWhenIdle);
        Assert.True(_svc.Pair(new LmPairRequest { AccessCode = ac, ChipId = chip, RelayName = "carol-home" }).ApplyWhenIdle);
    }

    [Fact]
    public async Task HubDown_RefusesPicks_ButShowsTheLastList()
    {
        var (ac, chip) = NewCard("e");
        await _svc.PublicList(default);
        _src.Next = HubListResult.Fail(HubError.Unreachable, "unreachable");
        var r = await _svc.Prefer(new LmPickRequest { AccessCode = ac, ChipId = chip, LmId = "main", Seat = 4 }, default);
        Assert.Equal("HubDown", r.Status);
        Assert.Null(_prefs.Get(_prefs.CardRef(ac, chip)));
    }

    [Fact]
    public async Task PrivateLm_WrongCode_Refused_RightCode_Saved_CodeNeverEchoed()
    {
        var (ac, chip) = NewCard("f");
        var wrong = await _svc.Prefer(new LmPickRequest { AccessCode = ac, ChipId = chip, LmId = "friends", JoinCode = "nope" }, default);
        Assert.Equal("WrongCode", wrong.Status);
        var ok = await _svc.Prefer(new LmPickRequest { AccessCode = ac, ChipId = chip, LmId = "friends", JoinCode = "S3cretCode", Seat = 2 }, default);
        Assert.True(ok.Success, ok.Message);
        Assert.True(ok.You!.PickIsPrivate);
        AssertClean(ok, "S3cretCode", ac, chip);

        var mine = await _svc.Mine(new LmMineRequest { AccessCode = ac, ChipId = chip }, default);
        Assert.True(mine.Lms[0].IsPrivate);
        Assert.Equal("friends", mine.Lms[0].Id);
        AssertClean(mine, "S3cretCode", ac, chip);

        var pub = await _svc.PublicList(default);
        Assert.DoesNotContain(pub.Lms, l => l.Id == "friends");
        var pair = _svc.Pair(new LmPairRequest { AccessCode = ac, ChipId = chip, RelayName = "frank" });
        Assert.True(pair.IsPrivate);
        AssertClean(pair, "S3cretCode");
    }

    [Fact]
    public async Task PrivateLm_Guessing_IsRateLimited()
    {
        var (ac, chip) = NewCard("g");
        for (var i = 0; i < 5; i++)
            Assert.Equal("WrongCode", (await _svc.Prefer(new LmPickRequest { AccessCode = ac, ChipId = chip, LmId = "friends", JoinCode = "g" + i }, default)).Status);
        var sixth = await _svc.Prefer(new LmPickRequest { AccessCode = ac, ChipId = chip, LmId = "friends", JoinCode = "S3cretCode" }, default);
        Assert.False(sixth.Success);
        Assert.Equal(5, _src.PrivateCalls);
    }

    [Fact]
    public async Task PrivateOff_Refuses()
    {
        _cfg.LmBrowser.AllowPrivate = false;
        var (ac, chip) = NewCard("h");
        Assert.Equal("PrivateOff", (await _svc.Prefer(new LmPickRequest { AccessCode = ac, ChipId = chip, LmId = "friends", JoinCode = "S3cretCode" }, default)).Status);
        Assert.Equal(0, _src.PrivateCalls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("way-too-long-relay-name-0123456789")]
    [InlineData("bad/slash")]
    public void Pair_BadRelayName_IsInvalid(string name)
    {
        var (ac, chip) = NewCard("i" + Guid.NewGuid().ToString("n")[..8]);
        Assert.Equal("Invalid", _svc.Pair(new LmPairRequest { AccessCode = ac, ChipId = chip, RelayName = name }).Status);
    }

    [Fact]
    public async Task Clear_DropsPick()
    {
        var (ac, chip) = NewCard("j");
        await _svc.Prefer(new LmPickRequest { AccessCode = ac, ChipId = chip, LmId = "main" }, default);
        var c = await _svc.Clear(new LmClearRequest { AccessCode = ac, ChipId = chip }, default);
        Assert.Equal("Cleared", c.Status);
        Assert.Null(c.You!.PickLmId);
    }
}

public class ServerBrowserTests
{
    private sealed class Handler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Reply { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(Reply(request));
        }
    }

    [Theory]
    [InlineData("http://203.0.113.5:28090/match", "http://203.0.113.5:28090/status")]
    [InlineData("203.0.113.5:28090", "http://203.0.113.5:28090/status")]
    [InlineData("https://mm.example.org", "https://mm.example.org/status")]
    [InlineData("http://[2001:db8::1]:28090/status", "http://[2001:db8::1]:28090/status")]
    public void StatusUri_Normalizes(string input, string expected) => Assert.Equal(expected, ServerBrowserService.StatusUri(input)!.ToString());

    [Theory]
    [InlineData("")]
    [InlineData("ftp://x")]
    public void StatusUri_RejectsJunk(string input) => Assert.Null(ServerBrowserService.StatusUri(input));

    [Theory]
    [InlineData("LA (Los Angeles)", "LA")]
    [InlineData("EU (Europe)", "EU")]
    [InlineData("Classic", "\u2014")]
    [InlineData("Home LAN", "LAN")]
    public void Region_SameRulesAsTheLauncher(string name, string code) => Assert.Equal(code, ServerBrowserService.Region(name).code);

    [Fact]
    public void Targets_MarkInUse_AndAddTheConfiguredMatchmaker()
    {
        var cfg = new ServerBrowserConfigurations { Servers = { new() { Name = "LA", Url = "http://203.0.113.5:28090" }, new() { Name = "EU", Url = "" } } };
        var t = ServerBrowserService.BuildTargets(cfg, "http://203.0.113.5:28090/match");
        Assert.Equal(2, t.Count);
        Assert.True(t[0].InUse);
        Assert.Null(t[1].StatusUri);
        var t2 = ServerBrowserService.BuildTargets(cfg, "http://198.51.100.7:28090/match");
        Assert.Equal(3, t2.Count);
        Assert.True(t2[0].InUse);
        Assert.Equal("This server's matchmaker", t2[0].Name);
    }

    [Fact]
    public async Task Probe_OnlineOfflineRateLimitedNoStatus_AndNoHostsInReply()
    {
        var h = new Handler
        {
            Reply = req => req.RequestUri!.Host switch
            {
                "203.0.113.5" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"service\":\"exvs2-matchmaking\",\"version\":\"0.6.0\",\"online\":12,\"searching\":3,\"inMatch\":8,\"matches\":40,\"updatedAt\":\"2026-11-18T12:00:00Z\",\"cacheSeconds\":5}"),
                },
                "203.0.113.6" => new HttpResponseMessage((HttpStatusCode)429),
                "203.0.113.7" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>old server</html>") },
                _ => throw new HttpRequestException("refused"),
            },
        };
        var cfg = new ServerBrowserConfigurations
        {
            Servers =
            {
                new() { Name = "LA (Los Angeles)", Url = "http://203.0.113.5:28090" },
                new() { Name = "Busy", Url = "http://203.0.113.6:28090" },
                new() { Name = "Old", Url = "http://203.0.113.7:28090" },
                new() { Name = "EU (Europe)", Url = "http://203.0.113.8:28090" },
                new() { Name = "Blank", Url = "" },
            },
        };
        var svc = new ServerBrowserService(new HttpClient(h), cfg, "http://203.0.113.5:28090/match");
        var r = await svc.GetAsync(default);
        Assert.Equal(5, r.Servers.Count);
        var la = r.Servers[0];
        Assert.Equal("Online", la.Reachability);
        Assert.Equal(12, la.Online);
        Assert.Equal(3, la.Searching);
        Assert.Equal(8, la.InMatch);
        Assert.Equal(40, la.Matches);
        Assert.Equal("0.6.0", la.Version);
        Assert.True(la.InUse);
        Assert.Equal("LA", la.RegionCode);
        Assert.True(la.SignalBars > 0);
        Assert.True(r.Servers[1].RateLimited);
        Assert.Equal("Unknown", r.Servers[2].Reachability);
        Assert.Equal("Offline", r.Servers[3].Reachability);
        Assert.Equal("NoAddress", r.Servers[4].Reachability);
        var json = JsonSerializer.Serialize(r);
        Assert.DoesNotContain("203.0.113", json);
        Assert.DoesNotContain("28090", json);

        await svc.GetAsync(default); // cached
        Assert.Equal(4, h.Calls);
    }
}

public sealed class CliLmHubSourceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lmcli-" + Guid.NewGuid().ToString("n"));

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private string FakeRelay(string body)
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "fake-relay.sh");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(_dir, "relay.token"), "tok");
        return path;
    }

    [Fact]
    public async Task List_RunsTheRelayCli_WithJson()
    {
        if (OperatingSystem.IsWindows()) return;
        var line = LmFixtures.Json(LmFixtures.Lm("main", 8, true, true, LmFixtures.Seat(1, "home-a")));
        var prog = FakeRelay($"echo \"$@\" > \"$(dirname \"$0\")/args.txt\"\necho 'banner line'\necho '{line}'");
        var src = new CliLmHubSource(prog, "hub.example.org:48100", Path.Combine(_dir, "relay.token"), "webui-list", TimeSpan.FromSeconds(10));
        var r = await src.ListAsync(default);
        Assert.True(r.Ok, r.Message);
        Assert.Equal("main", Assert.Single(r.Lms).Id);
        var args = File.ReadAllText(Path.Combine(_dir, "args.txt")).Trim();
        Assert.Equal($"relay list-lms --hub hub.example.org:48100 --token-file {Path.Combine(_dir, "relay.token")} --relay-id webui-list --json", args);
    }

    [Fact]
    public async Task Private_PassesTheCodeInATempFile_ThenDeletesIt()
    {
        if (OperatingSystem.IsWindows()) return;
        var line = LmFixtures.Json(LmFixtures.Lm("friends", 4));
        // Prints the LM only when the code file holds the right code; records the code file path.
        var prog = FakeRelay("while [ $# -gt 0 ]; do if [ \"$1\" = --lm-code-file ]; then f=\"$2\"; fi; shift; done\n" +
                             "echo \"$f\" > \"" + Path.Combine(_dir, "codefile.txt") + "\"\n" +
                             "if [ \"$(cat \"$f\")\" = right ]; then echo '" + line + "'; else echo '{\"v\":1,\"ok\":true,\"relayId\":\"x\",\"lms\":[]}'; fi");
        var src = new CliLmHubSource(prog, "hub:1", Path.Combine(_dir, "relay.token"), "webui-list", TimeSpan.FromSeconds(10));
        var ok = await src.CheckPrivateAsync("friends", "right", default);
        Assert.True(Assert.Single(ok.Lms).Private);
        var codeFile = File.ReadAllText(Path.Combine(_dir, "codefile.txt")).Trim();
        Assert.False(File.Exists(codeFile));
        var bad = await src.CheckPrivateAsync("friends", "wrong", default);
        Assert.True(bad.Ok);
        Assert.Empty(bad.Lms);
    }

    [Fact]
    public async Task Timeout_KillsOnlyThatProcess()
    {
        if (OperatingSystem.IsWindows()) return;
        var prog = FakeRelay("echo $$ > \"$(dirname \"$0\")/pid.txt\"\nexec sleep 30");
        var src = new CliLmHubSource(prog, "hub:1", Path.Combine(_dir, "relay.token"), "webui-list", TimeSpan.FromSeconds(1));
        var r = await src.ListAsync(default);
        Assert.Equal(HubError.Timeout, r.Error);
        var pid = int.Parse(File.ReadAllText(Path.Combine(_dir, "pid.txt")).Trim());
        await Task.Delay(200);
        Assert.False(Directory.Exists($"/proc/{pid}") && !File.ReadAllText($"/proc/{pid}/stat").Contains(") Z "));
    }

    [Fact]
    public async Task Misconfigured_SaysSo_WithoutStartingAnything()
    {
        var r = await new CliLmHubSource("", "", "", "x", TimeSpan.FromSeconds(1)).ListAsync(default);
        Assert.Equal(HubError.NotConfigured, r.Error);
        var r2 = await new CliLmHubSource("/nonexistent/relay", "hub:1", "/nonexistent/token", "x", TimeSpan.FromSeconds(1)).ListAsync(default);
        Assert.Equal(HubError.ProgramMissing, r2.Error);
    }
}
