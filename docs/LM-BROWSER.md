# WebUI server browser, LM list and LM picker

**Status: local test build (Nov 18 2026).** Tested with unit tests, simulated LM data and mock matchmakers only. It
has not been tried against a real hub or a real cab yet.

This adds three things to the card server's web page, in the page's current MudBlazor style:

- **Server Browser** (left menu, `/ServerBrowser`, no login): a *Matchmaking servers* tab and an *LMs* tab.
  - The servers tab has the same rows as the launcher's server browser: region badge, name, status, ping bars, online,
    searching, in match, matches and version. **IN USE** marks the matchmaker this card server is set to.
  - The LMs tab lists the relay hub's public LMs, each with a 4×4 seat map (seats 1-16).
- **LM Seats** (a button on the card menu, `/Cards/Lms/{ChipId}`): pick the LM your own relay should use. This is the web
  side of the launcher's LM Seats tab, so a player can use either one.

Nothing on these pages or in their APIs contains hub tokens, join codes, IP addresses, hosts, pcb serials or card
data. Other homes' relay names are masked (`home-a` becomes `ho•••a`, using the same rule as the launcher). Private LMs
never appear in the public list.

## Seat states and seat protection

The seat states and rules match the launcher (`Exvs2Launcher.Core.Relay.SeatMap`, docs/LM-SEATS.md in exvs2-launcher):

| State | Meaning | Can pick? |
|---|---|---|
| `Free` | nobody on it | yes |
| `Taken` | a cab from another home is playing on it | **no**: the cab already playing keeps its seat |
| `Held` | that home's relay dropped, and the hub keeps the seat for it for about 60 s | **no** |
| `Yours` | one of your cabs, through your paired relay | yes (it's already yours) |
| `Full` | free, but the LM has no room for another cab | no |

- A pick is checked against a hub list that is at most `PickFreshSeconds` old (default 2 s). If the seat was taken
  in the meantime, the pick is refused.
- If the hub doesn't answer, or the list is stale, nothing is changed.
- A full LM is refused, unless one of your cabs is already on it.
- If your cab is playing on another LM, the pick first asks for confirmation (`CabPlaying`). Once confirmed, it's
  saved with `applyWhenIdle: true`, which means the launcher switches only after that cab leaves. Nothing is ever
  kicked.
- On isolated LMs this is stricter than the hub, just like the launcher: a seat number used in any home isn't
  offered.
- The page refreshes every `RefreshSeconds`. A planned seat that someone takes in the meantime is dropped from the
  page, with a note.
- The seat number comes from the cab's **TERMINAL No.** (seat N = session port 48000+N). A picked seat reserves
  nothing on the hub; it tells you which terminal number to set, as in the launcher.

## Pairing (no code for public LMs)

1. On the web, the player picks an LM, optionally with a seat. The card server stores the pick under an opaque card
   reference: HMAC-SHA256 of the chip id and access code with a random server key (`lm_pair_secret.txt`, user-only).
   The access code is never stored.
2. When the launcher signs in with that card (LM Seats tab), it calls `POST /ui/lms/pair` with the card's access code,
   chip id and its relay name. This is the same card authentication as every other `/ui` route the launcher already
   uses with the current card server. The reply is the card's pick: `lmId`, `seat`, `isPrivate` and `applyWhenIdle`.
3. The launcher starts or switches its relay with `--lm <lmId>`. Public LMs need no code. For a **private** pick,
   the launcher uses the join code it already has (DPAPI-saved), or asks for it. The web page checked the code with
   the hub once and threw it away.
4. With the relay name known, the web page shows that relay's seats as **YOURS** / "You", and the *Your relay* panel
   shows where your cab is playing.

## API contract (v1)

All replies are JSON with camelCase names. Routes follow the existing `/ui` source rules: LAN only, unless
`Security.AccessMode = Open`. The `POST` bodies carry `accessCode` + `chipId`, like the rest of the WebUI, never in
URLs. `404` means the feature is off (`LmBrowser.Enabled` / `LmBrowser.ServerBrowser.Enabled`).

### `GET /ui/servers`
```json
{ "success": true, "status": "Ok", "refreshSeconds": 15, "updatedUtc": "2026-11-18T13:43:43Z",
  "servers": [ { "name": "LA (Los Angeles)", "regionCode": "LA", "regionLabel": "Los Angeles",
                 "reachability": "Online|Offline|Unknown|NoAddress", "pingMs": 7, "signalBars": 4,
                 "online": 23, "searching": 4, "inMatch": 16, "matches": 312, "version": "0.6.0-pre",
                 "service": "exvs2-matchmaking", "updatedAt": "2026-11-18T13:43:43Z", "inUse": true, "rateLimited": false } ] }
```
- The card server probes each matchmaker's public `GET /status`, the same reply the launcher reads. Probes run at
  most once per `ProbeSeconds`, or the matchmaker's `cacheSeconds` if that's longer, with a `ProbeTimeoutMs` timeout.
- The ping is measured from the card server. Region and ping buckets use the launcher's rules (`ServerRegion.Infer`,
  `PingQuality`: ≤50 / ≤100 / ≤180 ms).
