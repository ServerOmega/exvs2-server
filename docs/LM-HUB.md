# LM hub & multiple LMs from the card server (2026-11-19)

`Server-Infinite` can now manage the LM relay hub's **LM catalog** (the file given to
`Exvs2LmStandin.Host hub --lms-file`) and, optionally, **run the hub itself**. Everything is in
**Settings → LM hub & LMs** (operator only) and in `Configurations/server.json` (`CardServerConfig.LmHub`
plus the existing `CardServerConfig.LmBrowser`).

## Two ways to run the hub

| | Standalone (default, `LmHub.Managed: false`) | Managed (`LmHub.Managed: true`) |
|---|---|---|
| Who runs the hub | its own service, e.g. `exvs2-hub-seat.service` on the VPS | this server (child process, no shell) |
| What this server does | edits `LmHub.LmsFile` | edits the list **and** starts / restarts / stops the hub |
| After a list change | "Apply to hub" runs `LmHub.RestartCommand` if set, else "restart the hub service" | hub restarts automatically (`RestartOnSave`) |
| Hub crashes | the service manager's job | restarted after `RestartDelaySeconds` (doubling, max 5 min) |

The hub reads its list only at start, so every applied change restarts it (connected relays reconnect within a few seconds).

## server.json

```jsonc
"LmHub": {
  "LmsFile": "/opt/exvs2-hub-seat/lms.json", // the hub's --lms-file; "" = no catalog editor
  "Managed": false,                          // true = this server runs the hub
  "Program": "",                             // Exvs2LmStandin.Host; "" = LmBrowser.RelayProgram
  "Listen": "0.0.0.0:48100",                 // --listen
  "TokenFile": "",                           // --token-file; "" = LmBrowser.TokenFile
  "RelaysFile": "",                          // --relays-file (instead of one token)
  "ControlTokenFile": "",                    // --control-token-file; "" = LmBrowser.SeatControlTokenFile; "none" = off
  "SeatHoldSeconds": 120, "MaxRelays": 64,
  "SeatStateFile": "",                       // "" = hub-seats.json next to the list; "none" = off
  "LogDir": "",                              // "" = next to the list
  "RestartOnSave": true, "RestartDelaySeconds": 5,
  "RestartCommand": [],                      // standalone only, e.g. ["sudo","-n","systemctl","restart","exvs2-hub-seat"]
  "KeepBackups": 20
}
```

With a managed hub, empty `LmBrowser.RelayProgram / HubAddress / TokenFile / SeatControlTokenFile` fall back to the managed
hub's program, `127.0.0.1:<Listen port>`, token file and control token file — one config runs the hub, the LM browser and the
web seat changes.

## The catalog editor

Per LM: `id` (a-z 0-9 - _, max 32, fixed once created), name, description, public/private, **join code** (write-only),
max cabs 1-16, discovery group, sharing (`isolated` / `shared-experimental`), seat conflict (`keep` / `replace`),
**LM serial** (write-only), on/off, default. Rules are the hub's own (`LmCatalog`): at least one LM on, unique ids,
a private LM needs a code, the default must be on.

* `lms.json` only ever gets keys the hub accepts (it refuses unknown keys). LMs switched **off** are parked in
  `lms.disabled.json` next to it (same format; the hub never reads it).
* New join codes / serials go to `<id>.code` / `<id>.serial` next to the list (`joinCodeFile` / `serialFile`), user-only
  (or group-readable if the list itself is group-readable, never world-readable). A hand-written inline `joinCode` or an
  existing `joinCodeFile` stays as it was until the code is replaced.
* Every write validates the whole catalog first, backs up the list (`lms.json.bak-web-*`, last `KeepBackups`), writes a
  temp file and moves it over. A file the hub would refuse is reported and never overwritten.
* Replies say only `joinCodeSet` / `serialSet`; token files show only "file found".

## API (operator only: browser on the server's PC, or `X-Operator-Session`)

| Route | Body |
|---|---|
| `GET ui/operator/lms` | catalog, hub status (managed: pid, restarts, last lines of output), LM settings |
| `POST ui/operator/lms` | `{op: add|update|remove|default|enable|disable, id, name, description, visibility, joinCode, maxCabs, group, clearGroup, sharing, seatConflict, serial, clearSerial, enabled, makeDefault, apply}` |
| `POST ui/operator/lms/hub` | `{action: start|stop|restart|apply}` |
| `POST ui/operator/lms/settings` | any `LmBrowser` / `ServerBrowser` / `LmHub` field (`hub*` prefix for LmHub), `createLmsFile` |

Program paths (`RelayProgram`, `LmHub.Program`) can be changed only from the PC running the server, not from a password
session; `RestartCommand` only in server.json. LM browser changes still need a server restart (the page says so).

## VPS (standalone exvs2-hub-seat)

`deploy.sh` keeps the existing server.json, so nothing changes until you set `LmHub.LmsFile`. To edit
`/opt/exvs2-hub-seat/lms.json` from the card server's Settings page (reached over an SSH tunnel; with
`Security.AccessMode: PublicMatchmaker` the web UI answers loopback only), the `exvs2mm` user needs write access to that
folder, and the hub's user read access to the list and `*.code` files: e.g. a shared group on the folder with the setgid
bit (`chgrp exvs2hub /opt/exvs2-hub-seat && chmod 2770 /opt/exvs2-hub-seat`) and `chmod 640 lms.json` (writes are
temp-file-and-rename, so they keep the folder's group and the list's mode). For "Apply to hub", add a sudoers rule such as
`exvs2mm ALL=(root) NOPASSWD: /usr/bin/systemctl restart exvs2-hub-seat` and set
`"RestartCommand": ["sudo","-n","/usr/bin/systemctl","restart","exvs2-hub-seat"]`.

## Card sign-in (2026-11-20)

Players who only have the master list can join the hub's LMs with their own card instead of the shared relay token.
The matchmaker signs a short pass for a card that proves it holds its card key; the hub checks the pass and the card,
and has per-card seat limits (standin docs/CARD-SIGNIN.md). The relay token keeps working for operators.

`server.json` → `CardServerConfig.HubPass`:

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Serve `POST /hub/pass` and `GET /hub/pass-key` on the matchmaker port. Off = both 404. |
| `IssuerId` | `""` | Name in the passes (empty = `mm-` + start of the key fingerprint). |
| `KeyFile` | `Data/hub-pass/issuer.key` | Signing key, made on first start, owner-only. Under `Data/` so `deploy.sh` keeps it. Never copy it into a repo or backup. |
| `CardsFile` | `Data/hub-pass/cards.json` | Pass ids seen (first/last seen, count) for the new-cards limit. |
| `PassMinutes` | `15` | Pass lifetime (1-1440). |
| `RequestsPerMinute` / `Burst` | `10` / `5` | Pass requests per address. |
| `NewCardsPerIpPerDay` | `5` | Different new cards one address may register per day. |
| `BannedCards` | `[]` | Pass ids that never get a pass. |

The hub trusts this matchmaker with `--card-signin card-signin.json` containing
`{"issuers":[{"url":"http://127.0.0.1:28080/hub/pass-key"}]}` (same box) or the `publicKey` from `GET /hub/pass-key`.
Then copy the hub's printed key fingerprint into `MasterServer.HubKey`, set `ShareHub`, `HubHost`, `HubPort`.

Order on a VPS: matchmaker with `HubPass.Enabled` (so the pass key exists) → hub restarted with `--card-signin` (prints
its fingerprint) → matchmaker `MasterServer.ShareHub`/`HubKey` → master updated so it keeps the `hub` field.
