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
    /// <summary>LoadRoom / RegisterRoom status values we send. 0 = OK (assumed; the LM's reading is unverified).</summary>
    public const uint StatusOk = 0;
    public const uint StatusError = 1;

    public static Response.LoadRoom LoadRoom(uint pilotId, bool isNewCard, IEnumerable<CustomRoom> rooms,
        uint classIdMin = 1, uint classIdMax = 4)
    {
        var reply = new Response.LoadRoom
        {
            PilotId = pilotId,
            IsNewCard = isNewCard,
            Status = StatusOk,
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
        TagType = r.TagType,
        MatchingType = r.MatchingType,
        StartDate = Unix(r.CreatedUtc),
        EndDate = Unix(r.ExpiresUtc),
        CurrentNum = (uint)r.Members.Count,
        MemberLimit = r.MemberLimit,
        ClassIdMin = classIdMin,
        ClassIdMax = classIdMax,
        RuleType = r.RuleType,
    };

    public static Response.RegisterRoom RegisterRoom(bool ok) => new() { Status = ok ? StatusOk : StatusError };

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
