# Server accounts, player list and all options

Added 2026-12-17. People who manage a server each sign in with their own **username and password**. There are two
roles:

- **Admin**: can do everything, including adding, changing and removing accounts and reading the audit log.
- **Operator**: can do only what an admin ticks for that person (see the permission list below).

The old single operator password is retired. See "Upgrading a server" below.

## First-time setup (new server)

1. Start the server. While there is no admin account, the console and log print a **setup code** like
   `ABCD-EFGH-JK23`. The code is also written to `Data/operator-setup-code.txt` next to the server, readable only by the
   server's user (0600 on Linux).
2. On the PC running the server, the browser opens on its own with the code already filled in. From anywhere else,
   open the web UI and type the code.
3. Choose the admin username and password. You are signed in, and the code stops working and its file is deleted.

The setup code is the only thing that can create the first admin. Wrong codes count toward the sign-in rate limit.
A new code is made on every start until an admin exists. Until then nobody can sign in, and that includes the PC
running the server.

## Upgrading a server that had the operator password

If `server.json` has the old `WebSetup.OperatorPasswordHash` and there are no accounts yet, the first-admin form also
accepts **the old operator password, once**, instead of the setup code. Using it creates the admin and clears
`OperatorPasswordHash` from `server.json` and from the running server, so the old password never works again.
The setup code is printed as well, so either one works.

Until the admin is created, nobody can sign in with the old password (not even on the PC running the server) and the
operator pages stay closed. Public pages (cards, player list, leaderboards) and matchmaking are not affected.

## Signing in

- Passwords are stored as PBKDF2-SHA256 hashes (210,000 iterations, random salt for each person) in
  `Data/operator-accounts.json`, readable only by the server's user (0600, written to a temp file and moved into place).
  They are compared in constant time. An unknown username takes the same time as a wrong password.
- A sign-in lasts `WebSetup.SessionHours` (12 hours by default) in that browser tab. **Sign out** ends it. Changing or resetting a password, or
  turning off or deleting an account, ends that person's sign-ins right away.
- Limits: 5 wrong tries per minute from one address, and 10 wrong tries in 15 minutes locks that username for
  15 minutes. Two password checks run at a time at most, so sign-ins can't slow matchmaking.
- **Sign-in everywhere** (since 2026-12-17): once an admin account exists, everyone signs in with their username and
  password, including a browser on the PC running the server. Being on that PC gives no access by itself, so a reverse
  proxy on the same PC can't let outside visitors in either. The old `WebSetup.LoopbackIsOperator` setting is retired:
  it is ignored whatever `server.json` says (old servers often have `true`), it is locked on the All options page, the
  Settings page refuses to change it, and its switch is gone. The only thing the server PC still decides is whether a
  signed-in operator sees details limited to that PC (LM program paths, master key file path).
- **What existing operators must do after this update:** sign in with an account from every browser, the server PC
  included. A server that hasn't created its admin yet still shows the setup code, and the server PC's browser still
  opens with it filled in (the code is still required).
- Everyone can change their own password under **Accounts → My account**. They have to enter their current password.

## Accounts page (admins)

Add a person (username, password, role, permissions), change role or permissions, turn an account off or on, reset a
password, or delete it. The server refuses to remove, turn off or demote the **last admin**. Admins can't change their own
role or turn off or delete their own account.

## Permissions

Every operator endpoint checks these on the server side for every request. Hiding a button is never the only check.

| Permission | What it opens |
|---|---|
| `players` | Players page: counter, list, player details |
| `players_manage` | Stop a player's search |
| `moderation` | Bans page; ban, timeout and unban from the Players page |
| `player_ips` | See player IP addresses (player list, details, IP bans). Without it, IPs are hidden and IP bans can't be added or removed |
| `settings` | Settings and Setup pages |
| `games` | Game folders on this PC |
| `lmhub` | LM hub panel |
| `masterlist` | Master server listing |
| `tagkeys` | Tag keys and invites |
| `matchlog` | Federation match log |
| `config_view` | See the All options page |
| `config_matchmaking` | Change matchmaking options |
| `config_lm` | Change LM options |
| `config_card` | Change card server options |
| `restart` | Restart the server |