- `Unknown` means the server answered but had no `/status`, or it rate-limited the probe.

### `GET /ui/lms` (public) and `POST /ui/lms/mine` `{accessCode, chipId}`
```json
{ "success": true, "status": "Ok|HubDown|Invalid", "message": null, "stale": false,
  "updatedUtc": "...", "refreshSeconds": 10,
  "lms": [ { "id": "casual", "name": "Casuals", "description": "...", "cabs": 6, "maxCabs": 8, "seatsFree": 2,
             "relays": 4, "shared": true, "isDefault": false, "isPrivate": false, "isYourPick": false, "youAreHere": true,
             "seats": [ { "seat": 1, "state": "Taken", "who": "ho•••a", "sinceUtc": "...", "canPick": false },
                        { "seat": 2, "state": "Yours", "who": "You", "sinceUtc": "...", "canPick": true } ],
             "otherCabs": [] } ],
  "you": { "paired": true, "relayName": "cab-7f3e21", "pairedUtc": "...", "pickLmId": "main", "pickLmName": "Main",
           "pickSeat": 3, "pickIsPrivate": false, "applyWhenIdle": true, "pickUtc": "...",
           "playingLmId": "casual", "playingSeats": [2] } }
```
- `seats` always has 16 entries. `otherCabs` lists cabs that aren't on a standard seat port.
- `you` only appears on `/mine`. `relayName` is your own relay name, sent only to you.
- `stale: true` means the hub didn't answer and this is the last good list.

### `POST /ui/lms/prefer` `{accessCode, chipId, lmId, seat?, joinCode?, confirmMove}`
```json
{ "success": true, "status": "Ok", "message": "Saved. ...", "you": { ...as above... } }
```
- `status` is one of `Ok`, `Invalid`, `NotFound`, `SeatTaken`, `SeatHeld`, `LmFull`, `CabPlaying` (send again with
  `confirmMove: true`), `WrongCode`, `PrivateOff` or `HubDown`.
- `joinCode` is only for a private LM. It's checked with the hub once and never stored, logged or returned. Each card
  gets 5 checks per 10 minutes.

### `POST /ui/lms/clear` `{accessCode, chipId}`
Forgets the pick (`status: "Cleared"`). The pairing is kept.

### `POST /ui/lms/pair` `{accessCode, chipId, relayName}` (launcher)
```json
{ "success": true, "status": "Ok|Invalid", "lmId": "main", "isPrivate": false, "seat": 3, "applyWhenIdle": false, "pickUtc": "..." }
```
- `relayName` is 1-32 of `A-Z a-z 0-9 - _ .`, the relay's `--relay-id`.
- `lmId: null` means no pick: use the hub's default or the launcher's own choice.
- Seat protection stays with the launcher and the hub. If `applyWhenIdle` is true, don't switch while one of your cabs
  holds a seat.

