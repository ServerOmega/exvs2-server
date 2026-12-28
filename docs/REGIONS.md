# Region tags (2026-11-20)

Each server can carry one **region tag** from a fixed list. Its players show the tag as a small chip next to their name
(beside the connection bars and the wired icon) in player lists, social lists, leaderboards and the master list, so
players can tell where someone is playing from. **Players choose their own region** (2026-11-20, see "Player's own
region" below). The server's region, set by its owner, is the fallback for players who haven't picked one and for
older Clients, and it stays the server's own tag in the master list.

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

## Player's own region (2026-11-20)

- The Client has a **Region** page in My card → Player settings: the same 16 codes, plus **Not set** (use the server's
  region) and **None** (show no region at all). Stored per card on the player's own Client; only the signed-in card
  owner can change it.
- Presence (`POST /tag/presence`) carries `region`: a code, `"none"`, or `""`/omitted = not set. The matchmaker
  validates it against the fixed list; an unknown code counts as not set (falls back to the server's region). `"none"`
  never falls back.
- `GET /players` rows: the player's pick, else the server's region; `"region":"none"` when the player picked None
  (readers show no chip and must not fall back to the top-level `region`). The top-level `region` is still the
  server's own tag. Older Clients read `"none"` as an unknown code and fall back to the server's region.
- Optional matching preference `regionFilter: "same"` (Client: Player settings → Connection, "Same region only"):
  pair only with players of the same region. The region tag is the player's own: Auto from the Client's public IP,
  None, or a manual region chosen in the Client. A player whose region is None or unknown counts as any, both ways. A
  team matches as its members' common region (mixed teams count as any). The preference stays on in every matching
  pass: the normal pass, widening steps, the human-first relaxed pass, the quality fallback, and cross-server
  matching. It does not need "Never widen my search". Online tag partners and same-shop in-store cabinets that chose
  each other stay exempt, as before. Player-created rooms still skip connection filters. Server switch:
  `ConnectionFilter.RegionFilter` (default on); the presence reply's `connFilter.regionFilter` says whether it is
  honoured, and `connection.region` / `connection.sameRegion` show what the server uses.

## Live servers

LA: `NA` (America/Los_Angeles). France: `EU` (Europe/Paris). Neither is set until the new build is deployed and the
owner saves it (or it is written to server.json during the deploy, with the owner's OK).

## Auto: region from the Client's public IP

As of 2026-11-21, a player's default region is **Auto**: the matchmaker maps the TCP source address of their presence report to a coarse region (NA, EU, TWN, JP, …) using the country list above. The address itself is never logged, returned on `/players` or the presence reply, or written to disk (the cache key is a hash of the address bytes). All cabs on one PC share one public IP, so they get the same Auto region.

**None** still hides the chip. A manual code still wins. Auto with no lookup result shows no chip — it does **not** fall back to the matchmaking server's region (that stays on the list's top-level `region`, shown in the Client as e.g. "via TWN").

### GeoIP database (DB-IP IP to Country Lite)

Auto uses [DB-IP IP to Country Lite](https://db-ip.com/db/lite.php), licensed under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). Required credit: [IP Geolocation by DB-IP](https://db-ip.com). The matchmaker web UI footer carries that link; see also `NOTICE` and the README.

The monthly CSV is **not committed** (about 4.5 MiB gzipped, ~31 MiB uncompressed; the converted lookup file is also tens of megabytes). Fetch and convert it with:

    python3 tools/update-dbip-geoip.py                  # writes Data/geoip-regions.txt (gitignored)
    python3 tools/update-dbip-geoip.py --deploy DIR     # also copies to DIR/Data/geoip-regions.txt

Run that again each month. The converted file is `start-end,CC` lines (CIDR is also accepted) plus a header with the month and the credit. ISO countries are mapped to badge codes at load (`US`/`CA` → `NA`, `TW` → `TWN`, EU countries → `EU`, `JP` → `JP`, …) by `RegionCodes.FromCountry`. ZZ and private/loopback addresses are skipped. The matchmaker binary-searches the ranges, so a full-world file stays fast. The source IP is never logged, stored, or returned.

`CardServerConfig.PlayerList.GeoIpFile` may point at a file explicitly. When it is empty, the server uses `Data/geoip-regions.txt` next to the binary. If that file is missing, Auto cannot be resolved and those players show no region chip (not the server's EU/TWN/NA tag).

Other country databases (MaxMind GeoLite2, IP2Location LITE) can still be converted to the same `start-end,CC` or `cidr,CC` format if an operator prefers them; they are not what this tree fetches.
