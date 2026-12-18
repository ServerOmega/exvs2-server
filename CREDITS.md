# Credits

## Projects this server grew from

This server started as a fork of **Server-Infinite** (version 1.2.0, "for IBv13") by **LazySheep**:
[Chiang-17/EXVS2-IB-Server](https://github.com/Chiang-17/EXVS2-IB-Server). Server-Infinite is itself partly forked from
[asesidaa/EXVS2-POC](https://github.com/asesidaa/EXVS2-POC). Thank you to both projects and everyone who worked on them.

Server-Infinite's startup message asked people to remember that it is free software: if you paid for it, you were
scammed. The same goes for this server.

### License status (checked 2026-12-17)

Neither upstream project has a license: GitHub reports none, and neither repository has a LICENSE, COPYING or NOTICE
file. Their README files and the Server-Infinite release notes do not grant one either. No license means there are no
license terms asking for a particular credit, and also no grant to copy or redistribute: the upstream authors keep all
rights to their code. Nothing in this repository relicenses it.

### Upstream code still in this repository

Much of `Server-Infinite/` and `WebUIInfinite/` still comes from Server-Infinite, changed in many places. Compared by
path with Server-Infinite 1.3.0, about 655 of this repository's 985 C# / Razor files have an upstream counterpart (545
byte-identical). That includes:

- the legacy card engine: `Server-Infinite/Commands`, `Server-Infinite/Handlers/Game` and `Handlers/UI`, `Context`,
  `Strategy`, `Processor`, `Mapper`, `Constants`;
- the card database: `Server-Infinite/Models`, `Persistence`, `Migrations`;
- the game wire types: `Server-Infinite/Proto`;
- the Blazor web UI: `WebUIInfinite/Client` and `WebUIInfinite/Shared`.

The matchmaker, federation, master server, friends, tag teams, leaderboards, moderation, operator tools and most of
`Server-Infinite/Matchmaking`, `Federation`, `Lobbies`, `Operator` and `MasterServer/` were written for this repository.

## Our card server

`CardEngine.Mode = CleanRoom` (docs/CARD-ENGINE.md) uses our own card server, written from scratch under clean-room
rules in [ServerOmega/exvs2-client](https://github.com/ServerOmega/exvs2-client) (`exvs2-card-server`) and included as
the git submodule `external/exvs2-client`. It is licensed under the GNU General Public License v3.0 or later; see
`external/exvs2-client/exvs2-card-server/LICENSE`.

## Data

IP geolocation by DB-IP (CC BY 4.0); see `NOTICE`.

## The game

EXVS2 is a Bandai Namco / Sunrise game. This project is not affiliated with or endorsed by them and contains no game
files.