### Shared field names with the launcher
The LM and seat fields (`id`, `name`, `description`, `cabs`, `seatsFree`, `maxCabs`, `relays`, `shared`, `isDefault`,
`seats[].seat`, `sinceUtc`) are the hub's `relay list-lms --json` v1 names, the same ones the launcher's `RelayJson`
parses. The web adds `state`, `who` and `canPick` per seat, computed with the launcher's rules, so both sides show the
same states and masked names.

## Configuration (`server.json` → `CardServerConfig.LmBrowser`)

| Key | Default | |
|---|---|---|
| `Enabled` | `false` | turns on the `/ui/lms*` routes and the LM tab |
| `Source` | `Cli` | `Cli` runs `RelayProgram relay list-lms --hub HubAddress --token-file TokenFile --relay-id ListRelayId --json`, which works with the 0.3.2 hub today. `Http` reads `HttpUrl` (the proposed hub endpoint, below). `File` reads `FilePath` (the same JSON, for demos and tests) |
| `RelayProgram`, `HubAddress`, `TokenFile`, `ListRelayId` | | for the `Cli` source. The token stays in its file and is never read by the page. The hub address is never shown |
| `RefreshSeconds` / `PickFreshSeconds` / `TimeoutSeconds` | 10 / 2 / 15 | each refresh is one short tunnel connection, and a timed-out CLI is killed by its own process handle |
| `AllowPrivate` | `true` | lets a player pick a private LM by id + code on the web (`Cli` source only) |
| `PreferenceFile` / `PairSecretFile` | `lm_prefs.json` / `lm_pair_secret.txt` | written user-only. They hold card references, relay names and picks: no access codes, chip ids or join codes |
| `SeatControlTokenFile` | `""` | the hub's **control** token (`hub --control-token-file`, not the relay token). Empty turns web seat change off. With it the card server runs `RelayProgram relay seat-control --hub HubAddress --control-token-file F ...` |
| `SeatStatusSeconds` | 8 | how long a relay's seat status (cab seat, on/off) is cached |
| `ServerBrowser.Enabled` | `true` | `/ui/servers` |
| `ServerBrowser.Servers` | `[]` | `[{ "Name": "LA (Los Angeles)", "Url": "http://host:28090" }]`. The URL may be the base, `/match` or `/status` |
| `ServerBrowser.IncludeConfiguredMatchmaker` | `true` | also lists `OnlineMatching.MatchUrl` as "This server's matchmaker" if it isn't in the list |
| `ServerBrowser.ProbeSeconds` / `ProbeTimeoutMs` | 15 / 3000 | |

The players can't change the card server's matchmaker from the web, because that's an operator setting. The launcher
can still pick one for the player's own card server.

## Web seat change (stand-in `feature/seat-config`)

Clicking a free seat on the LM your relay is on (Server Browser → LMs, or "Set my cab to seat N" on LM Seats) asks
**your own relay** to change your cab's TERMINAL No. (`.TestModeParam.game.networkId` in `testmode_pcb.json`), so the
next boot takes that seat.

Flow: page → `POST /ui/lms/seat` (card checked, 10 per minute per card) → `relay seat-control` with the control token
→ hub (checks the relay is online and has seat control, the LM is the relay's LM, the seat is 1-16 and free, the LM
isn't full) → only that relay → relay (seat change on, file configured, pair code right, cab closed) → backup, patch
only that number, read back → hub holds the seat for that relay for 120 s (`name (reserved)` in the list; shown to
others as Held, to you as Yours).

Pairing for seat change needs the relay's **pair code** (shown on the relay console when `--allow-seat-change` is on,
kept in `seat-pair.code` next to the token file). Pairing by name alone can't change seats. Web: LM Seats → "Pair
with your relay" (`POST /ui/lms/pairweb {accessCode, chipId, relayName, pairCode}`; the code is checked against the
relay before it's saved). Launcher: `/ui/lms/pair` gains `seatCode`. The code is stored with the pick in
`PreferenceFile`, never sent back to the page, and handed to the CLI through a user-only temp file.

