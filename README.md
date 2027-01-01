# EXVS2 Server

The matchmaker, master server, card server and web UI used with the EXVS2 Client. It handles online matching, federation between servers, custom rooms, tag teams, friends, leaderboards and the public player list.

You supply your own legally obtained copy of the game. This project is not affiliated with or endorsed by Bandai Namco or Sunrise. The repository does not contain game files, executables, assets or patch data.

## Features

### Online matchmaking

- Built-in matchmaker at `/match` (also `/mms`) and an optional built-in STUN server (UDP 3478). Matching is off until `OnlineMatching.Enabled` is set.
- By default, 2v2 modes only form a room when four human players are searching (`NoCpuPartner`). Fes 1-on-1 (world 20) needs two players.
- Mix Match 1v1 is off by default (`ShuffleNextSearchMerge` and `ShuffleInSessionRecall`). Two Mix solos wait for four humans unless an operator turns those settings on.
- After a match, a continuing pair can wait briefly for a full room and then play against CPU stand-ins (`ContinuePairMode: VsCpu`) so the cabinets do not time out. `PairNeverCpu` keeps a duo in the queue until other humans arrive instead.
- Optional, off-by-default CPU fill modes also exist (`CpuStandInSeats`, `HumansTeamVsCpu`, `LoneTeamVsCpu`, and `SoloPairVsCpuSeconds` for two solos versus CPU). Solo-pair-versus-CPU is off because it left cabinets stuck on the results screen in testing.
- A rolling fill timer waits for a full room, with a cap (`FillAfterSeconds`, `MaxFillWaitSeconds`).
- Public `GET /status` (totals only) and `GET /players`. The server reports its version as semver plus a short git commit (for example `0.7.0+abc1234`) on those endpoints.

### Custom rooms, teams and social

- Custom rooms, created or joined from the LM or the web UI, with a class range and a daily reset.
- Online tag teams and partner invite codes.
- Friends, incoming and outgoing requests, and a block (NG) list.

### Connection filter

Players can ask to match Anyone, Wired or unknown, or Wired only, and can set a minimum bar rating or "same region only". The matchmaker honours this both ways. "Same region only" stays on for the whole search; it does not widen and does not need "Never widen my search".

The server measures UDP jitter, spike and loss itself on port 28091. It does not trust a cabinet that reports wired but behaves like Wi-Fi; that counts as unknown. The 5-bar rating is computed from those probes, and Wi-Fi is capped.

The filter is off by default (`ConnectionFilter.Enabled`). The probe service can be enabled on its own; the port must be open for UDP.

### Federation

Opt-in signed peering (`Federation.Enabled`). Each server has a public-key identity. Both operators must list each other under `Federation.Peers`, pinned by server id.

`Federation.SharedQueues` shares long-waiting searches so players can be matched across servers. Local players are tried first (`CrossServerAfterSeconds`). The peer API is `/fed/v1`.

### Card sign-in

When `HubPass.Enabled` is on, the matchmaker signs a short-lived pass at `POST /hub/pass` and publishes its public key at `GET /hub/pass-key`. A relay hub that trusts this server can let a player in with their own card, without the shared relay token. The server never sees the card's access code. Off by default.

### Master server

`MasterServer/` is an optional separate program (`Exvs2MasterServer`, default HTTP port 28200). It keeps a public list of matchmaking servers that chose to publish. It does not run matches or store cards.

A matchmaker publishes with signed heartbeats (`MasterServer` in `server.json`, off by default). Heartbeats carry totals, public LMs and region only. The master exposes `GET /api/v1/servers` and a simple list page.

### Leaderboards

Class and Mix boards, with a public `/leaderboard` page. Each row is keyed by a one-way HMAC of the local card id with a per-server salt. The access code never goes into the key, and renaming the server does not reset or duplicate entries. Players can hide their name.

### Regions

The operator sets a server region tag (`RegionCode`: NA, EU, TWN, JP, and others listed in `docs/REGIONS.md`). Players can set their own region; the server's tag is the fallback. The tag is shown on the player list, social lists, leaderboards and the master list.

### Card engine

The cabinets' card requests are answered by the legacy card handlers by default. `CardEngine.Mode = CleanRoom` switches
them to our own card server (the one in the EXVS2 Client) with a one-time import of the existing cards. It is for test
servers until the parity check is done; see [docs/CARD-ENGINE.md](docs/CARD-ENGINE.md).

### Web UI

`WebUIInfinite` is a Blazor WebAssembly UI served by Server-Infinite: card login and customization, teams, friends, rooms, leaderboards, a server browser and LM picker, a first-run setup wizard, and operator settings (matchmaking, connection filter, master server, LM hub, region and game folders).

### Tools

