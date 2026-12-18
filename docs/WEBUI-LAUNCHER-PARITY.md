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
| Wizard | Game folder, card server, IPs | **Built now** (cabs on this PC) | Setup step 5 "Game folders", Settings → Game folders. Cabs on other PCs: local agent |
| Wizard | Card server path, controllers | Local agent | launching / local input config |
| Card Server | Matchmaker (MatchUrl) + "Write server.json" | **Built now** | Setup step 2, Settings → Matchmaking server (restart needed) |
| Card Server | Online tag secret | **Built now** | Setup step 3, Settings, and a write-only field per row in the Server Browser. Stored per matchmaker (`OnlineTag.TagSecrets`) so switching back reuses it; never returned or logged. The matching secret is applied automatically after a switch. Settings on the built-in matchmaker can **Generate new secret** (copy / download once). A rotated secret is applied live (no restart). |
| Card Server | Patched card server path, arguments, start/stop, "wait up to", LM → client delay | Local agent | launching processes |
| Card Server | Card server updates (releases, swap, go back) | Local agent | replaces files on the PC |
| Card Server | `config.ini` Game Server= | **Built now** (cabs on this PC) | Settings → Game folders → card server: this server, the matchmaker's, a server-browser entry or an address (also `lmnfig.ini`) |
| Profiles (top bar) | Profile name / rename | **Built now** (server name) | Settings → Server name; shown in the app bar. Per-cab profiles stay in the launcher |
| Profiles | New / delete / export / import profiles | Local agent | per-PC game folders |
| Play / All cabs | Start / stop card server, LM, client; start everything; multi-cab | Local agent | launching the game (design below) |
| Play | Check port | Local agent | local sockets |
| Matchmaking | Server browser (region, ping, players, queue, status, version) | Done | Server Browser → Matchmaking servers |
| Matchmaking | Add server, manage list, edit (rename / address), remove | **Built now** | Settings → Server browser list; Server Browser → "Add server" (operator: shared list after a /status check; players: "My servers" in their browser) |
| Matchmaking | Region badge | **Built now** | operator sets it per entry (Add server dialog, region chip, Settings column); otherwise guessed from the name |
| Matchmaking | Show addresses | **Built now** | Settings switch (addresses masked by default) |
| Matchmaking | Use this server | **Built now** | Server Browser per-row "Use this server" (operator only; players see it disabled with a hint). Settings / Setup still have "From the server browser". Restart needed for /tag clients. |
| LM Seats | Live LM list and seat map, seat protection | Done | Server Browser → LMs, card menu → LM Seats |
| LM Seats | Pick LM and seat, private LMs | Done | LM Seats |
| LM Seats | Set my cab's TERMINAL No. from a seat click | Done (seat-config) | relay `--allow-seat-change`, pairing by pair code |
| LM Seats | Relay setup (program, hub, token, name, LAN IP), join / stop relay | Local agent | runs the relay process |
| Cab | New serial, new card (`card.ini`) | Local agent | local files |
| Cab | Controllers, keyboard | Local agent | local input config |
| Cab | Graphics (display config), write IPs, socket hook | **Built now** (cabs on this PC) | Settings → Game folders: Windowed, BorderlessWindow, FramerateLimit, Resolution, OpeningScreenSkip, IpAddress, DisableSocketHook=False. IP detection: local agent |
| Cab | Test-menu battle mode / TERMINAL No. | **Built now** (cabs on this PC); relay for other PCs | Settings → Game folders: TERMINAL No. and "all battle modes online" in `29\testmode_pcb.json` |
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
| (new) | Operator accounts (replaced the single operator password, 2026-12-17) | **Built now** | First-time setup, Accounts page ([SERVER-ACCOUNTS.md](SERVER-ACCOUNTS.md)) |

Summary (45 rows): 15 built now, 11 done before, 12 need the local agent, 6 later, 1 split (diagnostics zip local, guided checks later). "Cabs on this PC" = game folders on the PC that runs this server; cabs on other PCs still need the local agent.

## Access rules (built now)

- **Operator** (changed 2026-12-17: everyone signs in, see [SERVER-ACCOUNTS.md](SERVER-ACCOUNTS.md)) = a browser signed
  in with an operator account. Before that it was a browser on the PC running the server (127.0.0.1 / ::1, setting
  `WebSetup.LoopbackIsOperator`, default on), or a browser signed in with the operator password (PBKDF2-SHA256, 210k iterations, stored only as a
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
  set / not set; never returned or logged; saved to `OnlineTag.TagSecret` and `OnlineTag.TagSecrets` per matchmaker
  origin so switching back reuses it), images folder + labeler,
  game folders, operator password. Every step can be skipped; `WebSetup.StepsDone` records it.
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
  browser list. Settings can also generate a new shared secret when this server is the matchmaker; the value is
  returned once for copy or download and is never logged or shown again. **Restart needed**: matchmaking server
  (MatchUrl / StunHost / Enabled), because those clients are built at startup. A changed tag secret is applied live
  (SecurityGuardMiddleware and outbound /tag HttpClients). The page lists what needs a restart until it happens.
- If the `CardServerConfig__OnlineTag__TagSecret` environment variable is set it wins; the page says so.

