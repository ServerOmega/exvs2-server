using nue.protocol.exvs;
using ProtoBuf;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[exvs2-lobbies 2026-11-17] Custom Match rooms: registry, LM LoadRoom / RegisterRoom replies, matching_tag.</summary>
public class CustomRoomTests
{
    private static readonly DateTime T0 = new(2026, 11, 17, 17, 0, 0, DateTimeKind.Utc); // 09:00 PST

    private static CustomRoomStore NewStore(string? path = null, DateTime? now = null)
    {
        var t = now ?? T0;
        return new CustomRoomStore(path) { UtcNow = () => t, Zone = TimeZoneInfo.Utc };
    }

    [Fact]
    public void Create_GivesCodeIdAndOwnerMembership()
    {
        var s = NewStore();
        var r = s.Create(1_000_001, "Owner", new CustomRoomOptions { MatchingType = 2, TagType = 1, Name = "Friday" });
        Assert.True(r.Ok);
        Assert.Equal(1u, r.Room!.RoomId);
        Assert.Equal(CustomRoomStore.CodeLength, r.Room.Code.Length);
        Assert.DoesNotContain(r.Room.Code, c => c is '0' or 'O' or '1' or 'I');
        Assert.Equal(new[] { 1_000_001u }, r.Room.Members);
        Assert.Equal(2u, r.Room.MatchingType);
        Assert.Equal(new DateTime(2026, 11, 18, 0, 0, 0, DateTimeKind.Utc), r.Room.ExpiresUtc);
        Assert.Equal(2u, s.Create(7, "x").Room!.RoomId);
    }

    [Fact]
    public void Create_RejectsBadInputAndTooManyRooms()
    {
        var s = NewStore();
        s.MaxRoomsPerOwner = 2;
        Assert.Equal(CustomRoomStatus.Invalid, s.Create(0, "x").Status);
        Assert.Equal(CustomRoomStatus.Invalid, s.Create(1, "x", new CustomRoomOptions { MatchingType = 4 }).Status);
        Assert.Equal(CustomRoomStatus.Invalid, s.Create(1, "x", new CustomRoomOptions { TagType = 0 }).Status);
        Assert.True(s.Create(1, "x").Ok);
        Assert.True(s.Create(1, "x").Ok);
        Assert.Equal(CustomRoomStatus.TooManyRooms, s.Create(1, "x").Status);
    }

    [Fact]
    public void Join_IsCaseInsensitive_Idempotent_AndRespectsLimit()
    {
        var s = NewStore();
        var room = s.Create(1, "o", new CustomRoomOptions { MemberLimit = 2 }).Room!;
        Assert.True(s.Join(room.Code.ToLowerInvariant(), 2).Ok);
        Assert.True(s.Join(" " + room.Code + " ", 2).Ok);
        Assert.Equal(2, s.Get(room.Code)!.Members.Count);
        Assert.Equal(CustomRoomStatus.Full, s.Join(room.Code, 3).Status);
        Assert.Equal(CustomRoomStatus.NotFound, s.Join("ZZZZZZ", 3).Status);
        Assert.Equal(CustomRoomStatus.Invalid, s.Join(room.Code, 0).Status);
    }

    [Fact]
    public void Join_RespectsPerPilotRoomCap()
    {
        var s = NewStore();
        s.MaxRoomsPerPilot = 2;
        var a = s.Create(10, "a").Room!;
        var b = s.Create(11, "b").Room!;
        var c = s.Create(12, "c").Room!;
        Assert.True(s.Join(a.Code, 5).Ok);
        Assert.True(s.Join(b.Code, 5).Ok);
        Assert.Equal(CustomRoomStatus.TooManyRooms, s.Join(c.Code, 5).Status);
    }

    [Fact]
    public void RoomsFor_ListsOnlyJoinedRooms_OldestFirst()
    {
        var s = NewStore();
        var a = s.Create(1, "a").Room!;
        var b = s.Create(2, "b").Room!;
        s.Create(3, "c");
        s.Join(b.Code, 9);
        s.Join(a.Code, 9);
        Assert.Equal(new[] { a.RoomId, b.RoomId }, s.RoomsFor(9).Select(r => r.RoomId));
        Assert.Empty(s.RoomsFor(42));
    }

