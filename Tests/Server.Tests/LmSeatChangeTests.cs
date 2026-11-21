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
using Xunit;

namespace Server.Tests;

/// <summary>exvs2-lobbies 2026-11-18: web seat change (your relay sets your cab's TERMINAL No.) and pairing by pair code.</summary>
public sealed class FakeSeatControl : ISeatControl
{
    public bool Available { get; set; } = true;
    public string RelayCode { get; set; } = "K7M2Q9XD";
    public bool Allow { get; set; } = true;
    public bool Online { get; set; } = true;
    public int CabSeat { get; set; } = 3;
    public string RelayLm { get; set; } = "main";
    public SeatControlReply? NextSet { get; set; }
    public List<(string Op, string Relay, string? Lm, int? Seat, string? Code)> Calls { get; } = new();

    private SeatControlReply? Common(string relay, string? code)
    {
        if (!Online) return new(false, "RelayOffline", "offline");
        if (Allow && code != RelayCode) return new(false, "PairCodeWrong", "wrong", RelayLm, true, false);
        return null;
    }

    public Task<SeatControlReply> StatusAsync(string relay, string? pairCode, CancellationToken ct)
    {
        Calls.Add(("status", relay, null, null, pairCode));
        return Task.FromResult(Common(relay, pairCode) ?? (Allow
            ? new SeatControlReply(true, "Status", null, RelayLm, true, true, CabSeat, false)
            : new SeatControlReply(true, "Status", "off", RelayLm, false, false)));
    }

    public Task<SeatControlReply> SetAsync(string relay, string lmId, int seat, string? pairCode, CancellationToken ct)
    {
        Calls.Add(("set", relay, lmId, seat, pairCode));
        if (Common(relay, pairCode) is { } c) return Task.FromResult(c);
        if (!Allow) return Task.FromResult(new SeatControlReply(false, "SeatChangeOff", "off", RelayLm, false, true));
        if (NextSet is { } n) return Task.FromResult(n);
        CabSeat = seat;
        return Task.FromResult(new SeatControlReply(true, "Ok", $"terminal number 3 -> {seat}", RelayLm, true, true, seat, false, 120));
    }
}

