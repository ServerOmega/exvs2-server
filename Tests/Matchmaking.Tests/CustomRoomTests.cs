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
        Assert.Equal(CustomRoomStatus.Invalid, s.Create(1, "x", new CustomRoomOptions { MatchingType = 3 }).Status);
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

    private static int IndexOf(byte[] hay, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= hay.Length; i++)
            if (hay.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
        return -1;
    }
}
