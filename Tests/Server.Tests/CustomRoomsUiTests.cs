using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ServerInfinite.Handlers.UI.CustomRooms;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Cards.Battle;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;
using WebUIInfinite.Shared.Dto.Request;
using Xunit;

namespace Server.Tests;

/// <summary>exvs2-lobbies 2026-11-17: Rooms page backend (card auth, HH:mm times, class range on join, close).</summary>
public sealed class CustomRoomsUiTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 17, 17, 0, 0, DateTimeKind.Utc);
    private readonly SqliteConnection _connection;
    private readonly ServerDbContext _db;
    private readonly CustomRoomStore _store;
    private readonly CustomRoomsUiService _svc;
    private DateTime _now = T0;

    public CustomRoomsUiTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _db = new ServerDbContext(new DbContextOptionsBuilder<ServerDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
        _store = new CustomRoomStore { UtcNow = () => _now, Zone = TimeZoneInfo.Utc, DayResetHour = 5 };
        var cfg = new CardServerConfig();
        cfg.CustomRooms.Enabled = true;
        _svc = new CustomRoomsUiService(_db, new InProcessCustomRoomClient(_store), _store, Options.Create(cfg),
            NullLogger<CustomRoomsUiService>.Instance);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private (string ac, string chip, uint pilot) NewCard(string key, string name, uint soloClass = 0)
    {
        var card = new CardProfile
        {
            AccessCode = "test-" + key, ChipId = "test-" + key, SessionId = key, UserName = name, IsNewCard = false,
            DistinctTeamFormationToken = Guid.NewGuid().ToString("n")[..16],
        };
        _db.CardProfiles.Add(card);
        _db.SaveChangesAsync().GetAwaiter().GetResult();
        if (soloClass != 0)
        {
            _db.SoloClassMatchRecordDbSet.Add(new SoloClassMatchRecord { CardId = card.Id, ClassId = soloClass });
            _db.SaveChangesAsync().GetAwaiter().GetResult();
        }
        return (card.AccessCode, card.ChipId, PilotId.Wire(card.Id));
    }

    [Fact]
    public async Task BadCard_IsRejected()
    {
        var r = await _svc.List(new RoomsListRequest { AccessCode = "x", ChipId = "y" }, default);
        Assert.False(r.Success);
        Assert.False((await _svc.Create(new RoomCreateRequest { AccessCode = "x", ChipId = "y" }, default)).Success);
    }

    [Fact]
    public async Task Create_List_Join_Leave_Close()
    {
        var (ac, chip, owner) = NewCard("a", "OWNER");
        var (ac2, chip2, guest) = NewCard("b", "GUEST");
        var c = await _svc.Create(new RoomCreateRequest { AccessCode = ac, ChipId = chip, Name = "Night", MatchingType = 2, Start = "18:00", End = "21:30" }, default);
        Assert.True(c.Success, c.Message);
        Assert.Equal("18:00", c.Room!.Start);
        Assert.Equal("21:30", c.Room.End);
        Assert.Equal(0u, c.Room.RuleType); // web UI default: unit rule off
        var code = c.Room.Code;

        var j = await _svc.Join(new RoomCodeRequest { AccessCode = ac2, ChipId = chip2, Code = code.ToLowerInvariant() }, default);
        Assert.True(j.Success, j.Message);
        var list = await _svc.List(new RoomsListRequest { AccessCode = ac, ChipId = chip }, default);
        Assert.True(list.Success);
        var item = Assert.Single(list.Rooms);
        Assert.True(item.IsOwner);
        Assert.False(item.OpenNow); // 17:00 now, opens 18:00
        Assert.Equal(new[] { "OWNER", "GUEST" }, item.Members.Select(m => m.Name));
        Assert.Equal("05:00", list.DayEnd);

        Assert.Equal("NotOwner", (await _svc.Close(new RoomCodeRequest { AccessCode = ac2, ChipId = chip2, Code = code }, default)).Status);
        Assert.True((await _svc.Leave(new RoomCodeRequest { AccessCode = ac2, ChipId = chip2, Code = code }, default)).Success);
        Assert.True((await _svc.Close(new RoomCodeRequest { AccessCode = ac, ChipId = chip, Code = code }, default)).Success);
        Assert.Empty((await _svc.List(new RoomsListRequest { AccessCode = ac, ChipId = chip }, default)).Rooms);
    }

    [Fact]
    public async Task Join_EnforcesClassRange()
    {
        var (ac, chip, _) = NewCard("a", "OWNER", soloClass: 4);
        var (ac2, chip2, _) = NewCard("b", "PILOT", soloClass: 1);
        var c = await _svc.Create(new RoomCreateRequest { AccessCode = ac, ChipId = chip, ClassIdMin = 3, ClassIdMax = 4 }, default);
        Assert.True(c.Success, c.Message);
        var j = await _svc.Join(new RoomCodeRequest { AccessCode = ac2, ChipId = chip2, Code = c.Room!.Code }, default);
        Assert.False(j.Success);
        Assert.Equal("NotAllowed", j.Status);
    }

    [Fact]
    public async Task Create_RejectsEventRoomsAndBadTimes()
    {
        var (ac, chip, _) = NewCard("a", "OWNER");
        Assert.False((await _svc.Create(new RoomCreateRequest { AccessCode = ac, ChipId = chip, TagType = 1 }, default)).Success);
        Assert.False((await _svc.Create(new RoomCreateRequest { AccessCode = ac, ChipId = chip, Start = "25:00" }, default)).Success);
        Assert.False((await _svc.Create(new RoomCreateRequest { AccessCode = ac, ChipId = chip, End = "16:00" }, default)).Success); // already past
        var late = await _svc.Create(new RoomCreateRequest { AccessCode = ac, ChipId = chip, End = "02:00" }, default); // after midnight, before 05:00 reset
        Assert.True(late.Success, late.Message);
        Assert.Equal("02:00", late.Room!.End);
    }

    [Theory]
    [InlineData(1u, 3u, 1u, 3u)]
    [InlineData(2u, 3u, 1u, 1u)]
    [InlineData(3u, 2u, 4u, 4u)]
    [InlineData(1u, 0u, 0u, 1u)]
    public void ClassFor_PicksTheModeClass(uint matching, uint solo, uint team, uint expected) =>
        Assert.Equal(expected, CustomRoomsUiService.ClassFor(matching, solo, team));

    [Theory]
    [InlineData("9:05", 9, 5)]
    [InlineData("09:05", 9, 5)]
    [InlineData("22:49:00", 22, 49)]
    [InlineData("22:49:37", 22, 49)]
    [InlineData("10:49 AM", 10, 49)]
    [InlineData("10:49 PM", 22, 49)]
    [InlineData("10:49PM", 22, 49)]
    [InlineData("10:49:15 pm", 22, 49)]
    [InlineData("12:00 AM", 0, 0)]
    [InlineData("12:30 PM", 12, 30)]
    [InlineData("10:49 p.m.", 22, 49)]
    [InlineData("10:49\u202FPM", 22, 49)]
    [InlineData("24:00", 24, 0)]
    [InlineData(" 7:00 ", 7, 0)]
    public void TryParseClock_AcceptsTimeBoxFormats(string text, int h, int m)
    {
        Assert.True(CustomRoomsUiService.TryParseClock(text, out var hh, out var mm));
        Assert.Equal((h, m), (hh, mm));
    }

    [Theory]
    [InlineData("25:00")]
    [InlineData("24:01")]
    [InlineData("13:00 PM")]
    [InlineData("0:30 AM")]
    [InlineData("10:5")]
    [InlineData("10:60")]
    [InlineData("10")]
    [InlineData("1:2:3:4")]
    [InlineData("ab:cd")]
    [InlineData("-1:00")]
    public void TryParseClock_RejectsGarbage(string text) =>
        Assert.False(CustomRoomsUiService.TryParseClock(text, out _, out _));

    [Fact]
    public async Task Create_AcceptsTheUsersTimeBoxValues()
    {
        var (ac, chip, _) = NewCard("a", "OWNER");
        // what the user's browser showed: Opens "10:49 AM" (past: now 17:00 UTC zone) / Closes "10:49 PM"
        var r = await _svc.Create(new RoomCreateRequest { AccessCode = ac, ChipId = chip, Start = "10:49 AM", End = "10:49 PM" }, default);
        Assert.True(r.Success, r.Message);
        Assert.Equal("17:00", r.Room!.Start); // a past opening time means "now"
        Assert.Equal("22:49", r.Room.End);
        var s = await _svc.Create(new RoomCreateRequest { AccessCode = ac, ChipId = chip, Start = "18:15:00", End = "23:59:59" }, default);
        Assert.True(s.Success, s.Message);
        Assert.Equal(("18:15", "23:59"), (s.Room!.Start, s.Room.End));
    }

    // ---- web create / join picks the room for the cab (no LM RegisterRoom needed) ----

    [Fact]
    public async Task CreateAndJoin_SelectTheRoomForTheCab()
    {
        var (ac, chip, owner) = NewCard("a", "OWNER");
        var (ac2, chip2, guest) = NewCard("b", "GUEST");
        var c = await _svc.Create(new RoomCreateRequest { AccessCode = ac, ChipId = chip, Name = "R1" }, default);
        Assert.True(c.Success && c.Selected, c.Message);
        Assert.Equal(c.Room!.RoomId, _store.SelectedFor(owner)!.RoomId);

        var j = await _svc.Join(new RoomCodeRequest { AccessCode = ac2, ChipId = chip2, Code = c.Room.Code }, default);
        Assert.True(j.Success && j.Selected, j.Message);
        Assert.Equal(c.Room.RoomId, _store.SelectedFor(guest)!.RoomId);
        // what PreLoadCard sends for each cab: same room id -> same matchmaker key
        Assert.Equal(CustomRoomReplies.MatchingTag(_store.SelectedFor(owner)!, 6, 7).Id,
                     CustomRoomReplies.MatchingTag(_store.SelectedFor(guest)!, 6, 7).Id);

        var list = await _svc.List(new RoomsListRequest { AccessCode = ac2, ChipId = chip2 }, default);
        Assert.True(Assert.Single(list.Rooms).Selected);
    }

    [Fact]
    public async Task UseThisRoom_SwitchesBetweenRooms_AndLmRegisterOverrides()
    {
        var (ac, chip, owner) = NewCard("a", "OWNER");
        var (ac2, chip2, guest) = NewCard("b", "GUEST");
        var r1 = (await _svc.Create(new RoomCreateRequest { AccessCode = ac, ChipId = chip, Name = "R1" }, default)).Room!;
        var r2 = (await _svc.Create(new RoomCreateRequest { AccessCode = ac, ChipId = chip, Name = "R2" }, default)).Room!;
        Assert.Equal(r2.RoomId, _store.SelectedFor(owner)!.RoomId); // newest made wins
        await _svc.Join(new RoomCodeRequest { AccessCode = ac2, ChipId = chip2, Code = r1.Code }, default);
        await _svc.Join(new RoomCodeRequest { AccessCode = ac2, ChipId = chip2, Code = r2.Code }, default);
        Assert.Equal(r2.RoomId, _store.SelectedFor(guest)!.RoomId);

        var sel = await _svc.Select(new RoomCodeRequest { AccessCode = ac2, ChipId = chip2, Code = r1.Code.ToLowerInvariant() }, default);
        Assert.True(sel.Success && sel.Selected, sel.Message);
        Assert.Equal(r1.RoomId, _store.SelectedFor(guest)!.RoomId);
        var rooms = (await _svc.List(new RoomsListRequest { AccessCode = ac2, ChipId = chip2 }, default)).Rooms;
        Assert.Equal(new[] { r1.RoomId }, rooms.Where(x => x.Selected).Select(x => x.RoomId));

        // LM RegisterRoom (419) still works and overrides the web pick
        Assert.True(_store.Register(guest, r2.RoomId).Ok);
        Assert.Equal(r2.RoomId, _store.SelectedFor(guest)!.RoomId);

        // not a member / unknown code / bad card
        var (ac3, chip3, _) = NewCard("c", "OTHER");
        Assert.Equal("NotMember", (await _svc.Select(new RoomCodeRequest { AccessCode = ac3, ChipId = chip3, Code = r1.Code }, default)).Status);
        Assert.Equal("NotMember", (await _svc.Select(new RoomCodeRequest { AccessCode = ac2, ChipId = chip2, Code = "ZZZZZZ" }, default)).Status);
        Assert.False((await _svc.Select(new RoomCodeRequest { AccessCode = "x", ChipId = "y", Code = r1.Code }, default)).Success);
    }

    [Fact]
    public async Task LeavingOrClosingTheSelectedRoom_ClearsTheSelection()
    {
        var (ac, chip, owner) = NewCard("a", "OWNER");
        var (ac2, chip2, guest) = NewCard("b", "GUEST");
        var r1 = (await _svc.Create(new RoomCreateRequest { AccessCode = ac, ChipId = chip }, default)).Room!;
        await _svc.Join(new RoomCodeRequest { AccessCode = ac2, ChipId = chip2, Code = r1.Code }, default);
        Assert.True((await _svc.Leave(new RoomCodeRequest { AccessCode = ac2, ChipId = chip2, Code = r1.Code }, default)).Success);
        Assert.Null(_store.SelectedFor(guest));
        await _svc.Join(new RoomCodeRequest { AccessCode = ac2, ChipId = chip2, Code = r1.Code }, default);
        Assert.NotNull(_store.SelectedFor(guest));
        Assert.True((await _svc.Close(new RoomCodeRequest { AccessCode = ac, ChipId = chip, Code = r1.Code }, default)).Success);
        Assert.Null(_store.SelectedFor(guest));
        Assert.Null(_store.SelectedFor(owner));
    }

    [Fact]
    public async Task WebSelectsRoomOff_KeepsTheLmOnlyBehaviour()
    {
        var cfg = new CardServerConfig();
        cfg.CustomRooms.Enabled = true;
        cfg.CustomRooms.WebSelectsRoom = false;
        var svc = new CustomRoomsUiService(_db, new InProcessCustomRoomClient(_store), _store, Options.Create(cfg),
            NullLogger<CustomRoomsUiService>.Instance);
        var (ac, chip, owner) = NewCard("a", "OWNER");
        var c = await svc.Create(new RoomCreateRequest { AccessCode = ac, ChipId = chip }, default);
        Assert.True(c.Success);
        Assert.False(c.Selected);
        Assert.Null(_store.SelectedFor(owner));
        Assert.True((await svc.Select(new RoomCodeRequest { AccessCode = ac, ChipId = chip, Code = c.Room!.Code }, default)).Selected);
        Assert.NotNull(_store.SelectedFor(owner));
    }
}