public sealed class LmSeatChangeServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ServerDbContext _db;
    private readonly FakeHubSource _src = new();
    private readonly LmPreferenceStore _prefs = new(null, new byte[32]);
    private readonly FakeSeatControl _seat = new();
    private readonly CardServerConfig _cfg = new();
    private readonly LmBrowserUiService _svc;

    public LmSeatChangeServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _db = new ServerDbContext(new DbContextOptionsBuilder<ServerDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
        _cfg.LmBrowser.Enabled = true;
        _src.Lms = new() { LmFixtures.Lm("main", 16, true, true, LmFixtures.Seat(1, "alice-house")) };
        _svc = new LmBrowserUiService(_db, new LmDirectory(_src, TimeSpan.FromSeconds(10)), _prefs, new PrivateCodeLimiter(),
            Options.Create(_cfg), NullLogger<LmBrowserUiService>.Instance, _seat);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); }

    private (string ac, string chip) NewCard(string key)
    {
        var card = new CardProfile
        {
            AccessCode = "7" + key.PadLeft(19, '0'), ChipId = "SEAT" + key.PadLeft(12, '0'), SessionId = key, UserName = key.ToUpperInvariant(),
            IsNewCard = false, DistinctTeamFormationToken = Guid.NewGuid().ToString("n")[..16],
        };
        _db.CardProfiles.Add(card);
        _db.SaveChangesAsync().GetAwaiter().GetResult();
        return (card.AccessCode, card.ChipId);
    }

    private LmSeatRequest Seat((string ac, string chip) c, int seat, string lm = "main") => new() { AccessCode = c.ac, ChipId = c.chip, LmId = lm, Seat = seat };

    private async Task<(string ac, string chip)> Paired(string key, string relay = "my-home")
    {
        var c = NewCard(key);
        var r = await _svc.PairWeb(new LmWebPairRequest { AccessCode = c.ac, ChipId = c.chip, RelayName = relay, PairCode = "k7m2-q9xd" }, default);
        Assert.True(r.Success, r.Message);
        return c;
    }

    [Fact]
    public async Task PairWeb_ChecksTheCodeWithTheRelay_SavesNormalized_NeverEchoesIt()
    {
        var c = NewCard("p1");
        var bad = await _svc.PairWeb(new LmWebPairRequest { AccessCode = c.ac, ChipId = c.chip, RelayName = "my-home", PairCode = "AAAA-BBBB" }, default);
        Assert.Equal("PairCodeWrong", bad.Status);
        Assert.Null(_prefs.Get(_prefs.CardRef(c.ac, c.chip)));

        var ok = await _svc.PairWeb(new LmWebPairRequest { AccessCode = c.ac, ChipId = c.chip, RelayName = "my-home", PairCode = "k7m2-q9xd" }, default);
        Assert.True(ok.Success, ok.Message);
        Assert.Equal("On", ok.You!.SeatChange);
        Assert.Equal(3, ok.You.CabSeat);
        var saved = _prefs.Get(_prefs.CardRef(c.ac, c.chip))!;
        Assert.Equal("my-home", saved.RelayName);
        Assert.Equal("K7M2Q9XD", saved.SeatCode);
        var json = JsonSerializer.Serialize(ok) + JsonSerializer.Serialize(bad);
        Assert.DoesNotContain("K7M2", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(c.ac, json);
    }

    [Theory]
    [InlineData("offline", "RelayOffline")]
    [InlineData("off", "SeatChangeOff")]
    [InlineData("badname", "Invalid")]
    [InlineData("badcode", "Invalid")]
    [InlineData("unavailable", "Unavailable")]
    public async Task PairWeb_Refusals_SaveNothing(string what, string status)
    {
        var c = NewCard("p2" + what);
        if (what == "offline") _seat.Online = false;
        if (what == "off") _seat.Allow = false;
        if (what == "unavailable") _seat.Available = false;
        var r = await _svc.PairWeb(new LmWebPairRequest
        {
            AccessCode = c.ac, ChipId = c.chip, RelayName = what == "badname" ? "bad name!" : "my-home", PairCode = what == "badcode" ? "12" : "K7M2Q9XD",
        }, default);
        Assert.Equal(status, r.Status);
        Assert.Null(_prefs.Get(_prefs.CardRef(c.ac, c.chip)));
    }

    [Fact]
    public async Task SetSeat_Ok_SendsRelayLmSeatAndCode_MessageSaysBoot()
    {
        var c = await Paired("s1");
        var r = await _svc.SetSeat(Seat(c, 15), default);
        Assert.True(r.Success, r.Message);
        Assert.Equal("Seat 15 set. Boot your cab. The seat is kept for you for 120 s.", r.Message);
        Assert.Equal(120, r.HoldSeconds);
        Assert.Contains(("set", "my-home", "main", (int?)15, (string?)"K7M2Q9XD"), _seat.Calls);
        Assert.Equal(15, r.You!.CabSeat);
        Assert.DoesNotContain("K7M2", JsonSerializer.Serialize(r));
    }

    [Theory]
    [InlineData("CabRunning", "Close your cab first.")]
    [InlineData("SeatChangeOff", "Seat change is off in your relay. Set your cab to seat 15 in the test menu (TERMINAL No.).")]
    [InlineData("SeatTaken", "Seat 15 is taken. Pick a free one.")]
    [InlineData("SeatHeld", "Seat 15 is held for someone whose cab may come back. Pick a free one.")]
    [InlineData("RelayOffline", "Your relay isn't connected to the hub.")]
    [InlineData("WrongLm", "Your relay is on LM 'main'. Click a seat there.")]
    public async Task SetSeat_RelayOrHubRefusal_IsExplained(string status, string message)
    {
        var c = await Paired("s2" + status);
        _seat.NextSet = new SeatControlReply(false, status, "x", "main");
        var r = await _svc.SetSeat(Seat(c, 15), default);
        Assert.False(r.Success);
        Assert.Equal(status, r.Status);
        Assert.Equal(message, r.Message);
    }

    [Fact]
    public async Task SetSeat_NotPaired_NeedCode_Unavailable_BadInput_NeverCallTheHub()
    {
        var c = NewCard("s3");
        Assert.Equal("NotPaired", (await _svc.SetSeat(Seat(c, 4), default)).Status);
        _svc.Pair(new LmPairRequest { AccessCode = c.ac, ChipId = c.chip, RelayName = "my-home" }); // launcher pairing without a code
        var need = await _svc.SetSeat(Seat(c, 4), default);
        Assert.Equal("NeedCode", need.Status);
        Assert.Contains("seat 4 in the test menu", need.Message);
        Assert.Equal("Invalid", (await _svc.SetSeat(Seat(c, 17), default)).Status);
        Assert.Equal("Invalid", (await _svc.SetSeat(new LmSeatRequest { AccessCode = "x", ChipId = "y", LmId = "main", Seat = 4 }, default)).Status);
        _seat.Available = false;
        var un = await _svc.SetSeat(Seat(c, 4), default);
        Assert.Equal("Unavailable", un.Status);
        Assert.Equal("Set your cab to seat 4 in the test menu (TERMINAL No.).", un.Message);
        Assert.DoesNotContain(_seat.Calls, x => x.Op == "set");
    }

    [Fact]
    public async Task SetSeat_IsRateLimitedPerCard()
    {
        var c = await Paired("s4");
        var statuses = new List<string>();
        for (var i = 0; i < 12; i++) statuses.Add((await _svc.SetSeat(Seat(c, 5 + (i % 3)), default)).Status);
        Assert.Equal(10, statuses.Count(s => s == "Ok"));
        Assert.Equal("Invalid", statuses[^1]);
    }

    [Fact]
    public async Task Mine_ReportsSeatChangeState()
    {
        var c = NewCard("m1");
        var mine = new LmMineRequest { AccessCode = c.ac, ChipId = c.chip };
        Assert.Equal("NotPaired", (await _svc.Mine(mine, default)).You!.SeatChange);
        _svc.Pair(new LmPairRequest { AccessCode = c.ac, ChipId = c.chip, RelayName = "my-home" });
        Assert.Equal("NeedCode", (await _svc.Mine(mine, default)).You!.SeatChange);
        _svc.Pair(new LmPairRequest { AccessCode = c.ac, ChipId = c.chip, RelayName = "my-home", SeatCode = "k7m2q9xd" }); // launcher read the code file
        var on = (await _svc.Mine(mine, default)).You!;
        Assert.Equal("On", on.SeatChange);
        Assert.Equal(3, on.CabSeat);
        Assert.Equal("main", on.RelayLmId);
        _seat.RelayCode = "NEWCODE9";
        Assert.Equal("PairCodeWrong", (await _svc.Mine(mine, default)).You!.SeatChange);
        _seat.Allow = false;
        var off = (await _svc.Mine(mine, default)).You!;
        Assert.Equal("Off", off.SeatChange);
        Assert.Null(off.CabSeat);
        _seat.Online = false;
        Assert.Equal("RelayOffline", (await _svc.Mine(mine, default)).You!.SeatChange);
        _seat.Available = false;
        Assert.Equal("Unavailable", (await _svc.Mine(mine, default)).You!.SeatChange);
    }

    [Fact]
    public void Pair_DifferentRelayName_ForgetsTheCode_SameNameKeepsIt()
    {
        var store = new LmPreferenceStore(null, new byte[32]);
        store.Pair("card", "home-a", "CODE1234");
        Assert.Equal("CODE1234", store.Pair("card", "home-a").SeatCode);
        Assert.Null(store.Pair("card", "home-b").SeatCode);
    }
}

