# Card engine

The card engine is the part of the server that answers the cabinets' game requests (`POST /`: RegisterPcb,
LoadGameData, PreLoadCard / LoadCard / RegisterCard, the result saves, and so on). The setting picks which one runs:

```json
"CardServerConfig": {
  "CardEngine": {
    "Mode": "Legacy",
    "ConfigPath": "Configurations/cardserver.json",
    "DataDir": "CardData",
    "ImportOnFirstRun": true,
    "LegacyDatabase": "ServerInfinite.db"
  }
}
```

| Mode | What answers the cabs | Card data |
|---|---|---|
| `Legacy` (default) | the handlers under `Server-Infinite/Commands` and `Server-Infinite/Handlers/Game`, unchanged | `ServerInfinite.db` |
| `CleanRoom` | our own card server: `Exvs2.CardServer.Core` from [ServerOmega/exvs2-client](https://github.com/ServerOmega/exvs2-client) (`exvs2-card-server`), the same code the EXVS2 Client runs on each player's PC | `CardData/cardserver.db` |

Anything other than `CleanRoom` (or `clean-room`) means `Legacy`. In Legacy mode the new code is never started: no
database is opened and the request path is the same as before, so matchmaking and server performance do not change.

Matchmaking, federation, friends, tag teams, custom rooms, leaderboards, moderation and the web UI keep running in this
process in both modes.

## How the code is shared

The card server is the git submodule `external/exvs2-client`, pinned to a reviewed commit. Only two of its projects
are built into the server: `Exvs2.CardServer.Core` and `Exvs2.CardServer.Protocol`. The Client UI, the stand-in LM
and the launcher pieces are not built or shipped.

- Clone with submodules (`git clone --recurse-submodules ...`), or run `git submodule update --init` in an existing
  checkout. The build stops with that hint when the folder is missing. `tools/release/make-server-release.ps1` and
  `tools/vps/deploy.sh` do it for you.
- To take a newer card server: `cd external/exvs2-client && git fetch && git checkout <commit>`, then commit the new
  pin here. Review the card server's CHANGELOG first; do not edit files inside the submodule from this repository.
- Game tables are never built into the server package. In CleanRoom mode set `gameData.tablesPath` in
  `Configurations/cardserver.json` to your `gamedata-defaults.json` (see the card server's docs/EVENT-MODE.md).

Why a submodule: one copy of the code with an exact, reviewable pin and no drift between two copies. A vendored copy
would need a sync script and would make the license boundary harder to see. A NuGet package would need a feed and a
release step the card server does not have yet.

## Clean-room rules

`external/exvs2-client` is a clean-room project (its docs/CLEAN-ROOM.md). Work in this repository looks at the legacy
handlers, so changes to the card server itself must be made in exvs2-client by people who follow its rules, never
written here and copied over. This repository only wires the card server in (`Server-Infinite/CardEngine/`).

## CleanRoom mode: what happens

- **Request path.** The game controller binds the request as before. Moderation (bans and locks) runs first, and the
  results-screen timing log and the structured card event log still see every request and reply. The request is
  re-encoded and handed to the card server; its reply is decoded back into this server's wire types. Fields only one
  side's schema knows survive both ways. A card server failure answers the cab with `ERR_SERVER` like the legacy path.
- **Settings.** `Configurations/cardserver.json` is optional. Matchmaking addresses it leaves empty come from this
  server: `OnlineMatching.MatchUrl`, `StunHost`, `StunPort` and `OnlineTag.InviteUrl` (or the MatchUrl with `/match`
  changed to `/tag`). With matching on and no MatchUrl or StunHost set, a cab gets this server at the address it used
  to reach it, like the legacy RegisterPcb. The tag secret is `OnlineTag.TagSecret`; it is never written to a file.
- **Class changes.** Class promotion and demotion are always judged on this server, as the legacy handlers did.
- **First start.** When `CardData` has no cards and `ImportOnFirstRun` is on, every card in `ServerInfinite.db` is
  imported from a private copy (SQLite backup), in one transaction. Each card keeps its identity, its pilot id
  (ServerId x 1,000,000 + card number, so friends, tag teams and federation keep pointing at the same player) and its
  leaderboard key (the server's `leaderboard_salt.txt`), and cards hidden on the boards stay hidden. The legacy
  database is never written. The copy is deleted afterwards. A failed import is logged and the server starts with no
  cards; fix the cause, delete `CardData` and start again.
- **Switching back.** Set `Mode` to `Legacy`. Cards played while in CleanRoom mode are not copied back to
  `ServerInfinite.db`.

## Legacy vs. CleanRoom (what players and operators would notice)

| Area | Legacy | CleanRoom (this change) |
|---|---|---|
| Card load / register / save, points, GP, class match | legacy handlers | the card server's own rules (its docs/CLASS-PROGRESSION.md and docs/MIGRATION.md). Values need the parity check on real cabs below. |
| Bans and locks (moderation gate) | yes | yes (runs before either engine) |
| Results-screen friend request / NG (RegisterOption) | in process | card server, through this server's `/tag` API |
| LM custom rooms (LoadRoom / RegisterRoom) | in process | card server, through `/tag/rooms` |
| Top-class leaderboard position on the card | yes | yes, from this server's boards |
| Leaderboard snapshots after a match | in-process submitter reads `ServerInfinite.db` | **not yet**: the card server's submitter lives in the Client host, not in Core |
| Federation result claims for this server's own cabs | queued after the save | **not yet** (needed when `RequireAllCabsConfirmLocal` is on) |
| "Played with" friend reports | yes | **not yet** |
| Replay and result-screenshot uploads | `/upload` | **not yet** (the card server's upload store is not wired) |
| Web UI card editor, stats, history, operator card tools, profiles, accounts | read `ServerInfinite.db` | **still read `ServerInfinite.db`**: they do not see cards played in CleanRoom mode |
| Built-in game tables | in code | from `gameData.tablesPath` |
| PostMatchStubs / PostMatchWatchdogMs | legacy only | not used (the card server answers every post-match save itself) |

Because of the "not yet" rows, keep **Legacy** on live servers. CleanRoom is for a test server and the parity check:

1. Copy a live server's folder to a test machine. Start it in CleanRoom mode and check the first-run import line.
2. Play class, free and fes matches on real cabs with imported and new cards, and compare points, GP, class, wins and
   history with the same matches on Legacy (the card server's docs/MIGRATION.md lists the checks).
3. Only then move the remaining rows (boards, claims, uploads, web UI) onto the card server and retire the legacy
   handlers.