`LmPairingInfo` gains `seatChange` (`Unavailable`, `NotPaired`, `NeedCode`, `On`, `Off`, `PairCodeWrong`,
`RelayOffline`, `Unsupported`, `HubDown`), `cabSeat`, `cabRunning`, `relayLmId`. `POST /ui/lms/seat {accessCode,
chipId, lmId, seat}` returns `{success, status, message, seat, holdSeconds, you}`; status is the relay/hub status
(`Ok`, `CabRunning`, `SeatChangeOff`, `NotConfigured`, `PairCodeWrong`, `SeatTaken`, `SeatHeld`, `LmFull`,
`WrongLm`, `RelayOffline`, `Unsupported`, `BadFile`, `WriteFailed`, `Timeout`) or `NotPaired`, `NeedCode`,
`Unavailable`, `Invalid`.

## Hub changes (proposed, not made here)

The web side works with the 0.3.2-test hub (`feature/relay-json` a2a2a30) as it is: the list goes through
`relay list-lms --json`, and private codes are checked through `relay seats --lm ID --lm-code-file F --json`. Picks
are stored on the card server and handed to the launcher through `/ui/lms/pair`. The relay behaviour stays as it is.
To make the hub the place where the preferred LM lives, as planned, and to drop the CLI process per refresh, the hub
would need these changes:

1. **Read-only LM list over HTTP(S):** `GET /lms` on a separate, optional port (`--status-port`). It would return the
   exact `--json` v1 line (public LMs only, no codes or IPs), cacheable for a few seconds and rate-limited per source.
   This matches the `Http` source here.
2. **Stored preferred LM per pairing key:** a `SetPreference {pairKey, lmId, codeVerified}` message, sent by a trusted
   card-server client with its own token scope (`prefs`), and returned in the relay's `JoinResult` /
   `ListLms` as `preferredLm`. `pairKey` is the card server's opaque card reference, so the hub never sees card data.
   The relay's JOIN would then carry its `pairKey`, which the launcher gets from `/ui/lms/pair`.
   - The hub would apply the preference at the relay's next JOIN, and while the relay has a seated cab only after it
     leaves. This is the same `applyWhenIdle` rule.
   - For private LMs, the hub would keep a "code verified for this pairKey" flag, so the relay needs no code file.
3. **Private flag in the list for the operator view:** `"private": true` on LMs a token may see but that aren't public.
   The web already drops these LMs.
4. **Seat states in the JSON:** an optional `"held": true` instead of the `" (reconnecting)"` name suffix. The web and
   the launcher both parse the suffix today.

Until those exist, the card server is the store for picks, and the launcher reads them back on sign-in.

## Code

- Server: `Server-Infinite/LmRelay/` has `HubJson`, the hub sources (`CliLmHubSource`, `HttpLmHubSource`,
  `FileLmHubSource`), `LmDirectory`, `SeatRules`, `PickRules`, `LmPreferenceStore`, `PrivateCodeLimiter`,
  `ServerBrowserService` and `NameMask`. The rest is `Handlers/UI/LmBrowser/LmBrowserUiService.cs`,
  `Controllers/UI/LmBrowserUiController.cs` and `Models/Config/LmBrowserConfigurations.cs`.
- WebUI: `Pages/ServerBrowser.razor`, `Pages/LmPicker.razor`, `Pages/Components/Lm/` (`LmCard`, `LmSeatGrid`,
  `LmLegend`), plus the shared DTOs in `Dto/Request/LmBrowserRequests.cs` and `Dto/Response/LmBrowserResponses.cs`.
  Strings are in English and Japanese (`lmb_*`).
- Tests: `Tests/Server.Tests/LmBrowserTests.cs` covers JSON parsing, masking, seat states, seat protection, caching,
  stale lists, the preference store, the code limiter, the service with an in-memory DB, the server browser with a
  fake HTTP handler, and the CLI source with a fake relay script.
