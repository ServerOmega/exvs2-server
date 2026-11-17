# Custom Match rooms (カスタムマッチ) — exvs2-lobbies, 2026-11-17

Status: **card-server handlers built and tested locally. A first live LM trial with status=0 showed "このカードは使用できません" even with a room; the reply was corrected against the vsac29 LM callback (status must be 1, listable tag_type 2). Not redeployed.**

## What the game sends

| Request | Fields (exe descriptor, `analysis/proto/from_exe/game_server_nue.proto`) | Reply |
|---|---|---|
| `LoadRoom` (418), LM "カスタムマッチのルーム検索" after a card touch | `is_card`, `access_code`, `chip_id`, `mucha_country_code` | `load_room {pilot_id, is_new_card, rooms[RoomGroup], status, acid_error}` |
| `RegisterRoom` (419), LM, a room picked from that list | `pilot_id`, `room_id` (= RoomGroup.tag_id), `tag_type` | `register_room {status}` (required) |
| `PreLoadCard` (cabinet, every credit) | — | optional `matching_tag {id, tag_name, tag_type, matching_type, end_date, matching_attribute, world_id, rule_type, …}` |

`RoomGroup` required fields: `tag_id`, `registration_code`, `tag_type`, `matching_type`, `start_date`, `end_date`,
`class_id_min`, `class_id_max`; optional `current_num`, `member_limit`, win-rate / grade bounds, `rule_type`,
`fes_rule_type`, `policy`.

Before this branch the server answered both with `ErrServer "Unhandled case"`, and the LM showed
"このカードは使用できません" (this card cannot be used).

## Flow (vsmobile replaced by the launcher)

1. **Make a room** (launcher → its card server → matchmaker `POST /tag/rooms`): owner pilot id, solo/team
   (`matchingType` 1/2), room kind (`tagType` 2 = listed by the LM, 4 = special slot; legacy 1 is stored but emitted as 2), rule, member limit. Reply has the 6-character room code.
2. **Join** (`POST /tag/rooms/join {code, pilotId}`): friends type the code in their launcher.
3. **LM room search** (LoadRoom): the card is looked up like LoadMeetingCard (access code + chip id; unknown card →
   ErrServer as before). The reply lists the rooms the card joined today with `status = 1`. No rooms → a valid empty list (the LM shows NOROOM, not "cannot be used").
