using nue.protocol.exvs;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [exvs2-lobbies 2026-11-17] Builds the LM Custom Match replies (pure, no DB) so they can be unit tested.
/// Field layout is from the exe's own descriptor (analysis/proto/from_exe/game_server_nue.proto):
/// Response.LoadRoom {pilot_id 1, is_new_card 2, rooms 3 (RoomGroup), status 4, acid_error 5};
/// RoomGroup required: tag_id, registration_code, tag_type, matching_type, start_date, end_date, class_id_min/max;
/// Response.RegisterRoom {status 1 (required)}.
/// </summary>
public static class CustomRoomReplies
{
    // vsac29 CAcSeqLmCustomMatch LoadRoom callback [exe addr] (entry [exe addr]):
    // success only when Response.Error == 0 and load_room.status == 1 (then dest status at +0xa58 is cleared to 0).
    // Other LoadRoom.status values are remapped at [exe addr] and shown by Proc_ErrorResponse [exe addr]:
    //   2 -> LM_RPLY_DAT_ERR_3, 3 -> LM_CUS_DIALOG_NOROOM, 4 -> LM_CUS_DIALOG_COMP,
    //   0 or anything else -> internal 4 -> LM_BANAP_MES_ERROR_NOTUSE ("このカードは使用できません").
    // is_new_card is copied to +0xa5c only on success; if true, WaitResponse [exe addr] also shows NOTUSE.
    // RegisterRoom is the opposite: callback [exe addr] treats status 0 as OK (dest 0 at +0xa88).
    public const uint LoadRoomStatusOk = 1;
    public const uint RegisterRoomStatusOk = 0;
    public const uint RegisterRoomStatusError = 1;

    /// <summary>RoomGroup.tag_type values kept by the LM date/type filter at [exe addr]:
    /// 2 = shown in the room list, 4 = special single slot. 1 and 3 are skipped, which is
    /// LM_CUS_DIALOG_NOROOM if every room is skipped.</summary>
    public const uint LoadRoomTagTypeListable = 2;
    public const uint LoadRoomTagTypeSpecial = 4;

    public static Response.LoadRoom LoadRoom(uint pilotId, bool isNewCard, IEnumerable<CustomRoom> rooms,
        uint classIdMin = 1, uint classIdMax = 4)
    {
        var reply = new Response.LoadRoom
        {
            PilotId = pilotId,
            IsNewCard = isNewCard,
            Status = LoadRoomStatusOk,
            AcidError = AcidError.AcidSuccess,
        };
        if (isNewCard) return reply;
        foreach (var r in rooms)
            reply.rooms.Add(RoomGroup(r, classIdMin, classIdMax));
        return reply;
    }

    public static Response.LoadRoom.RoomGroup RoomGroup(CustomRoom r, uint classIdMin = 1, uint classIdMax = 4) => new()
    {
        TagId = r.RoomId,
        RegistrationCode = r.Code,
        TagType = ToLoadRoomTagType(r.TagType),
        MatchingType = r.MatchingType,
        StartDate = Unix(r.CreatedUtc),
        EndDate = Unix(r.ExpiresUtc),
        CurrentNum = (uint)r.Members.Count,
        MemberLimit = r.MemberLimit,
        ClassIdMin = classIdMin,
        ClassIdMax = classIdMax,
        RuleType = r.RuleType,
    };

    public static Response.RegisterRoom RegisterRoom(bool ok) => new() { Status = ok ? RegisterRoomStatusOk : RegisterRoomStatusError };

    /// <summary>Stored tag types 1 (legacy default) and unknown values are emitted as 2 so the LM lists the room.</summary>
    public static uint ToLoadRoomTagType(uint stored) =>
        stored is LoadRoomTagTypeListable or LoadRoomTagTypeSpecial ? stored : LoadRoomTagTypeListable;

    /// <summary>PreLoadCard.matching_tag for a room picked on the LM (shape of upstream PrivateRoomCommand + world_id).</summary>
    public static Response.PreLoadCard.MatchingTag MatchingTag(CustomRoom r, uint soloWorldId, uint teamWorldId)
    {
        var tag = new Response.PreLoadCard.MatchingTag
        {
            Id = r.RoomId,
            TagName = string.IsNullOrEmpty(r.Name) ? r.Code : r.Name,
            TagType = r.TagType,
            MatchingType = r.MatchingType,
            EndDate = Unix(r.ExpiresUtc),
            MatchingAttribute = 1,
            RuleType = r.RuleType,
            OncompeMatchingFlag = false,
        };
        tag.WorldId = WorldFor(r, soloWorldId, teamWorldId);
        return tag;
    }

    public static uint WorldFor(CustomRoom r, uint soloWorldId, uint teamWorldId) =>
        r.WorldId != 0 ? r.WorldId : r.MatchingType == 2 ? teamWorldId : soloWorldId;

    private static ulong Unix(DateTime utc) =>
        (ulong)Math.Max(0, new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds());
}
