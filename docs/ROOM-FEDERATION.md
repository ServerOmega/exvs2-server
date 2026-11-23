# Cross-server custom rooms (room federation), 2026-11-23

**Problem.** One PC can run cabs that queue on different matchmakers (for example cabs 1-2 on LA, cab 3 on
Taipei, cab 4 on Paris). The Client takes rooms from one registry (LA), so every cab sends LA's room id as MMS
attr2 (`matching_tag.id`). But Paris and Taipei each kept their own room registry and room buckets, so their cabs
never met LA's cabs (`check_matching` showed `room=-`).

**Fix.** Each room has one **home** matchmaker. A room code and a room id work on any federated server. Lookups
and joins on another server are forwarded to the home. Searches for the room are matched **on the home**, using
the existing cross-server match (offer, commit, abort, status). Result claims, the match log and leaderboards
therefore work exactly as for any cross-server room.

## Trust and transport

Nothing new. Room calls use the existing signed peer channel (`POST /fed/v1/rooms`, the same signature, audience,
nonce and configured-peer rules as `/fed/v1/tickets`). A server only speaks for its own pilots. The home refuses a
room op for a pilot whose wire block is the home's own or another peer's (`pilot refused` -> `NotAllowed`), so a
peer can't join, leave or pick for someone else's players. Room tickets keep the existing ticket ingest checks
(anti-impersonation by wire block).

## Room ids

| id | meaning |
|---|---|
| `< 2^19` | legacy single-server room (block 0: federation off, or rooms made before this build) |
| `(block & 0xFFF) << 19 \| seq19` | federated room; `block` = the home's `PilotId.ServerId` (wire block 1..4000) |

Ids always stay below 2^31, so they never collide with cross-match room ids (`0x80000000 | ...`) and fit in the
LM's signed int. `CustomRoomStore.BlockOfRoom(id)` gives the home. Codes stay six characters, random per server;
a code lookup on a non-home fans out to the peers (a collision across servers is possible but very unlikely).

## Searches

* **On the home**, a room unit is a normal local unit. The home also ingests peers' room tickets, **only for its
  own open rooms**, and it always hosts the room match whatever the server id order (`MayHostWith` doesn't apply),
  even when none of the room's cabs is on the home. The 1on1 fes rule is applied to peer tickets as well.
  While peer tickets for a room exist, the CPU/partial pass for that room bucket is skipped, so no CPU fill or
  partial match steals the local cabs.
* **On another server**, a search whose attr2 is another server's room is exported at once (no local-first
  wait) **only to the home** (`FedTicketOut.OnlyTo`), and it is never matched locally while the home is up.
* **Home closed or expired the room**: the home answers `roomGone` in the `/tickets` reply. The sender marks the
  unit `RoomGone`, and it searches on its own server only (the same as before this build).
* **Home down or incompatible**: the search falls back to local matching on its own server (logged once per unit,
  `ROOM-FED`, and counted in `rooms.homeDownFallbacks`). No hang.

## Room API (`/tag/rooms`, card servers and the Client)

`FedRooms` sits in front of the local `CustomRoomStore`:

* **create**: always local (this server becomes the home), and the room carries `homeServer` / `homeServerId`.
* **join / lookup by code**: local store first, then the cached remote ref, then a fan-out `find` to the peers,
  then a forwarded `join` on the home. A forwarded membership is kept locally as a `RemoteRoomRef` (persisted),
  so the pick and the list work while the home is briefly down.
* **leave / close / register (pick)**: forwarded to the home by block. `pilot/{id}` merges the local rooms with
  the home's list (falls back to the cached copy). `pilot/{id}/selected` is cached for 20 s.
* **Errors**: a home that doesn't answer gives `status 8 HomeUnreachable` with a message naming the home
  (`/lookup` answers 503 `{status:8, error}`). The Client maps it to 503 `home_down`.
* Max players, max rooms per pilot, class range, owner-only close and the daily reset are all decided by the
  home's store. `MaxRoomsPerPilot` counts per home.

## Config

`Federation.SharedRooms` (default `true`). It needs `Federation.Enabled` and `Federation.SharedQueues`. When it is
off, or federation is off, rooms are single-server, as before, and `/fed/v1/rooms` answers "rooms off".
`/fed/v1/status` gains a `rooms` block with `ticketsIn`, `ticketsOut`, `matches`, `closedOnHome` and
`homeDownFallbacks`.

## Rollout notes

* **Every server in the mesh needs this build.** An old-build peer doesn't serve `/fed/v1/rooms` and treats room
  units as before (single-server), so only fully upgraded pairs share rooms.
* **Rooms made before the deploy keep legacy ids** and stay single-server until they expire (daily reset). Make
  the room again after deploying.
* The Client needs no change for matching. The `feature/room-home-client` branch only shows "home server: ..."
  on the room card and maps `home_down` to a clear message.

## Tests

* `Tests/Matchmaking.Tests/RoomFederationTests.cs` (16): ids and restart, 4 cabs on 3 servers -> one match hosted
  by the home, a room with nobody on its home, rooms never mix and public cross-matching is unchanged, export
  goes to the home only, home-down fallback, `roomGone`, daily reset, SharedRooms off, result claims land once,
  join/list/pick/leave forwarding, max players and owner close, fast home-down errors, impersonation refused,
  unknown code.
* `tools/federation-sim` scenario `rooms`: real processes on 127.0.0.1 (LA/FR/SG plus delay proxies). A room is
  made on LA, joined by code on SG and FR, and 2 LA + 1 SG + 1 FR cabs become one 4-player match in 0.8 s. Each
  card server posts `/tag/result-claim` twice: LA has 2 local + 2 peer claims, 2 duplicates and one `agree`
  verdict. A room on SG with no SG cab still matches. With the LA link cut, FR's join and lookup answer
  HomeUnreachable in 0.2 s.
