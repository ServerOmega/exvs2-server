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

API (all JSON, camelCase; logical outcomes are 200 `{status, room, error}`; room codes never appear in URLs):

| Method | Path | Body / reply |
|---|---|---|
| POST | `/tag/rooms` | `{ownerPilotId, ownerName, name, tagType, matchingType, ruleType, worldId, memberLimit, fesRuleType, comment, classIdMin, classIdMax, gradeIdMin, gradeIdMax, winRateUpper, winRateLower, timer, revengeFlag, randomStageOnly, startUtc, endUtc}` (see CUSTOM_ROOM_OPTIONS.md) |
| POST | `/tag/rooms/join` | `{code, pilotId, name}` |
| POST | `/tag/rooms/leave` | `{code, pilotId}` (owner leaving closes the room) |
| POST | `/tag/rooms/close` | `{code, pilotId}` owner only |
| POST | `/tag/rooms/register` | `{pilotId, roomId}` |
| POST | `/tag/rooms/lookup` | `{code}` → room summary (settings + member count, no member ids / names) or 404 |
| GET | `/tag/rooms/pilot/{pilotId}` | rooms the pilot is in today (scheduled ones included) |
| GET | `/tag/rooms/pilot/{pilotId}/selected` | today's pick if it is open now, else 204 |

A card server whose matchmaker predates `/tag/rooms` gets 404 → treated as "registry down" (LM: empty list).

## Web UI (card server, `/Cards/Rooms/{chip}`, API `/ui/rooms/*`)

Menu button **Custom Match Rooms** on the card menu. Same auth model as Friends: access code + chip id in the POST
body (never URL), the server maps the card to its wire pilot id and calls `ICustomRoomClient` (so with
`LocalStore=false` it works across every card server on the same matchmaker).

* **Make a room**: name (≤ 36 UTF-8 bytes, the cab shows 0x24 bytes), private / public, solo / team / mix, max players,
  opens / closes (`HH:mm` in the room time zone; empty = now / daily reset), class from/to, win rate from/to, fes rule,
  preset comment, unit setting rule (default **off**), and an *Experimental (cab side)* panel: battle timer, rematch,
  random stage only. Event rooms (tag_type 1) are config/API only.
* **Join by code** (case-insensitive, `ABC-DEF` dash ok). With `EnforceClassRange` (default true) a card whose class
  (solo class for solo rooms, team class for team rooms, the higher for mix; none yet = Pilot) is outside the room's
  class range is refused (the game itself never checks it).
* **Today's rooms**: code + copy, kind/mode/open-or-scheduled/owner/"picked on the LM" chips, hours, players, class,
  win rate, unit rule, fes rule, comment, members (names), **Leave** or (owner) **Close room** with a confirm.
* Config: `CustomRooms.WebUi` (true) hides the API (404) when false; `CustomRooms.Enabled=false` hides it too.

## Matchmaker: one bucket per room

The cabinet sends `attr2 = PreLoadCard.matching_tag.id` (the room id) in worlds 6–9, 24, 26–33 (vsac29 attr table
`0x140753ab4`). `Matchmaker.IsCustomRoomWorld` marks those worlds; their bucket key is
`game|version|world|attr1|room<attr2>`, so two rooms never mix, and attr3 (matching_attribute) never splits a room.
`queue_start` events carry `custom_room=<id>` there. Room ids are unique per registry: card servers that should meet in
the same rooms must share the matchmaker registry (`LocalStore=false`); a `LocalStore=true` server numbers its rooms
from 1 too and could collide with another server's room 1 on the same matchmaker.

## What the LM actually checks (vsac29 `CAcSeqLmCustomMatch`)

LoadRoom response callback: `0x1408e7970` (thunk `0x1408e8550`). WaitResponse: `0x1408bd0e0`. Error window: `Proc_ErrorResponse` `0x1408bd910`.

* `Response.Error` must be `SUCCESS`. Then `load_room.status` must be **1** (clears dest `+0xa58` to 0). `status = 0` (what the first trial sent) is remapped to internal 4 and shown as **LM_BANAP_MES_ERROR_NOTUSE**. 2 = `LM_RPLY_DAT_ERR_3`, 3 = `LM_CUS_DIALOG_NOROOM`, 4 = `LM_CUS_DIALOG_COMP`.
* On that success path, `is_new_card` is copied to `+0xa5c`. If it is true, WaitResponse shows NOTUSE (a new card cannot join rooms). `acid_error` is not consulted once status is 1.
* Rooms are then copied (stride `0x78`). WaitResponse keeps a room only if `_time64` + the LM clock offset is inside `[start_date, end_date]` (Unix seconds, confirmed via the `_time64` import at `0x1406d7fa0`) and `tag_type` is **2** (list, up to 7 rooms) or **4** (one special slot). Types 1 and 3 are skipped; if nothing remains, dest `+0xa8c` is set and the LM shows **LM_CUS_DIALOG_NOROOM**.
* Class / win-rate / grade bounds are copied for display (defaults: class 1–4, win-rate max 100). They are not used as a keep-or-skip filter.
* RegisterRoom is separate: callback `0x1408e8560` treats `status = 0` as OK.

