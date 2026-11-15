# Universal matchmaker on a Linux VPS

Runs Server-Infinite on a VPS as the internet matchmaker (`/match` on TCP 28090, built-in STUN on UDP 3478/3479).
Cabinets keep using their own local card server; only matching and STUN move to the VPS.

Current host: Vultr Los Angeles, `198.51.100.11`, service `exvs2-mm`, install dir `/opt/exvs2-mm`, user `exvs2mm`.

## Files
- `deploy.sh` - builds a **committed** ref for linux-x64 (self-contained, in a throwaway worktree, so uncommitted
  edits never ship) and installs/updates it. `--bootstrap` does first-time host setup (apt upgrade,
  unattended-upgrades, user, ufw: OpenSSH + 28090/tcp + 3478-3479/udp, key-only SSH).
- `exvs2-mm.service` - systemd unit (Restart=always, runs as `exvs2mm`, logs to journald).
- `server.vps.json` / `log.vps.json` - VPS config (`__PUBLIC_IP__` is replaced with `--host`). Existing VPS configs
  are kept unless `--force-config`.

The VPS keeps its own `ServerInfinite.db` and `mms_nodeids.json`; deploy never uploads or deletes them.
Never copy a PC database (card ChipId/AccessCode) or the game to the VPS.

## Use
    tools/vps/deploy.sh --bootstrap          # first time
    tools/vps/deploy.sh --ref <commit>       # update
    ssh -i ~/.ssh/exvs2_vps root@198.51.100.11 journalctl -u exvs2-mm -f

## Pointing a local card server at it
In that card server's `Configurations/server.json` -> `CardServerConfig.OnlineMatching`:

    "Enabled": true,
    "MatchUrl": "http://198.51.100.11:28090/match",
    "StunHost": "198.51.100.11",
    "StunPort": 3478,
    "BuiltinStun": false

then restart that card server. The cabinet's `config.ini` `Server=` keeps pointing at its local card server.
(Pointing `Server=` straight at `198.51.100.11:28090` also matches, but then the cabinet's cards are created on the
VPS instead of the PC.)