Routes: `GET ui/operator/status` (public, no values), `POST ui/operator/login|logout`,
`GET|POST ui/operator/settings`, `POST ui/operator/setup` (`step` = name, matchmaking, tagsecret, images, games, password,
finish; `skip`), `POST ui/operator/servers` (`op` = add, update, remove), `POST ui/operator/use-server` (switch the active matchmaker;
applies that server's stored tag secret), `POST ui/operator/tag-secret/generate` (operator only; returns the new secret once),
  `POST ui/operator/images/scan|label`.

## Game folders (built now, operator only)

Settings → **Game folders** and setup step 5 (skippable). For cab folders **on the PC that runs this server** (the
server reads and writes the files itself). One entry per cab, e.g. `EXVS2IB_V29`, `_P2`, `_P3`, `_P4`.

- **Adding a folder**: type the full path or use the folder browser (operator only; drives / folders only, no files,
  hidden and `$` folders skipped, off with `GameFolders.AllowBrowse: false`). A folder counts as a game folder with
  `vsac29_Release*.exe` plus `config.ini` and/or `29\testmode_pcb.json`. Network shares and relative paths are
  refused. The list is saved in server.json `GameFolders.Folders` (name + path). Removing an entry never touches the
  folder.
- **Files and keys it edits** (nothing else; never exe / dll / `card.ini` / `SnowLauncher.ini`):

  | File | Section / key | From the page |
  |---|---|---|
  | `config.ini` | `[config] Server` | card server: this server (`127.0.0.1:<port>`), the matchmaker's card server (MatchUrl host:port), a server-browser entry (its host:port) or a typed `host[:port]` (default 28080) |
  | `config.ini` | `[config] IpAddress` | game IP (IPv4) |
  | `config.ini` | `[config] Windowed`, `BorderlessWindow`, `OpeningScreenSkip` | display (True / False; None, SkipReminder, SkipBrand, SkipAll) |
  | `config.ini` | `[display] Resolution`, `FramerateLimit` | display (`720p`…`2160p`; True / False) |
  | `lmnfig.ini` | `[config] Server` | same card server (checkbox "also for the LM"; skipped when the folder has no lmnfig.ini) |
  | `lmnfig.ini` | `[config] IpAddress` | LM IP (IPv4) |
  | `lmnfig.ini` | `[config] DisableSocketHook` | only ever set to `False` (fix for an LM that won't reach the relay), like the launcher |
  | `29\testmode_pcb.json` | `.TestModeParam.game.networkId` | TERMINAL No. 1-16 |
  | `29\testmode_pcb.json` | every `….battleMode` | "set all to 0 (online)", like the launcher |

- **INI edits** keep every other byte: BOM or not, CRLF / LF, comments (`# IpAddress=` stays a comment), key order
  and spacing; a missing key is added after its section's last key. **testmode_pcb.json** is an svd1 container
  (header, SHA-1, JSON body, trailing bytes): only the digits of the changed values are replaced, the SHA-1 is
  recomputed, the trailing bytes are kept, and only svd1 version 1 with a correct checksum is changed.
- **Safety**: preview first (a table of file / setting / before → after; addresses masked unless "Show addresses");
  "Confirm and save" applies exactly that preview (a fingerprint of the three files; if anything changed since, the
  save is refused as stale and a new preview is shown). Only while that cab's game is closed (a `vsac*` process
  running from that folder; a sibling like `_P2` doesn't count; on Linux / Wine an exe whose folder can't be told
  counts as running). Every file is backed up first to `<file>.bak-web-yyyyMMdd-HHmmss-fff` (last 20 kept), written
  to a temp file and moved, read back and checked; if a check fails every file is put back. **Undo** restores the
  latest save's backups (also only while closed; the state before the undo is kept as `.bak-preundo-…`; a second
  Undo goes one save further back).
- **Privacy**: the serial, `card.ini`, BootToken and access codes are never read out, shown or logged (the page only
  says whether a serial is set). The log names the cab, files and keys, never values.
- Routes (operator only, 403 otherwise): `GET ui/operator/games`, `POST ui/operator/games/folders` (`op` = add,
  rename, remove), `POST ui/operator/games/preview|apply|undo`, `GET ui/operator/games/browse?path=`.
- Not edited (launcher / local agent): serial and card (`card.ini`), keyboard / controllers, SnowLauncher.ini, IP
  detection, starting / stopping the game.

## Server browser: Add server (built now)

- **Operator**: "Add server" (name, address, optional region) checks the matchmaker's `/status` first; if it doesn't
  answer, "Add anyway" saves it. It goes to the shared list (`LmBrowser.ServerBrowser.Servers`, with `Region`). The
  region chip of a listed server is clickable for the operator (known codes LA, NA, EU, JP, SEA, AU, LAN or own text).
- **Players / remote visitors**: the same dialog saves to "My servers" in their own browser (localStorage, up to 20),
  shown in the table with a "My server" chip and a remove button, checked at most once a minute each.
- **Checks go through this server** (`POST ui/servers/probe`): http / https only; the path is always `/status`; no
  redirects, no proxy, no cookies; 3 s timeout; at most 64 KiB read. For players the host is resolved and refused if
  **any** address is private, loopback, link-local, CGNAT, multicast, reserved, documentation or a cloud metadata
  address (IPv4, IPv6, IPv4-mapped, 6to4 and NAT64 included), and the connection goes only to the checked addresses
  (no second lookup). Ports below 1024 other than 80 / 443 are refused for players. Players get
  `ServerBrowser.PlayerProbesPerMinute` checks a minute per source (default 12, then 429); the operator isn't limited
  and may check LAN addresses.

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
