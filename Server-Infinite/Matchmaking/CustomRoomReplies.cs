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
    // vsac29 CAcSeqLmCustomMatch LoadRoom callback 0x1408e7970 (entry 0x1408e8550):
    // success only when Response.Error == 0 and load_room.status == 1 (then dest status at +0xa58 is cleared to 0).
    // Other LoadRoom.status values are remapped at 0x1408e7f2d and shown by Proc_ErrorResponse 0x1408bd910:
    //   2 -> LM_RPLY_DAT_ERR_3, 3 -> LM_CUS_DIALOG_NOROOM, 4 -> LM_CUS_DIALOG_COMP,
    //   0 or anything else -> internal 4 -> LM_BANAP_MES_ERROR_NOTUSE ("このカードは使用できません").
    // is_new_card is copied to +0xa5c only on success; if true, WaitResponse 0x1408bd16d also shows NOTUSE.
    // RegisterRoom is the opposite: callback 0x1408e8560 treats status 0 as OK (dest 0 at +0xa88).
    public const uint LoadRoomStatusOk = 1;
    public const uint RegisterRoomStatusOk = 0;
    public const uint RegisterRoomStatusError = 1;

    /// <summary>RoomGroup.tag_type values kept by the LM date/type filter at 0x1408bd204:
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

    /// <summary>
    /// One LM room row. LM display (vsac29 0x1408bd1cc → panel 0x140a29c20): start/end → "HH:MM~HH:MM" (LM local time),
    /// current_num/member_limit → "n/limit", matching_type → SOLO/TEAM/MIX, class/grade min..max → class icons,
    /// win_rate_min (field 9, default 100) / win_rate_max (field 10, default 0) → "f9%~f10%", rule_type ≠ 0 → unit rule
    /// ON, fes_rule_type → RENT_RULE_* text, policy 1-11 → comment CUSTOM_MTCH_MSG_n. Only time and tag_type filter.
    /// <paramref name="classIdMin"/>/<paramref name="classIdMax"/> are used only when the room has no range (0).
    /// </summary>
    public static Response.LoadRoom.RoomGroup RoomGroup(CustomRoom r, uint classIdMin = 1, uint classIdMax = 4)
    {
        var g = new Response.LoadRoom.RoomGroup
        {
            TagId = r.RoomId,
            RegistrationCode = r.Code,
            TagType = ToLoadRoomTagType(r.TagType),
            MatchingType = r.MatchingType,
            StartDate = Unix(r.OpensUtc),
            EndDate = Unix(r.ExpiresUtc),
            CurrentNum = (uint)r.Members.Count,
            MemberLimit = r.MemberLimit,
            ClassIdMin = r.ClassIdMin != 0 ? r.ClassIdMin : classIdMin,
            ClassIdMax = r.ClassIdMax != 0 ? r.ClassIdMax : classIdMax,
            RuleType = r.RuleType,
        };
        if (g.ClassIdMin > g.ClassIdMax) (g.ClassIdMin, g.ClassIdMax) = (classIdMin, classIdMax);
        if (r.GradeIdMin != 0) g.GradeIdMin = r.GradeIdMin;
        if (r.GradeIdMax != 0) g.GradeIdMax = r.GradeIdMax;
        // The LM shows field 9 first and defaults it to 100, field 10 second with default 0 ("100%~0%"),
        // so field 9 carries the upper bound despite its name. Absent defaults already read "100%~0%".
        if (r.WinRateUpper != 100 || r.WinRateLower != 0)
        {
            g.WinRateMin = Math.Min(r.WinRateUpper, 100u);
            g.WinRateMax = Math.Min(r.WinRateLower, g.WinRateMin);
        }
        if (r.FesRuleType != 0) g.FesRuleType = r.FesRuleType;
        if (r.Comment != 0) g.Policy = r.Comment;
        return g;
    }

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
        // EXPERIMENTAL cabinet options (CUSTOM_ROOM_OPTIONS.md): only sent when set, so default rooms are unchanged.
        if (r.FesRuleType != 0) tag.FesRuleType = r.FesRuleType;
        if (r.Timer != 0) tag.Timer = r.Timer;
        if (r.RevengeFlag) tag.RevengeFlag = true;
        if (r.RandomStageOnly) tag.RandomstageOnlyFlag = true;
        tag.WorldId = WorldFor(r, soloWorldId, teamWorldId);
        return tag;
    }

    public static uint WorldFor(CustomRoom r, uint soloWorldId, uint teamWorldId) =>
        r.WorldId != 0 ? r.WorldId : r.MatchingType == 2 ? teamWorldId : soloWorldId;

    private static ulong Unix(DateTime utc) =>
        (ulong)Math.Max(0, new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds());
}