public class ReservedSeatTests
{
    [Fact]
    public void ReservedSeat_IsHeld_ForOthers_AndYoursForTheRelay()
    {
        var s = new HubSeat(15, "my-home" + HubSeat.ReservedSuffix, LmFixtures.Since);
        Assert.True(s.IsHeld);
        Assert.True(s.IsReserved);
        Assert.Equal("my-home", s.RelayName);
        var lm = LmFixtures.Lm("main", 16, true, true, s);
        Assert.Equal(SeatState.Held, SeatRules.StateOf(lm, 15, "other", out _));
        Assert.Equal(SeatState.Yours, SeatRules.StateOf(lm, 15, "my-home", out _));
        var item = SeatRules.ToItem(lm, null, null);
        Assert.DoesNotContain("reserved", JsonSerializer.Serialize(item));
        Assert.False(item.Seats[14].CanPick);
    }

    [Fact]
    public void Reply_Parses_CliLines()
    {
        var ok = SeatControlReply.Parse("{\"v\":1,\"ok\":true,\"status\":\"Ok\",\"message\":\"terminal number 3 -\\u003E 15\",\"relayLm\":\"main\",\"allow\":true,\"configured\":true,\"cabSeat\":15,\"cabRunning\":false,\"holdSeconds\":120}");
        Assert.True(ok.Ok);
        Assert.Equal(15, ok.CabSeat);
        Assert.Equal(120, ok.HoldSeconds);
        Assert.Equal(HubError.None, ok.Error);
        Assert.Equal(HubError.Auth, SeatControlReply.Parse("{\"v\":1,\"ok\":false,\"error\":\"auth\",\"message\":\"x\"}").Error);
        Assert.Equal(HubError.BadOutput, SeatControlReply.Parse("Unknown command").Error);
        Assert.Equal(HubError.BadOutput, SeatControlReply.Parse("{\"v\":1,\"ok\":true,\"relayId\":\"x\",\"lms\":[]}").Error);
    }
}

