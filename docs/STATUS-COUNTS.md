# /status and /players counts (2026-11-20)

`GET /status` (and the totals on `GET /players`) now follow the real state instead of only time windows:

- **region**: `/status` carries this server's `RegionCode` (same as `/players` and the master list); left out when unset.
- **Cancelled / timed-out / stale searches** stop counting at once (they used to count as "online" for
  `Status.OnlineWindowSeconds`, 10 min).
- **Card out**: with `Status.UsePresence` (default on), a cab whose card server reported the card and then stopped
  (presence TTL, `PlayerList.PresenceTtlSeconds`, 90 s) stops counting as online or in a match.
- **Match over**: Clients from 2026-11-20 send `matchesDone` with presence (online results saved for the card); when it
  goes up, the cab leaves "in match" at once and stays "online" (results / continue screen).
- Cabs on older card servers, or without presence, keep the windows (`OnlineWindowSeconds` / `InMatchWindowSeconds`).

Test: `tools/connfilter-livesim --scenario status` (SIM- fakes; deltas against a baseline, so it is safe on a live server).