    [Fact]
    public void Register_RequiresMembership_AndSetsSelected()
    {
        var s = NewStore();
        var a = s.Create(1, "a").Room!;
        Assert.Equal(CustomRoomStatus.NotMember, s.Register(2, a.RoomId).Status);
        Assert.Equal(CustomRoomStatus.NotFound, s.Register(2, 999).Status);
        Assert.Null(s.SelectedFor(2));
        s.Join(a.Code, 2);
        Assert.True(s.Register(2, a.RoomId).Ok);
        Assert.Equal(a.RoomId, s.SelectedFor(2)!.RoomId);
    }

    [Fact]
    public void Leave_ClearsSelection_AndOwnerLeaveClosesRoom()
    {
        var s = NewStore();
        var a = s.Create(1, "a").Room!;
        s.Join(a.Code, 2);
        s.Join(a.Code, 3);
        s.Register(2, a.RoomId);
        s.Register(3, a.RoomId);
        Assert.True(s.Leave(a.Code, 2).Ok);
        Assert.Null(s.SelectedFor(2));
        Assert.Equal(CustomRoomStatus.NotMember, s.Leave(a.Code, 2).Status);
        Assert.True(s.Leave(a.Code, 1).Ok);
        Assert.Null(s.Get(a.Code));
        Assert.Null(s.SelectedFor(3));
        Assert.Equal(0, s.Count);
    }

    [Fact]
    public void Rooms_ExpireAtTheDayReset()
    {
        var now = T0;
        var s = new CustomRoomStore { UtcNow = () => now, Zone = TimeZoneInfo.Utc, DayResetHour = 5 };
        var a = s.Create(1, "a").Room!;
        Assert.Equal(new DateTime(2026, 11, 18, 5, 0, 0, DateTimeKind.Utc), a.ExpiresUtc);
        s.Join(a.Code, 2);
        s.Register(2, a.RoomId);
        now = new DateTime(2026, 11, 18, 4, 59, 0, DateTimeKind.Utc);
        Assert.NotNull(s.SelectedFor(2));
        now = new DateTime(2026, 11, 18, 5, 0, 0, DateTimeKind.Utc);
        Assert.Null(s.SelectedFor(2));
        Assert.Empty(s.RoomsFor(2));
        Assert.Null(s.Get(a.Code));
    }

