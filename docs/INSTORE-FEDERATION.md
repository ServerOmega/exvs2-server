# In-store match across federated matchmakers (2026-11-25)

**Problem.** One shop (one local LM, one public IP) whose Clients point their cabinets at different matchmakers.
In-store search (worlds 15 in-store solo / 16 in-store team) goes to each cab's own matchmaker, and a matchmaker
only pools in-store searches of the same shop (`InStoreScope = "Site"`: STUN public IP or a configured shop key).
Federation never shared in-store searches, so a shop split over LA / LA / Taipei / Paris never met
(2026-11-25 22:21 PT); all on one server it matched at once (22:56 PT).

**Design.** Opt-in `Federation.SharedInStore` (default `false`), on top of `Federation.Enabled` + `SharedQueues`.

- An in-store search whose shop is known by its **public IP** or a **configured shop key** (`ip:` / `shop:` site) gets a
  *shop tag*: `sha256("exvs2-shop-v1|" + site)`, first 32 hex. The tag (not the IP) is what peers see, and the
  in-store bucket key carries `|fs:<tag>` instead of the site. LAN / overlay realms, HTTP-source and unknown sites
  are one server's view only and are never shared.
- The search is exported **at once** (no `CrossServerAfterSeconds` wait) and only to peers whose signed descriptor has
  the `fed-instore-v1` capability (peers with the option off, and older builds, never get in-store searches; older
  builds also refuse them).
- A peer takes an in-store ticket only with a valid shop tag, only with `SharedInStore` on and `InStoreScope = "Site"`.
  Same shop = same tag = same bucket; different shops never meet; solo (15) and team (16) worlds never mix.
- The room is made by the normal cross-server offer / commit: the **lowest server id** among the servers that have
  a cab of that shop hosts (the same rule as every cross room; the other side hosts if the lower one can't hear it).
  Full 4-human rooms only (no CPU seats on another server's ids). The cross-server connection filter is skipped for
  two cabs of one shop (they share one LAN; the server hop says nothing about their link).
- While the shop's cabs on this server plus the shop's searches on peers make at least 4 humans, the local pass
  makes no short-handed / CPU room for them (`INSTORE-FED hold`); with fewer than 4 in the whole shop the local rules
  are unchanged.
- `SamePublicIpUseLan` applies to cross rooms too: every cab gets the other shop cabs' LAN address.
- Results: unchanged. Each card's result goes to its own card server; the signed match record names each card under
  its own home server; in-store worlds count on no leaderboard. CrossWorldTeamRooms is untouched.

**Needs `Federation.NodeIdRanges = true`** on every server that shares in-store searches. With it off every server hands
out 1000, 1002, ... and two cabs of one shop on two servers often get the same node id; they can never share a room
(`INSTORE-FED ... node id(s) [...] issued by both ...; turn on Federation.NodeIdRanges` warning).

**Status.** `/fed/v1/status` -> `inStore { enabled, ticketsIn, matches, peers }`. Logs: `INSTORE-FED room=...` (host),
`INSTORE-FED hold ...`, `INSTORE-FED shop=... node id(s) ...` (warning). No shop IP or name in these lines.

**Tests.** `Tests/Matchmaking.Tests/InStoreFederationTests.cs`; multi-process simulation `tools/instore-fed-sim`
(three matchmakers on 127.0.0.1, `dotnet run -c Release -- --server-bin <published build> --run <fresh dir>`).