## Open questions (need the real LM / cabinet)

1. ~~Does the LM accept `status = 0` as OK for LoadRoom?~~ No. LoadRoom status must be 1. RegisterRoom status 0 is still OK.
2. Confirmed from the exe: empty list (after the date/type filter) is NOROOM; `is_new_card = true` is NOTUSE. Still worth seeing those dialogs on the real LM.
3. Date units are Unix seconds. A room whose window does not include "now" is skipped (same NOROOM path if all are skipped).
4. `win_rate_*`, `grade_*`, `fes_rule_type`, `policy` are now sent when set (CUSTOM_ROOM_OPTIONS.md); default rooms
   still omit them. Check the LM panel shows them as expected.
5. attr2 = room id is read from the exe; confirm on LA with the new `custom_room` field on `queue_start`.

## Next steps (not built)

* **Launcher room UI** (Windows WPF + Linux): a "Custom room" panel with *Create* (solo/team, MS restriction, limit) →
  shows the code with a copy button; *Join* (code box); *My rooms today* (list, leave/close). The launcher talks to its
  local card server's `/ui/rooms/*` (built, see Web UI), which adds the card's wire pilot id and forwards to
  `/tag/rooms` with the shared secret (the launcher never holds the secret).
* Vsmobile-style public/event rooms (daily schedule) would be server-made rooms with every pilot treated as a member.

## Tests

* `Tests/Matchmaking.Tests/CustomRoomTests.cs`: store, options validation, scheduled rooms, names, close, expiry/zone,
  persistence, LM reply wire layout, option fields in RoomGroup / matching_tag, in-process client.
* `Tests/Matchmaking.Tests/MatchmakerTests.cs` / `StructuredEventTests.cs`: per-room buckets, `custom_room` event field.
* `Tests/Server.Tests/CustomRoomsUiTests.cs`: web UI backend (card auth, HH:mm, class range, leave / close).
* `Tests/Server.Tests/CustomRoomRegistryTests.cs`: real Kestrel `/tag/rooms` + `HttpCustomRoomClient` (secret, every
  call, old-matchmaker 404) and two card servers sharing one registry (same room id → same matchmaker key).
* `server-sketch/loadtest/custom_room_e2e.py` (exvs2-lobbies repo): real server, fake cards, strict proto2 parse with
  the exe schema; 15/15 in-process, 15/15 with the registry on a separate matchmaker, plus registry-down fallback.


## Web pick for the cab (auto-select)

Making or joining a room on the Rooms page also picks it for the card's cab, the same as RegisterRoom on the LM
(`CustomRooms.WebSelectsRoom`, default `true`). After that, re-touch the card on the cab and choose Custom Match;
the LM step is optional. With several rooms, press **Use this room** (`POST ui/rooms/select`). The last pick wins,
whether it came from the web or the LM. Leaving or closing the picked room clears the pick. A scheduled room counts
as picked only once it opens.

This uses the registry's existing `POST /tag/rooms/register` call, so a shared registry (LA) running 00b2619 or
later needs no update.

## 1on1 fes rooms (matchmaker)

A Custom Match entry carries only the room id (MMS attr2), not the fes rule, so the matchmaker looks the rule up in
its own room registry (`/tag/rooms` store on the shared matchmaker). A solo entry whose room has a **1on1 fes rule**
(10–14 "One (0–4)" = 1on1 all cost / 3000 / 2500 / 2000 / 1500, 20–24 "One XU (0–4)" = the same with unlimited EX
burst) is matched like the Fes 1on1 world: two humans, one per side, no CPU seats, no NOCPU hold. Team entries into
such a room are refused.

**Dual Select (1) is not 1v1.** Each player picks two MS and chooses one just before the VS screen; it is still a 2v2
battle, so a solo still needs a partner and `NoCpuPartner` still waits for 4 humans. The same holds for the other
1–7 rules. Card servers using a remote registry need no change; only the matchmaker hosting the registry does.

## Cross-server rooms (2026-11-23)

With federation on (`Federation.Enabled` + `SharedQueues` + `SharedRooms`, the default), a room has one home
matchmaker, and its code and id work on every federated server: joins, lookups and picks are forwarded to the
home, and searches for the room are matched on the home as a cross-server match. Room ids carry the home's block
(`block << 19 | seq`). Rooms made before that build keep small legacy ids and stay single-server until they
expire. See `docs/ROOM-FEDERATION.md`.