- `tools/federation-sim` — runs several masters and matchmakers on loopback, with fake cabinets, to test federation. It does not touch a live server.
- `tools/vps` — Linux VPS deploy script (see below).
- `tools/connfilter-sim` and `tools/connfilter-livesim` — connection-filter simulations.
- `tools/match-timeline` — match event timeline helper.

More detail is in `docs/` and `ONLINE_MATCHMAKING.md`.

## Build

This project targets .NET 9. Our own card server is the git submodule `external/exvs2-client`, so clone with
`--recurse-submodules` or run `git submodule update --init` first (docs/CARD-ENGINE.md).

```bash
# Server-Infinite (Windows)
dotnet publish Server-Infinite/Server-Infinite.csproj -c Release

# Server-Infinite (Linux)
dotnet publish Server-Infinite/Server-Infinite.csproj -c Release -r linux-x64 -p:LinuxHost=true -p:SelfContained=true

# Master server (Windows or Linux)
dotnet publish MasterServer -c Release -r linux-x64 --self-contained false
# or: dotnet run --project MasterServer

dotnet test Tests/Matchmaking.Tests
dotnet test Tests/MasterServer.Tests
# Server.Tests needs Windows, or -p:LinuxHost=true
```

The default Server-Infinite HTTP port is 28080 (`Configurations/kestrel.json`).

## Configuration

Settings live in `Server-Infinite/Configurations/server.json` under `CardServerConfig`. Secret fields in the repo are empty. Secret files are gitignored and are created on first run or supplied by the operator. Do not commit them.

Main sections:

- `OnlineMatching` — enable matching, match URL, STUN, fill timers, CPU and pair policy
- `ConnectionFilter` — player filters, bar ratings, UDP probes on port 28091
- `Federation` — peering and shared queues; `Peers` is the list of other servers (server id, optional URL)
- `HubPass` — card sign-in passes for a relay hub
- `MasterServer` — publish this server to a master list
- `Leaderboard`, `Status`, `PlayerList` — public boards, status and presence
- `CustomRooms`, `OnlineTag`, `Friends`
- `LmBrowser`, `LmHub` — LM list, seat browser and optional hub catalog
- `Security` — `AccessMode` (`LanOnly` by default, `PublicMatchmaker` for an internet matchmaker, or `Open`)
- `ServerName`, `RegionCode`
- `GameConfigurations` — training, Fes and other game rules
- `WebSetup` — first-run setup

The master server's own settings are in `MasterServer/appsettings.json` under `Master`.

## Certificates

`Certificates/cert.pfx` is not in the repository. Supply your own certificate at that path; `Configurations/kestrel.json` expects it. `*.pfx` files are gitignored.

## Deploying on a VPS

`tools/vps/deploy.sh` builds a committed git ref of Server-Infinite for linux-x64 and installs it as the `exvs2-mm` systemd service. Pass `--host` (the VPS address is not stored in this repo) and `--ref`. Use `--bootstrap` for first-time host setup.

The script does not upload or delete card databases or secret files already on the host. Existing configuration is kept unless you pass `--force-config`.

For a public matchmaker, use `Security.AccessMode: PublicMatchmaker`. The internet can then reach `/match`, `/mms`, `/tag`, `POST /moderation/v1/check`, and any of `/status`, `/players`, `/leaderboard`, `/hub/pass` and `/fed/v1` that you have turned on. The card web UI stays local. Open UDP 3478/3479 for STUN, and UDP 28091 if connection-filter probes are enabled.

See `tools/vps/README.md` for the full steps.

### Auto-update (opt-in)

A Linux matchmaker can install new signed server releases by itself while it is idle. It verifies each release's signature and checksum, never downgrades, never touches configuration or data, and puts the previous build back if the new one fails its health check. It is off by default. To turn it on, add `CardServerConfig.AutoUpdate` and enable the `exvs2-mm-update.timer` unit. `docs/AUTO-UPDATE.md` covers how to turn it on and how to publish a signed release.

## Auto region and GeoIP

A player's **Auto** region comes from [DB-IP IP to Country Lite](https://db-ip.com/db/lite.php) (CC BY 4.0).
[IP Geolocation by DB-IP](https://db-ip.com).

The monthly CSV is not committed here (see `NOTICE`). Fetch and convert it with:

    python3 tools/update-dbip-geoip.py --deploy /path/to/publish

This writes `Data/geoip-regions.txt` (gitignored) next to the server binary. With `PlayerList.GeoIpFile` empty, that
default path is used; if the file is missing, Auto shows no chip rather than the server's region. Details: `docs/REGIONS.md`.

## Credits

Started from [Chiang-17/EXVS2-IB-Server](https://github.com/Chiang-17/EXVS2-IB-Server) (Server-Infinite), which is partly
forked from [asesidaa/EXVS2-POC](https://github.com/asesidaa/EXVS2-POC). See [CREDITS.md](CREDITS.md) for what upstream
code remains and its license status.
