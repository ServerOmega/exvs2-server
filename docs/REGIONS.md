# Region tags (2026-11-20)

Each server can carry one **region tag** from a fixed list. Its players show the tag as a small chip next to their name
(beside the connection bars and the wired icon) in player lists, social lists, leaderboards and the master list, so
players can tell where someone is playing from. The tag is the **server's** region, set by its owner. It says nothing
about a player's own location, and players don't pick one.

## The list

The code is what is stored, sent and shown. Unknown codes are dropped (shown as no tag).

| Code | Region | Covers |
|---|---|---|
| NA | North America | USA, Canada |
| CAM | Central America | Mexico, Central America, Caribbean |
| SA | South America | Brazil, Argentina, Chile, Peru, Colombia and the rest of South America |
| EU | Europe | EU/EEA, UK, Switzerland, Balkans, Ukraine, Turkey |
| RU | Russia / CIS | Russia, Belarus, Kazakhstan and the other CIS countries |
| ME | Middle East | Gulf states, Israel, Jordan, Iraq, Iran |
| AF | Africa | All of Africa |
| IN | South Asia | India, Pakistan, Bangladesh, Sri Lanka, Nepal |
| CN | Mainland China | Mainland China |
| HK | Hong Kong / Macau | Hong Kong, Macau |
| TWN | Taiwan | Taiwan |
| KR | Korea | South Korea |
| JP | Japan | Japan |
| SEA | Southeast Asia | Singapore, Malaysia, Thailand, Vietnam, Philippines, Indonesia and neighbours |
| AUS | Australia | Australia |
| OCE | Oceania | New Zealand and the Pacific islands |

The single source is `MasterServer/Protocol/RegionCodes.cs`. Server-Infinite compiles it in through a link. The
Client (exvs2-card-server) has a copy in `Web/RegionCodes.cs` and `wwwroot/app.js`. Add new codes only at the end,
and never rename one.

## Setting it (Server-Infinite)

- `server.json`: `"RegionCode": "NA"` at the top level, next to `ServerName`. Empty means no tag.
- Setup wizard, **Server name** step, and **Settings → Server name**: a region dropdown. Saving applies it at once,
  with no restart.
- **Suggestion:** the dropdown is pre-filled in setup, and a "Suggested: …" line shows in Settings. The owner confirms
  it by saving. Nothing is saved on its own, and an existing server with no tag keeps none until its owner picks one.
  The guess is made in this order, all offline:
  1. the custom-room time zone (`CustomRooms.TimeZone`, e.g. `America/Los_Angeles` gives NA, `Europe/Paris` gives EU);
  2. this PC's time zone (Windows ids are converted). `UTC` and `Etc/*` give no guess.
- **"Look up from this server's address"** (an optional button): only when the owner clicks it, the server makes one
  HTTPS GET to `RegionLookupUrl` (default `https://ipinfo.io/country`). The service sees only this server's own public
  address. The reply's two-letter country is mapped to a code and pre-selected, and the owner still saves it. If the
  lookup fails, an error shows and the time-zone guess stays. **Player addresses are never sent anywhere.**

## Where it goes

- `GET /players` (the presence list): a top-level `region` and the same `region` on every row. Both are left out when
  the tag is unset, so older readers see the old shape.
- Master heartbeat: `regionCode` (cleaned by the master). Master list rows carry `regionCode`, and
  `GET /api/v1/servers?regionCode=EU` filters on it. The old free-form `region` label is unchanged.
- Client: chips on names (see the Client's `docs` and `app.js` `exvs2RegionChip`), plus a region column in the master
  list.

## Live servers

LA: `NA` (America/Los_Angeles). France: `EU` (Europe/Paris). Neither is set until the new build is deployed and the
owner saves it (or it is written to server.json during the deploy, with the owner's OK).