    [Fact]
    public void EndOfDay_UsesTheConfiguredZone()
    {
        var la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var s = new CustomRoomStore { Zone = la };
        // 2026-11-17 09:00 PST -> next local midnight = 2026-11-18 08:00 UTC
        Assert.Equal(new DateTime(2026, 11, 18, 8, 0, 0, DateTimeKind.Utc), s.EndOfDayUtc(T0));
        // exactly at the reset: rolls to the next day
        Assert.Equal(new DateTime(2026, 11, 19, 8, 0, 0, DateTimeKind.Utc),
            s.EndOfDayUtc(new DateTime(2026, 11, 18, 8, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void State_SurvivesARestart_AndIdsKeepCounting()
    {
        var path = Path.Combine(Path.GetTempPath(), "custom_rooms_" + Guid.NewGuid().ToString("n") + ".json");
        try
        {
            var s1 = NewStore(path);
            var a = s1.Create(1, "a").Room!;
            s1.Join(a.Code, 2);
            s1.Register(2, a.RoomId);
            var s2 = NewStore(path);
            Assert.Equal(a.RoomId, s2.SelectedFor(2)!.RoomId);
            Assert.Equal(a.Code, s2.RoomsFor(2).Single().Code);
            Assert.Equal(a.RoomId + 1, s2.Create(3, "c").Room!.RoomId);
            var text = File.ReadAllText(path);
            Assert.DoesNotContain("accessCode", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("chipId", text, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void CorruptState_StartsEmpty()
    {
        var path = Path.Combine(Path.GetTempPath(), "custom_rooms_" + Guid.NewGuid().ToString("n") + ".json");
        File.WriteAllText(path, "{ not json");
        try
        {
            var s = NewStore(path);
            Assert.Equal(0, s.Count);
            Assert.True(s.Create(1, "a").Ok);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MaskCode_HidesAllButTwo()
    {
        Assert.Equal("AB****", CustomRoomStore.MaskCode("ab-cdef"));
        Assert.Equal("**", CustomRoomStore.MaskCode("AB"));
    }

    // ---- LM replies ----

    private static Response RoundTrip(Response r)
    {
        using var ms = new MemoryStream();
        Serializer.Serialize(ms, r);
        ms.Position = 0;
        return Serializer.Deserialize<Response>(ms);
    }

    [Fact]
    public void LoadRoom_EmptyList_IsAValidSuccessReply()
    {
        var reply = new Response
        {
            Type = MethodType.MthdLoadRoom, RequestId = "5", Error = Error.Success,
            load_room = CustomRoomReplies.LoadRoom(1_000_001, false, Array.Empty<CustomRoom>()),
        };
        var back = RoundTrip(reply);
        Assert.Equal(Error.Success, back.Error);
        Assert.NotNull(back.load_room);
        Assert.Equal(1_000_001u, back.load_room.PilotId);
        Assert.True(back.load_room.ShouldSerializeIsNewCard());
        Assert.False(back.load_room.IsNewCard);
        Assert.True(back.load_room.ShouldSerializeStatus());
        Assert.Equal(CustomRoomReplies.LoadRoomStatusOk, back.load_room.Status);
        Assert.Equal(1u, back.load_room.Status);
        Assert.Equal(AcidError.AcidSuccess, back.load_room.AcidError);
        Assert.Empty(back.load_room.rooms);
    }

    [Fact]
    public void LoadRoom_ListsRooms_WithAllRequiredFields()
    {
        var s = NewStore();
        var a = s.Create(1, "Owner", new CustomRoomOptions { MatchingType = 2, TagType = 2, RuleType = 3, MemberLimit = 8 }).Room!;
        s.Join(a.Code, 2);
        var reply = new Response
        {
            Type = MethodType.MthdLoadRoom, RequestId = "1", Error = Error.Success,
            load_room = CustomRoomReplies.LoadRoom(2, false, s.RoomsFor(2), 1, 4),
        };
        var g = RoundTrip(reply).load_room.rooms.Single();
        Assert.Equal(a.RoomId, g.TagId);
        Assert.Equal(a.Code, g.RegistrationCode);
        Assert.Equal(2u, g.TagType);
        Assert.Equal(2u, g.MatchingType);
        Assert.Equal((ulong)new DateTimeOffset(T0).ToUnixTimeSeconds(), g.StartDate);
        Assert.Equal((ulong)new DateTimeOffset(a.ExpiresUtc).ToUnixTimeSeconds(), g.EndDate);
        Assert.True(g.EndDate > g.StartDate);
        Assert.Equal(2u, g.CurrentNum);
        Assert.Equal(8u, g.MemberLimit);
        Assert.Equal(1u, g.ClassIdMin);
        Assert.Equal(4u, g.ClassIdMax);
        Assert.Equal(3u, g.RuleType);
    }

    [Fact]
    public void LoadRoom_NewCard_SendsNoRooms()
    {
        var s = NewStore();
        s.Create(1, "a");
        var lr = CustomRoomReplies.LoadRoom(1, true, s.RoomsFor(1));
        Assert.True(lr.IsNewCard);
        Assert.Empty(lr.rooms);
        Assert.Equal(CustomRoomReplies.LoadRoomStatusOk, lr.Status);
    }

    [Fact]
    public void LoadRoom_WireLayout_MatchesTheExeDescriptor()
    {
        // Response field 1418 = load_room; inside: 1 pilot_id, 2 is_new_card, 3 rooms, 4 status, 5 acid_error
        var reply = new Response
        {
            Type = MethodType.MthdLoadRoom, RequestId = "1", Error = Error.Success,
            load_room = CustomRoomReplies.LoadRoom(300, false, Array.Empty<CustomRoom>()),
        };
        using var ms = new MemoryStream();
        Serializer.Serialize(ms, reply);
        var bytes = ms.ToArray();
        // tag for field 1418 wire type 2 = (1418 << 3) | 2 = 11346 -> varint D2 58
        var idx = IndexOf(bytes, new byte[] { 0xD2, 0x58 });
        Assert.True(idx >= 0, "load_room (1418) not found");
        var len = bytes[idx + 2];
        var inner = bytes.AsSpan(idx + 3, len).ToArray();
        // 08 AC 02 (pilot_id 300), 10 00 (is_new_card false), 20 01 (status 1, required by the LM), 28 00 (acid_error 0)
        Assert.Equal(new byte[] { 0x08, 0xAC, 0x02, 0x10, 0x00, 0x20, 0x01, 0x28, 0x00 }, inner);
    }

    [Fact]
    public void LoadRoom_MapsLegacyTagTypeOneToListableTwo()
    {
        var s = NewStore();
        var legacy = s.Create(1, "Owner", new CustomRoomOptions { TagType = 1 }).Room!;
        var special = s.Create(2, "Owner", new CustomRoomOptions { TagType = 4 }).Room!;
        Assert.Equal(2u, CustomRoomReplies.RoomGroup(legacy).TagType);
        Assert.Equal(2u, CustomRoomReplies.RoomGroup(s.Create(3, "x").Room!).TagType);
        Assert.Equal(4u, CustomRoomReplies.RoomGroup(special).TagType);
        Assert.Equal(2u, CustomRoomReplies.ToLoadRoomTagType(0));
        Assert.Equal(2u, CustomRoomReplies.ToLoadRoomTagType(1));
        Assert.Equal(2u, CustomRoomReplies.ToLoadRoomTagType(2));
        Assert.Equal(4u, CustomRoomReplies.ToLoadRoomTagType(4));
    }

    [Fact]
    public void RegisterRoom_StatusIsAlwaysSerialized()

    {
        var ok = RoundTrip(new Response { Type = MethodType.MthdRegisterRoom, RequestId = "1", Error = Error.Success,
            register_room = CustomRoomReplies.RegisterRoom(true) });
        Assert.Equal(0u, ok.register_room.Status);
        var bad = RoundTrip(new Response { Type = MethodType.MthdRegisterRoom, RequestId = "1", Error = Error.Success,
            register_room = CustomRoomReplies.RegisterRoom(false) });
        Assert.Equal(1u, bad.register_room.Status);
    }

    [Fact]
    public void LoadRoomRequest_ParsesTheLmFields()
    {
        var req = new Request
        {
            Type = MethodType.MthdLoadRoom, RequestId = "9",
            load_room = new Request.LoadRoom { IsCard = true, AccessCode = "test-ac", ChipId = "test-chip", MuchaCountryCode = "JPN" },
        };
        using var ms = new MemoryStream();
        Serializer.Serialize(ms, req);
        ms.Position = 0;
        var back = Serializer.Deserialize<Request>(ms);
        Assert.Equal(MethodType.MthdLoadRoom, back.Type);
        Assert.True(back.load_room.IsCard);
        Assert.Equal("test-ac", back.load_room.AccessCode);
        Assert.Equal("test-chip", back.load_room.ChipId);
        Assert.Equal("JPN", back.load_room.MuchaCountryCode);
        Assert.Equal(418, (int)MethodType.MthdLoadRoom);
        Assert.Equal(419, (int)MethodType.MthdRegisterRoom);
    }

    [Fact]
    public void MatchingTag_CarriesRoomAndWorld()
    {
        var s = NewStore();
        var solo = s.Create(1, "a", new CustomRoomOptions { MatchingType = 1, Name = "Night" }).Room!;
        var team = s.Create(2, "b", new CustomRoomOptions { MatchingType = 2, TagType = 2 }).Room!;
        var pinned = s.Create(3, "c", new CustomRoomOptions { MatchingType = 1, WorldId = 33 }).Room!;
        var t1 = CustomRoomReplies.MatchingTag(solo, 6, 7);
        Assert.Equal(solo.RoomId, t1.Id);
        Assert.Equal("Night", t1.TagName);
        Assert.Equal(6u, t1.WorldId);
        Assert.True(t1.ShouldSerializeWorldId());
        Assert.Equal(1u, t1.MatchingAttribute);
        Assert.False(t1.OncompeMatchingFlag);
        var t2 = CustomRoomReplies.MatchingTag(team, 6, 7);
        Assert.Equal(7u, t2.WorldId);
        Assert.Equal(team.Code, t2.TagName);
        Assert.Equal(2u, t2.TagType);
        Assert.Equal(33u, CustomRoomReplies.MatchingTag(pinned, 6, 7).WorldId);
    }

    [Fact]
    public async Task InProcessClient_DelegatesToTheStore()
    {
        var s = NewStore();
        ICustomRoomClient c = new InProcessCustomRoomClient(s);
        var a = (await c.CreateAsync(1, "a", new CustomRoomOptions())).Room!;
        Assert.True((await c.JoinAsync(a.Code, 2)).Ok);
        Assert.Single(await c.RoomsForAsync(2));
        Assert.True((await c.RegisterAsync(2, a.RoomId)).Ok);
        Assert.Equal(a.RoomId, (await c.SelectedForAsync(2))!.RoomId);
        Assert.True((await c.LeaveAsync(a.Code, 2)).Ok);
        Assert.Null(await c.SelectedForAsync(2));
    }

    // ---- [2026-11-17] room options / web UI ----

    [Theory]
    [InlineData(3u, 0u, 0u, 0u, true)]   // mix
    [InlineData(1u, 15u, 0u, 0u, false)] // unknown fes rule
    [InlineData(1u, 24u, 11u, 999u, true)]
    [InlineData(1u, 0u, 12u, 0u, false)] // comment > 11
    [InlineData(1u, 0u, 0u, 1000u, false)]
    public void Create_ValidatesOptions(uint matching, uint fes, uint comment, uint timer, bool ok)
    {
        var s = NewStore();
        var r = s.Create(1, "x", new CustomRoomOptions { MatchingType = matching, FesRuleType = fes, Comment = comment, Timer = timer });
        Assert.Equal(ok, r.Ok);
        if (!ok) Assert.False(string.IsNullOrEmpty(r.Error));
    }

    [Fact]
    public void Create_ValidatesRangesNameAndHours()
    {
        var s = NewStore();
        Assert.False(s.Create(1, "x", new CustomRoomOptions { ClassIdMin = 3, ClassIdMax = 2 }).Ok);
        Assert.False(s.Create(1, "x", new CustomRoomOptions { ClassIdMax = 5 }).Ok);
        Assert.False(s.Create(1, "x", new CustomRoomOptions { GradeIdMin = 0 }).Ok);
        Assert.False(s.Create(1, "x", new CustomRoomOptions { WinRateUpper = 40, WinRateLower = 60 }).Ok);
        Assert.False(s.Create(1, "x", new CustomRoomOptions { WinRateUpper = 101 }).Ok);
        Assert.False(s.Create(1, "x", new CustomRoomOptions { Name = new string('あ', 13) }).Ok); // 39 bytes
        Assert.True(s.Create(1, "x", new CustomRoomOptions { Name = new string('あ', 12) }).Ok);  // 36 bytes
        Assert.False(s.Create(1, "x", new CustomRoomOptions { EndUtc = T0.AddDays(1).AddHours(1) }).Ok); // after reset
        Assert.False(s.Create(1, "x", new CustomRoomOptions { StartUtc = T0.AddHours(3), EndUtc = T0.AddHours(2) }).Ok);
        Assert.False(s.Create(1, "x", new CustomRoomOptions { EndUtc = T0.AddMinutes(-1) }).Ok);
    }

    [Fact]
    public void Create_AppliesDefaults_AndStoreClassDefaults()
    {
        var s = NewStore();
        s.DefaultClassIdMin = 2; s.DefaultClassIdMax = 3;
        var r = s.Create(1, "Owner").Room!;
        Assert.Equal((2u, 3u), (r.ClassIdMin, r.ClassIdMax));
        Assert.Equal((1u, 11u), (r.GradeIdMin, r.GradeIdMax));
        Assert.Equal((100u, 0u), (r.WinRateUpper, r.WinRateLower));
        Assert.Equal("Owner", r.MemberNames[1]);
        Assert.Equal(T0, r.StartUtc);
    }

    [Fact]
    public void ScheduledRoom_IsListedButNotSelectableUntilItOpens()
    {
        var now = T0;
        var s = new CustomRoomStore { UtcNow = () => now, Zone = TimeZoneInfo.Utc };
        var a = s.Create(1, "x", new CustomRoomOptions { StartUtc = T0.AddHours(2), EndUtc = T0.AddHours(4) }).Room!;
        Assert.Equal(T0.AddHours(2), a.OpensUtc);
        Assert.Single(s.RoomsFor(1));
        Assert.True(s.Register(1, a.RoomId).Ok);
        Assert.Null(s.SelectedFor(1));
        now = T0.AddHours(3);
        Assert.Equal(a.RoomId, s.SelectedFor(1)!.RoomId);
        now = T0.AddHours(5);
        Assert.Empty(s.RoomsFor(1));
    }

    [Fact]
    public void JoinNames_LeaveDropsName_CloseIsOwnerOnly()
    {
        var s = NewStore();
        var a = s.Create(1, "Owner").Room!;
        var j = s.Join(a.Code, 2, "Guest").Room!;
        Assert.Equal("Guest", j.MemberNames[2]);
        Assert.Equal("Renamed", s.Join(a.Code, 2, "Renamed").Room!.MemberNames[2]);
        Assert.Equal(CustomRoomStatus.NotOwner, s.Close(a.Code, 2).Status);
        Assert.False(s.Leave(a.Code, 2).Room!.MemberNames.ContainsKey(2));
        s.Join(a.Code, 3);
        Assert.Equal(CustomRoomStatus.NotFound, s.Close("ZZZZZZ", 1).Status);
        Assert.True(s.Close(a.Code, 1).Ok);
        Assert.Null(s.Get(a.Code));
        Assert.Empty(s.RoomsFor(3));
    }

    [Fact]
    public void Summary_HidesMembers_KeepsCount()
    {
        var s = NewStore();
        var a = s.Create(1, "Owner").Room!;
        s.Join(a.Code, 2, "Guest");
        var v = CustomRoomStore.Summary(s.Get(a.Code))!;
        Assert.Empty(v.Members);
        Assert.Empty(v.MemberNames);
        Assert.Equal(2, v.MemberCount);
        Assert.Null(CustomRoomStore.Summary(null));
    }

    [Fact]
    public void LoadRoom_CarriesRoomOptions()
    {
        var s = NewStore();
        var a = s.Create(1, "Owner", new CustomRoomOptions
        {
            MatchingType = 3, TagType = 4, RuleType = 0, ClassIdMin = 2, ClassIdMax = 3, GradeIdMin = 4, GradeIdMax = 9,
            WinRateUpper = 70, WinRateLower = 30, FesRuleType = 12, Comment = 5,
        }).Room!;
        var g = RoundTrip(new Response
        {
            Type = MethodType.MthdLoadRoom, RequestId = "1", Error = Error.Success,
            load_room = CustomRoomReplies.LoadRoom(1, false, s.RoomsFor(1), 1, 4),
        }).load_room.rooms.Single();
        Assert.Equal(4u, g.TagType);
        Assert.Equal(3u, g.MatchingType);
        Assert.Equal((2u, 3u), (g.ClassIdMin, g.ClassIdMax));
        Assert.Equal((4u, 9u), (g.GradeIdMin, g.GradeIdMax));
        Assert.Equal(70u, g.WinRateMin); // field 9 = upper bound (LM shows "9%~10%")
        Assert.Equal(30u, g.WinRateMax);
        Assert.Equal(12u, g.FesRuleType);
        Assert.Equal(5u, g.Policy);
        Assert.Equal(0u, g.RuleType);
    }

    [Fact]
    public void LoadRoom_DefaultRoom_LeavesOptionalFieldsUnset()
    {
        var s = NewStore();
        s.Create(1, "Owner");
        var g = CustomRoomReplies.RoomGroup(s.RoomsFor(1).Single());
        Assert.False(g.ShouldSerializeWinRateMin());
        Assert.False(g.ShouldSerializeFesRuleType());
        Assert.False(g.ShouldSerializePolicy());
    }

    [Fact]
    public void LoadRoom_StartDate_IsTheOpeningTime()
    {
        var s = NewStore();
        var a = s.Create(1, "x", new CustomRoomOptions { StartUtc = T0.AddHours(1) }).Room!;
        var g = CustomRoomReplies.RoomGroup(a);
        Assert.Equal((ulong)new DateTimeOffset(T0.AddHours(1)).ToUnixTimeSeconds(), g.StartDate);
    }

    [Fact]
    public void MatchingTag_CarriesCabinetOptions_OnlyWhenSet()
    {
        var s = NewStore();
        var plain = CustomRoomReplies.MatchingTag(s.Create(1, "a").Room!, 6, 7);
        Assert.False(plain.ShouldSerializeTimer());
        Assert.False(plain.ShouldSerializeFesRuleType());
        Assert.False(plain.ShouldSerializeRevengeFlag());
        Assert.False(plain.ShouldSerializeRandomstageOnlyFlag());
        var t = CustomRoomReplies.MatchingTag(s.Create(2, "b", new CustomRoomOptions
        {
            Timer = 120, FesRuleType = 3, RevengeFlag = true, RandomStageOnly = true, MatchingType = 3,
        }).Room!, 6, 7);
        Assert.Equal(120u, t.Timer);
        Assert.Equal(3u, t.FesRuleType);
        Assert.True(t.RevengeFlag);
        Assert.True(t.RandomstageOnlyFlag);
        Assert.Equal(3u, t.MatchingType);
        Assert.Equal(6u, t.WorldId); // mix uses the solo world
    }

    [Fact]
    public async Task InProcessClient_JoinWithName_Close_AndSummary()
    {
        var s = NewStore();
        ICustomRoomClient c = new InProcessCustomRoomClient(s);
        var a = (await c.CreateAsync(1, "a", new CustomRoomOptions())).Room!;
        Assert.Equal("Bee", (await c.JoinAsync(a.Code, 2, "Bee")).Room!.MemberNames[2]);
        var v = (await c.GetAsync(a.Code))!;
        Assert.Empty(v.Members);
        Assert.Equal(2, v.MemberCount);
        Assert.Equal(CustomRoomStatus.NotOwner, (await c.CloseAsync(a.Code, 2)).Status);
        Assert.True((await c.CloseAsync(a.Code, 1)).Ok);
        Assert.Null(await c.GetAsync(a.Code));
    }

    private static int IndexOf(byte[] hay, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= hay.Length; i++)
            if (hay.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
        return -1;
    }

    [Fact]
    public void OneOnOneFes_IsOnlyTheOneOnOneRules()
    {
        foreach (var v in new uint[] { 10, 11, 12, 13, 14, 20, 21, 22, 23, 24 }) Assert.True(CustomRoomLimits.IsOneOnOneFes(v));
        foreach (var v in new uint[] { 0, 1, 2, 3, 4, 5, 6, 7, 9, 15, 19, 25 }) Assert.False(CustomRoomLimits.IsOneOnOneFes(v));
    }

    [Fact]
    public void GetById_ReturnsTheRoomsFesRule_OrNullWhenClosed()
    {
        var s = NewStore();
        var r = s.Create(1_000_001, "Owner", new CustomRoomOptions { MatchingType = 1, TagType = 4, FesRuleType = 10 }).Room!;
        Assert.Equal(10u, s.GetById(r.RoomId)!.FesRuleType);
        Assert.Null(s.GetById(r.RoomId + 1));
        s.Close(r.Code, 1_000_001);
        Assert.Null(s.GetById(r.RoomId));
    }
}