Admin only (can't be given to an operator): accounts, audit log, the admin sections of All options (Security, WebSetup,
HubPass, AutoUpdate) and the "This PC" switch.

## Players page

`/operator/players` shows who's on: a live counter (online, searching, in a room, in battle) and a list with name,
status, mode, region, connection, level, Client and hook version, and how long they've been online. Search by name or
pilot ID, filter by status, and page through the list (50 per page). IP addresses appear only with `player_ips`.

The page polls every 10 seconds. The server builds the list from the cached public player list and the presence
store at most every 3 seconds, however many operators have it open. Measured on a dev box with 200 players online: a
rebuild takes about 54 µs, a cached read about 0.2 µs, and a search or page about 0.2 µs. Nothing runs when nobody has
the page open.

Actions, by permission:

- **Player details** (`players`): profile fields and, with `moderation`, their active bans and timeouts.
- **Stop search** (`players_manage`): their game shows "matching canceled". This only works on a search that hasn't
  formed a room yet, and a team search stops for the whole team.
- **Timeout / Ban / Unban** (`moderation`): timed or permanent, with a reason. These use the same card ban list as the
  Bans page. There is no live connection to drop, so a timeout is the way to "kick": the player can't search again
  until it ends.

## All options

`/operator/options` lists every option in `server.json` (529 today) in sections: card server, matchmaking, LM, and admin.
Each option shows its description (from the code's documentation), the current value, the default, and whether it
applies **right away** or **after a restart**. Each has a **Reset** button. Search by name or description, or show only
the ones changed from the default.

- Saving is all or nothing. The server checks every value (type, range, choices), backs up `server.json`
  (`server.json.bak-web-*`) and writes it atomically.
- Options that apply right away: ServerName, RegionCode, WebSetup.ImagesFolder,
  GameConfigurations.TrainingMinutes, LoadBlackList.ThresholdDelayedRtt, LoadBlackList.ThresholdDelayedFrame,
  PlayerList.PublicPlayerList, PlayerList.ListPublicRooms. Everything else is saved and marked "applies after restart"
  until the server restarts. **Restart server** needs the `restart` permission. Under systemd the service manager starts
  it again. Otherwise the server starts a new copy of itself, which waits for the old one to exit.
- Secrets (OnlineTag.TagSecret, OnlineMatching.StunPass, Friends.Shared.Enrollment.GatewaySecret,
  Friends.Shared.AuthorityKey, MasterServer.HubKey) are write-only. The page shows only whether one is set, and the audit
  log never records the value.
- Locked (shown, not editable here):
  - `Relay.ForwardData`: game-packet relaying stays off. Players who can't connect need their own connection fixed.
  - `NetcodeCheck.*` and `HookLock.*`: these keep netcode on for every player.
  - `WebSetup.Completed` and `WebSetup.StepsDone` are set by the Setup page. `WebSetup.OperatorPasswordHash` and
    `WebSetup.LoopbackIsOperator` are retired.
  - `Relay.ForwardData` now defaults to **off** in code (was on). A `server.json` without the key keeps relaying off.
  - Lists of entries (Federation.Peers, GameFolders.Folders, LmBrowser.ServerBrowser.Servers,
    Friends.Shared.Enrollment.Gateways, OnlineTag.TagSecrets) are edited on their own panels or in `server.json`.
- Reads are cached. The file is read again only when it changes.

## Audit log

Admins see every operator action at `/operator/audit`, newest first, with who, when, what, on what, and details
(old → new for option and permission changes, with secrets masked). This covers account changes, sign-in setup,
settings and option saves, restarts, bans, stopped searches and viewed player details. The last 1,000 entries are in
memory. Every entry is also appended to `Data/operator-audit.log` (0600) by a background writer, so saving an entry
never waits on the disk.

## Files

All in `Data/` under the server folder. Updates and deploys keep this folder.

| File | What |
|---|---|
| `operator-accounts.json` | Accounts (hashes only), 0600 |
| `operator-setup-code.txt` | One-time setup code, only while there is no admin, 0600 |
| `operator-audit.log` | Audit log, JSON lines, 0600 |

If `operator-accounts.json` can't be read, it is renamed to `operator-accounts.json.unreadable-<time>`, a warning is
logged, and the server goes back to first-time setup with a new setup code.


## Managing the server from the web UI (2026-12-17)

Every page needs a signed-in account. Each page checks its permission on the server. Admins can do everything.

| Page | Permission | What it does |
|---|---|---|
| Dashboard | dashboard | Health, players online, searching, in battle, rooms, matches in the last hour, recent errors, and red/green checks for ports, STUN, master server, updates, federation peers, maintenance and errors. Cached for 5 seconds. |
| Maintenance | maintenance (restart needs restart) | Drain mode: new searches stop, running battles finish. Restart when drained, with a time limit. Auto-restart schedule (times, days, drain minutes, max drain minutes). |
| Logs | logs | Live tail with search and "errors only", and a masked log bundle download. Addresses are masked unless the account has player_ips. |
| Updates | updates (install and rollback: admins only) | Running version, staged signed update, history, previous build. One-click check, install and rollback through the root update helper. |
| Backups | backups (or admin) | Download server.json, restore an uploaded server.json, change history with one-click revert. Locked settings (Relay.ForwardData, NetcodeCheck, HookLock, retired WebSetup keys) keep their current values on restore or revert. |
| Federation | federation (peer changes: admins only) | Peers and their state, federated server manager (add, turn off, remove saved peers; applies after a restart), key manager (this server's id and identity key state), federation and friends settings. |
| Security | security (allowlist, webhook and other accounts' sessions: admins only) | Own sessions, end a session, sign out everywhere, two-factor sign-in (admins) with recovery codes, operator-page address allowlist, optional Discord webhook alerts. |
| All options | config_view and the group permissions | Every option, grouped by section. Simple view shows the common options; Advanced shows all. |
| Accounts | admin | Accounts, permissions, role presets Moderator and Viewer. Every account can change its own password (current password required). |

Security notes:
- Two-factor codes are TOTP (6 digits, 30 seconds, one step of clock drift). A code can't be used twice. Recovery codes are stored hashed and work once.
- The address allowlist applies to operator pages and APIs only. The server PC (loopback) is always allowed, so an admin can recover.
- HTTPS: the server doesn't terminate TLS itself. Put it behind a reverse proxy (Caddy, nginx) with a certificate; the Security page says so.
- Discord alerts: server started, clean stop, started after an unexpected stop, signed update ready, error spike, federation peer dropped or back. Messages have no player names or addresses. A stopped server can't send "down" itself; the next start reports an unexpected stop.
- One-click updates: the matchmaker doesn't run as root and never replaces its own files. It writes Data/operator-update-request.json; the exvs2-mm-update-request.path unit (root) runs "auto-update web-request". Only releases verified against the built-in release keys are staged, and apply checks them again. Rollback puts back the build kept in previous/ and checks its health; pressing rollback again returns to the newer build. Install these units once:
      sudo cp tools/vps/exvs2-mm-update-request.service tools/vps/exvs2-mm-update-request.path /etc/systemd/system/
      sudo systemctl daemon-reload && sudo systemctl enable --now exvs2-mm-update-request.path
  Drain first on the Maintenance page so no battle is cut off.
- Federation key rotation with a grace period isn't available: the server id is a hash of the identity key, and peers pin that id. Changing the key would need every peer to add this server again.
- Relay.ForwardData and the netcode locks stay locked in the web UI.

First-time setup wizard: Name (with optional import of an existing server.json), Admin setup/keys (the admin account is made first; keys are generated and offered as a one-time backup download), Master server (optional), Federation, Matchmaking (prefilled from the current template), Card server (optional), LM setup (optional), Test everything (ports, STUN, master server, federation and the other dashboard checks), Finish.

Performance: nothing new runs on the match path. Drain is one flag read when a search starts. The dashboard is built only when opened and cached for 5 seconds, the scheduler wakes every 15 seconds, alerts check every minute.