public sealed class CliSeatControlTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "seatcli-" + Guid.NewGuid().ToString("n"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private string FakeRelay(string json)
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "fake-relay.sh");
        // Records the args and the pair-code file's content (if any), then prints the JSON line.
        File.WriteAllText(path, "#!/bin/sh\nd=\"$(dirname \"$0\")\"\necho \"$@\" >> \"$d/args.txt\"\nprev=''\nfor a in \"$@\"; do if [ \"$prev\" = '--pair-code-file' ]; then cat \"$a\" > \"$d/code.txt\"; echo \"$a\" > \"$d/codefile.txt\"; fi; prev=\"$a\"; done\necho '" + json + "'\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(_dir, "control.token"), "tok");
        return path;
    }

    [Fact]
    public async Task Set_PassesTheCodeInATempFile_NotOnTheCommandLine_AndDeletesIt()
    {
        if (OperatingSystem.IsWindows()) return;
        var prog = FakeRelay("{\"v\":1,\"ok\":true,\"status\":\"Ok\",\"message\":\"m\",\"relayLm\":\"main\",\"cabSeat\":15,\"holdSeconds\":120}");
        var c = new CliSeatControl(prog, "hub.example.org:48100", Path.Combine(_dir, "control.token"), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));
        Assert.True(c.Available);
        var r = await c.SetAsync("my-home", "main", 15, "K7M2Q9XD", default);
        Assert.True(r.Ok);
        var args = File.ReadAllText(Path.Combine(_dir, "args.txt")).Trim();
        Assert.StartsWith($"relay seat-control --hub hub.example.org:48100 --control-token-file {Path.Combine(_dir, "control.token")} --target my-home --lm main --set 15 --pair-code-file ", args);
        Assert.EndsWith(" --json", args);
        Assert.DoesNotContain("K7M2Q9XD", args);
        Assert.Equal("K7M2Q9XD", File.ReadAllText(Path.Combine(_dir, "code.txt")));
        Assert.False(File.Exists(File.ReadAllText(Path.Combine(_dir, "codefile.txt")).Trim()));
    }

    [Fact]
    public async Task Status_IsCached_SetClearsTheCache()
    {
        if (OperatingSystem.IsWindows()) return;
        var prog = FakeRelay("{\"v\":1,\"ok\":true,\"status\":\"Status\",\"relayLm\":\"main\",\"allow\":true,\"configured\":true,\"cabSeat\":3}");
        var c = new CliSeatControl(prog, "hub:1", Path.Combine(_dir, "control.token"), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));
        Assert.Equal(3, (await c.StatusAsync("my-home", "K7M2Q9XD", default)).CabSeat);
        await c.StatusAsync("my-home", "K7M2Q9XD", default);
        Assert.Single(File.ReadAllLines(Path.Combine(_dir, "args.txt")));
        await c.SetAsync("my-home", "main", 4, "K7M2Q9XD", default);
        await c.StatusAsync("my-home", "K7M2Q9XD", default);
        Assert.Equal(3, File.ReadAllLines(Path.Combine(_dir, "args.txt")).Length);
    }

    [Fact]
    public async Task NotAvailable_WithoutTokenFile_OrDisabled()
    {
        var c = new CliSeatControl("/nonexistent/relay", "hub:1", "/nonexistent/control.token", TimeSpan.FromSeconds(1), TimeSpan.Zero);
        Assert.False(c.Available);
        Assert.Equal(HubError.NotConfigured, (await c.SetAsync("a", "main", 2, null, default)).Error);
        Assert.IsType<DisabledSeatControl>(CliSeatControl.Create(new LmBrowserConfigurations { Enabled = true }));
        Assert.IsType<CliSeatControl>(CliSeatControl.Create(new LmBrowserConfigurations { Enabled = true, SeatControlTokenFile = "x" }));
    }
}
