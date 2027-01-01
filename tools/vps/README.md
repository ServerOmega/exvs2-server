# Universal matchmaker on a Linux VPS

Runs Server-Infinite on a VPS as the internet matchmaker (`/match` on TCP 28090, built-in STUN on UDP 3478/3479).
Cabinets keep using their own local card server; only matching and STUN move to the VPS.

Current host: Vultr Los Angeles, `<VPS_IP>`, service `exvs2-mm`, install dir `/opt/exvs2-mm`, user `exvs2mm`.

## Files
- `deploy.sh` - builds a **committed** ref for linux-x64 (self-contained, in a throwaway worktree, so uncommitted
  edits never ship) and installs/updates it. `--bootstrap` does first-time host setup (apt upgrade,
  unattended-upgrades, user, ufw: OpenSSH + 28090/tcp + 3478-3479/udp, key-only SSH).
- `exvs2-mm.service` - systemd unit (Restart=always, runs as `exvs2mm`, logs to journald).
- `exvs2-mm-update.service` / `exvs2-mm-update.timer` - opt-in auto-update (2026-12-13). deploy.sh installs them but never enables them;
  see `docs/AUTO-UPDATE.md`.
- `server.vps.json` / `log.vps.json` - VPS config (`__PUBLIC_IP__` is replaced with `--host`). Existing VPS configs
  are kept unless `--force-config`.

The VPS keeps its own `ServerInfinite.db` and `mms_nodeids.json`; deploy never uploads or deletes them.
Never copy a PC database (card ChipId/AccessCode) or the game to the VPS.

## Use
    tools/vps/deploy.sh --bootstrap          # first time
    tools/vps/deploy.sh --ref <commit>       # update
    ssh -i ~/.ssh/exvs2_vps root@<VPS_IP> journalctl -u exvs2-mm -f

## Security (2026-11-15)
- ufw allows only SSH (22/tcp), 28090/tcp and 3478-3479/udp. On 28090, the server's own filter
  (`Security.AccessMode=PublicMatchmaker`) serves `/match`, `/mms`, `/tag` and `POST /moderation/v1/check` to the internet. Everything else
  (WebUI, `/ui`, `/sys`, `/game`) gets 403 unless it comes from loopback:
  `ssh -L 28090:127.0.0.1:28090 root@<VPS_IP>` and open http://127.0.0.1:28090/.
- `/tag` needs the shared secret (`OnlineTag.TagSecret`, header `X-Tag-Secret`). It lives only in the VPS
  `Configurations/server.json` (0640 root:exvs2mm) and in each card server's `server.json`. Set or rotate it with
  `deploy.sh --tag-secret-file FILE`, then put the same value in every card server and restart them.
- `deploy.sh` never deletes `tag_invites.json`, `friends.json`, `leaderboard*.json` and `tag_server_id.txt`, and copies
  `tag_invites.json` / `friends.json` to `<name>.bak-<UTC timestamp>` before each upload.
- Friends (2026-11-15) use `/tag/friends/...` on the same port, secret and rate limit as `/tag`; no firewall or
  config change is needed. `CardServerConfig.Friends` defaults are fine (Enabled, AutoCreateTagTeam, SendNgList).
- Global leaderboards (2026-11-16):
  - Card servers send snapshots to `/tag/leaderboard/submit`, on the same port, secret and limits as `/tag`.
  - The internet may also read `http://<VPS_IP>:28090/leaderboard`, a public page plus `/leaderboard/data` JSON
    with names and stats only. It has its own per-IP limit, and `Leaderboard.PublicPage=false` turns it off.
  - Set `CardServerConfig.Leaderboard.RegionName` (e.g. `"LA"` / `"EU"`) in the VPS `server.json`. Without it the
    defaults apply: `MinMatches` 5, `MaxRows` 100, submissions on.
  - State is kept in `leaderboard.json`. `deploy.sh` keeps it and backs it up before each upload.

## Pointing a local card server at it
In that card server's `Configurations/server.json` -> `CardServerConfig.OnlineMatching`:

    "Enabled": true,
    "MatchUrl": "http://<VPS_IP>:28090/match",
    "StunHost": "<VPS_IP>",
    "StunPort": 3478,
    "BuiltinStun": false

and in `CardServerConfig.OnlineTag` add `"TagSecret": "<the matchmaker's secret>"`. Keep `Security.AccessMode` set
to `LanOnly` (the default) on a card server. Then restart that card server. The cabinet's `config.ini` `Server=` keeps pointing at its local card server.
(Pointing `Server=` straight at `<VPS_IP>:28090` also matches, but then the cabinet's cards are created on the
VPS instead of the PC.)

## Pair-keep-searching test config

`server.vps.pair-keep-searching.json` is the VPS config with `PairNeverCpu=true`,
`PairCpuFallbackSeconds=0` and `PairSearchLog=true`. It is a reference only: do not
`--force-config` it over a live `server.json` (that file holds MatchUrl, StunHost and
the /tag secret). After a binary deploy, add or set those three keys on the existing
VPS `Configurations/server.json` and restart `exvs2-mm`. Other policy stays the same
(linked-world wait, regroup 75 s, SoloPairVsCpu off, CrossWorldTeamRooms off,
ContinuePairMode=VsCpu so turning the flags off restores the current 18 s CPU room;
ContinuePairAfterCpuSeconds=2 for a pair re-entering after its own CPU room).