4. **LM pick** (RegisterRoom): the registry records "pilot X plays room Y today" if X is a member (status 0), else status 1.
5. **Next credit** (PreLoadCard, only with `CustomRooms.SendMatchingTag=true`): `matching_tag` carries the room id and
   `world_id` (6 solo / 7 team by default, or the room's own world). The cabinet's world override is static analysis
   only (`casual-shuffle-matching.md` §2: mode codes 3–6 take the server world at +0x71c when +0x718 == 3).
6. Rooms close at the day reset (`DayResetHour`, `TimeZone`; default local midnight). Picks go with them.

No public-queue fallback and no CPU fill: a room world is a hard bucket in the matchmaker (6, 7, 24, 26, 27, 32, 33).

## Where the registry lives

* `Matchmaking/CustomRoomStore.cs`: in-memory + `custom_rooms.json`, wire pilot ids only (no card secrets), codes
  logged masked (`AB****`).
* Served by `Controllers/CustomRoomController.cs` under `/tag/rooms` on the matchmaker process, so the existing
  `SecurityGuardMiddleware` rules apply (X-Tag-Secret, LAN-only without a secret, per-IP rate limit).
* Card servers reach it through `ICustomRoomClient`: `HttpCustomRoomClient` when `OnlineTag.InviteUrl` /
  `OnlineMatching.MatchUrl` is set, else in-process. `CustomRooms.LocalStore=true` forces in-process (single-PC test
  where only the card server exe is swapped). Registry down → LoadRoom answers an empty list, RegisterRoom status 1.

API (all JSON, camelCase; logical outcomes are 200 `{status, room}`):

| Method | Path | Body / reply |
|---|---|---|
| POST | `/tag/rooms` | `{ownerPilotId, ownerName, name, matchingType, tagType, ruleType, worldId, memberLimit}` |
| POST | `/tag/rooms/join` | `{code, pilotId}` |
| POST | `/tag/rooms/leave` | `{code, pilotId}` (owner leaving closes the room) |
| POST | `/tag/rooms/register` | `{pilotId, roomId}` |
| GET | `/tag/rooms/pilot/{pilotId}` | rooms the pilot can enter today |
| GET | `/tag/rooms/pilot/{pilotId}/selected` | today's pick or 204 |
| GET | `/tag/rooms/{code}` | room summary without member ids |

## Config (`CardServerConfig.CustomRooms`)

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | true | answer 418/419 (false = old Unhandled reply) |
| `LocalStore` | false | keep the registry in this process |
| `StateFile` | `custom_rooms.json` | registry state |
| `SendMatchingTag` | **false** | EXPERIMENTAL PreLoadCard.matching_tag for today's pick |
| `SoloWorldId` / `TeamWorldId` | 6 / 7 | default world_id |
| `DayResetHour` / `TimeZone` | 0 / local | room expiry |
| `MaxMembers`, `MaxRoomsPerOwner`, `MaxRoomsPerPilot` | 32, 3, 10 | limits |
| `ClassIdMin` / `ClassIdMax` | 1 / 4 | RoomGroup class bounds (Pilot … Over) |

## What the LM actually checks (vsac29 `CAcSeqLmCustomMatch`)

LoadRoom response callback: `[exe addr]` (thunk `[exe addr]`). WaitResponse: `[exe addr]`. Error window: `Proc_ErrorResponse` `[exe addr]`.

* `Response.Error` must be `SUCCESS`. Then `load_room.status` must be **1** (clears dest `+0xa58` to 0). `status = 0` (what the first trial sent) is remapped to internal 4 and shown as **LM_BANAP_MES_ERROR_NOTUSE**. 2 = `LM_RPLY_DAT_ERR_3`, 3 = `LM_CUS_DIALOG_NOROOM`, 4 = `LM_CUS_DIALOG_COMP`.
* On that success path, `is_new_card` is copied to `+0xa5c`. If it is true, WaitResponse shows NOTUSE (a new card cannot join rooms). `acid_error` is not consulted once status is 1.
* Rooms are then copied (stride `0x78`). WaitResponse keeps a room only if `_time64` + the LM clock offset is inside `[start_date, end_date]` (Unix seconds, confirmed via the `_time64` import at `[exe addr]`) and `tag_type` is **2** (list, up to 7 rooms) or **4** (one special slot). Types 1 and 3 are skipped; if nothing remains, dest `+0xa8c` is set and the LM shows **LM_CUS_DIALOG_NOROOM**.
* Class / win-rate / grade bounds are copied for display (defaults: class 1–4, win-rate max 100). They are not used as a keep-or-skip filter.
* RegisterRoom is separate: callback `[exe addr]` treats `status = 0` as OK.

## Open questions (need the real LM / cabinet)

1. ~~Does the LM accept `status = 0` as OK for LoadRoom?~~ No. LoadRoom status must be 1. RegisterRoom status 0 is still OK.
2. Confirmed from the exe: empty list (after the date/type filter) is NOROOM; `is_new_card = true` is NOTUSE. Still worth seeing those dialogs on the real LM.
3. Date units are Unix seconds. A room whose window does not include "now" is skipped (same NOROOM path if all are skipped).
4. `win_rate_*`, `grade_*`, `policy` are not sent; defaults apply if the fields are absent. Add them only if display looks wrong.
5. Which world and attr2 the cabinet really uses after a `matching_tag` (watch MMS `EntryMatching` world/attr2 in the
   log with `SendMatchingTag=true`). If attr2 is not the room id, two rooms of the same type would share a bucket and
   the matchmaker needs a room key (next step below).

## Next steps (not built)

* **Matchmaker room key**: when a cabinet enters a tag world, look up its am_id's pick in `CustomRoomStore` and add
  the room id to the hard bucket key, so two rooms never mix even if attr2 is the same.
* **Launcher room UI** (Windows WPF + Linux): a "Custom room" panel with *Create* (solo/team, MS restriction, limit) →
  shows the code with a copy button; *Join* (code box); *My rooms today* (list, leave/close). The launcher talks to its
  local card server, which adds the card's wire pilot id and forwards to `/tag/rooms` with the shared secret (the
  launcher never holds the secret). Card-server side endpoint for that: `/ui/rooms/*` scoped to the signed-in card.
* Vsmobile-style public/event rooms (daily schedule) would be server-made rooms with every pilot treated as a member.

## Tests

* `Tests/Matchmaking.Tests/CustomRoomTests.cs` (20): store, expiry/zone, persistence, LM reply wire layout
  (field 1418 bytes), strict round trips, matching_tag, in-process client.
* `server-sketch/loadtest/custom_room_e2e.py` (exvs2-lobbies repo): real server, fake cards, strict proto2 parse with
  the exe schema; 15/15 in-process, 15/15 with the registry on a separate matchmaker, plus registry-down fallback.
