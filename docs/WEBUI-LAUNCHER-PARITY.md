# Web UI ↔ launcher parity

Goal: a new player can run the card server and do everything from the web UI instead of the console or the
launcher. This lists every launcher feature (exvs2-launcher `feature/seat-map` d15c8ec plus
`feature/seat-config-launcher` 5e65e93) and where it stands in the web UI (branch `feature/webui-launcher-parity`).

Status:
- **Done**: already in the web UI before this branch.
- **Built now**: added on this branch.
- **Local agent**: needs software on the player's PC (game files, processes, Windows settings). The web page shows
  it but a local agent (the relay, or the launcher if installed) does it. Design below; not implemented.
- **Later**: a server-side web page could do it, but it isn't built in this round.

## Checklist

| Launcher tab / window | Feature | Web status | Where in the web UI / notes |
|---|---|---|---|
| Wizard | Server parts: matchmaker, tag secret | **Built now** | `/setup` steps 2-3 |
| Wizard | Game folder, card server path, IPs, controllers | Local agent | game files on the player's PC |
| Card Server | Matchmaker (MatchUrl) + "Write server.json" | **Built now** | Setup step 2, Settings → Matchmaking server (restart needed) |
| Card Server | Online tag secret | **Built now** | Setup step 3, Settings (write-only, restart needed) |
| Card Server | Patched card server path, arguments, start/stop, "wait up to", LM → client delay | Local agent | launching processes |
| Card Server | Card server updates (releases, swap, go back) | Local agent | replaces files on the PC |
| Card Server | `config.ini` Game Server= | Local agent | local game config |
| Profiles (top bar) | Profile name / rename | **Built now** (server name) | Settings → Server name; shown in the app bar. Per-cab profiles stay in the launcher |
| Profiles | New / delete / export / import profiles | Local agent | per-PC game folders |
| Play / All cabs | Start / stop card server, LM, client; start everything; multi-cab | Local agent | launching the game (design below) |
| Play | Check port | Local agent | local sockets |
| Matchmaking | Server browser (region, ping, players, queue, status, version) | Done | Server Browser → Matchmaking servers |
| Matchmaking | Add server, manage list, edit (rename / address), remove | **Built now** | Settings → Server browser list |
| Matchmaking | Show addresses | **Built now** | Settings switch (addresses masked by default) |
| Matchmaking | Use this server | **Built now** | Settings / Setup → "From the server browser" |
| LM Seats | Live LM list and seat map, seat protection | Done | Server Browser → LMs, card menu → LM Seats |
| LM Seats | Pick LM and seat, private LMs | Done | LM Seats |
| LM Seats | Set my cab's TERMINAL No. from a seat click | Done (seat-config) | relay `--allow-seat-change`, pairing by pair code |
| LM Seats | Relay setup (program, hub, token, name, LAN IP), join / stop relay | Local agent | runs the relay process |
| Cab | New serial, new card (`card.ini`) | Local agent | local files |
| Cab | Controllers, keyboard | Local agent | local input config |
| Cab | Graphics (display config), detect / write IPs, socket hook | Local agent | local game config |
| Cab | Test-menu battle mode / TERMINAL No. | TERMINAL No.: Done via relay; battle mode: Local agent | `testmode_pcb.json` lives on the PC |
| (server) | Test-menu style settings the server sends | **Built now** | Settings → Game settings: training time, event (Fes) per weekday, online RTT / delay limits (live) |
| Cards | Load card stats | Done | card page → stats, history |
| Cards | Back up / restore `card.ini` | Local agent | local file |
| Card admin | Find my cards (access code) | Done | Login |
| Card admin | Card settings (record, level, BGM, commentary, radar, quick start, advice, notifications, gamepad, command display, CPU / EX burst level, damage, auto guard, hints, auto heal, infinite EX, fast reload) | Done | card page → Customize (owner's access code required) |
| Card admin | Teams, online tag teams | Done | Teams |
| Card admin | Friends (request, accept, block…) | Done | Friends |
| Card admin | Preview changes, reload, restore card settings from backup | Later | needs card-settings backups on the server |
| Card admin | Change log (every change to my card) | Later | needs a per-card audit log in this server |
| Card admin | Server operator: unlock a card session left open by a crashed cab | Later | operator action, no player data; needs a server route |
| Stats | Recent matches | Done | card page → battle history |
| Health | Events, problems only, match timeline | Later | the server's structured log could feed an operator page |
| Settings | Dark mode | Done | app bar → settings |
| Settings | Themes / skins | Later | |
| Settings | Launcher self-update | Local agent | |
| Settings | Discord Rich Presence | Local agent | |
| Settings | Queue notifications (sound / Windows) | Later | browser notifications from the matchmaker status |
| Diagnostics, Troubleshooting | Diagnostics zip, guided checks | Local agent (zip) / Later (checks) | |
| (new) | Images folder + bulk labeler | **Built now** (labeler is a STUB) | Setup step 4, Settings → Images. The hook (`IImageLabeler`) says "not built yet" and changes nothing |
| (new) | Operator password | **Built now** | Setup step 5, Settings → Operator access |

Summary (43 rows): 10 built now, 11 done before, 14 need the local agent, 6 later, 2 split (TERMINAL No. done via the relay, battle mode local; diagnostics zip local, guided checks later).

## Access rules (built now)

- **Operator** = a browser on the PC running the server (127.0.0.1 / ::1, setting `WebSetup.LoopbackIsOperator`,
  default on), or a browser signed in with the operator password (PBKDF2-SHA256, 210k iterations, stored only as a
  hash in `WebSetup.OperatorPasswordHash`; session token in sessionStorage, header `X-Operator-Session`, 12 h;
  5 wrong passwords per minute per source, then refused). Without a password, setup and settings answer loopback only.
- **Players** can never change server settings. The normal `/ui` source rules still apply (LAN only unless
  `Security.AccessMode` = Open).
- **Cards stay owner-only**: every card write needs the card's access code + chip id. The operator routes take no
  card credentials and have no card-editing action, so the operator can't edit other players' cards.
- Changing or removing the password from another device needs the current one. Turning off loopback access needs a
  password, so nobody is locked out.
- A reverse proxy on the same PC makes outside traffic look like loopback: turn `LoopbackIsOperator` off there.

## Setup and settings

- Until `WebSetup.Completed`, the console prints one line: `Open http://localhost:PORT/setup`, and the operator sees a
  banner in the web UI. Steps: server name, matchmaking server (built-in `""`, a server-browser entry, or an address
  normalized to `http://host:28090/match` with `StunHost`), online tag secret (write-only: the page shows only
  set / not set; never returned or logged; saved to `OnlineTag.TagSecret` in server.json), images folder + labeler,
  operator password. Every step can be skipped; `WebSetup.StepsDone` records it.
- **Opens by itself** until setup is finished or skipped ("Skip all" counts as finished), upgraded installs included:
  - A browser page load from this PC (or a signed-in operator moving around the web app) goes to `/setup`. Only the
    web UI's pages redirect (GET/HEAD asking for HTML); never the cabs' card server (POST /), `/match`, `/status`,
    `/tag`, the `/ui/*` JSON APIs, `_framework` or other static files. Players and remote visitors see the normal
    pages with a "server isn't set up yet" banner.
  - At start the server opens the setup page in this PC's default browser: Windows through the shell, Linux with
    `xdg-open` only when DISPLAY or WAYLAND_DISPLAY is set and the process is interactive; otherwise it only prints the
    line. Off with `WebSetup.OpenSetupInBrowser: false` or the `--no-browser` flag. It never stops startup.
- `/settings` edits the same items plus the server browser list and game settings.
- Every write: validate (bound like startup: types and MiniValidation), back up `server.json` to
  `server.json.bak-web-yyyyMMdd-HHmmss-fff` (last 20, user-only on Linux), write a temp file and move it over.
  BOM, comments' neighbours and unknown keys are kept (comments themselves are dropped by the JSON writer).
- **Live**: server name, images folder, password, loopback access, training time, event days, online limits, server
  browser list. **Restart needed**: matchmaking server (MatchUrl / StunHost / Enabled) and the tag secret, because
  the matchmaking and /tag clients are built at startup. The page lists what needs a restart until it happens.
- If the `CardServerConfig__OnlineTag__TagSecret` environment variable is set it wins; the page says so.

Routes: `GET ui/operator/status` (public, no values), `POST ui/operator/login|logout`,
`GET|POST ui/operator/settings`, `POST ui/operator/setup` (`step` = name, matchmaking, tagsecret, images, password,
finish; `skip`), `POST ui/operator/servers` (`op` = add, update, remove), `POST ui/operator/images/scan|label`.

## Local agent design (not implemented)

Same pattern as web seat change (docs/LM-BROWSER.md, stand-in `feature/seat-config`):

1. **Opt-in per action, off by default, on the player's PC.** Relay flags (or launcher checkboxes that pass them):
   `--allow-launch`, `--allow-game-config`, `--allow-patch`. The relay advertises caps (`launch1`, `gamecfg1`,
   `patch1`) next to `seat1`; the hub sends a command only to a relay that has the cap.
2. **Pairing**: the same relay pair code. Only a card paired with the code can send commands to that relay.
3. **Path**: web page → card server (card's access code checked, rate-limited) → hub with the control token →
   only that relay → result back (`Ok`, `Off in your relay`, `Close your cab first`, `Not paired`…).
4. **Whitelist, not commands**: the web sends an operation name and small validated values (e.g. `launch` +
   profile name, `set-display` + width/height). Program paths, game folders and patch packs come from the relay's
   own config file, never from the web.
5. **Safety**: refuse game-file edits while the cab runs (the seat-change cab check), back up before writing, read
   back, keep backups; launching only starts known executables; patching verifies the pack's hash first.
6. **Launcher as executor**: if the launcher is installed, the relay can hand the operation to it over a loopback-only
   API with a per-install token, so Wine / Proton and multi-cab logic stay in the launcher.
