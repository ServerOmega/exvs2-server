#!/usr/bin/env python3
# One-off operator tool (first used 2026-11-24): move a home's withheld (match, player) entries in leaderboard_confirmed.json to
# published, once, for matches re-decided with the partner verdict (78c1558). The plan names each match id, gid, outcome,
# partner and the claim's resultHash (which links it to the card server's saved result). Stop exvs2-mm first.
# Refuses to run twice (marker file). Usage: confirm-ledger-redecide.py <ledger.json> <plan.json> <marker>
import json, os, sys, time
ledger, planf, marker = sys.argv[1:4]
if os.path.exists(marker): sys.exit("already applied: " + marker)
st = json.load(open(ledger, encoding="utf-8-sig")); plan = json.load(open(planf))
acct = {(a["s"], a["k"], a["b"]): a for a in st["accounts"]}
done = []
for room, m in plan.items():
    for gid, info in m["players"].items():
        key = m["matchId"] + "|" + gid
        ps = [p for p in st["pending"] if p["room"] == int(room) and p["gid"] == gid and p.get("done")]
        if not ps: continue                      # not this home's player
        if key not in st["decided"]: sys.exit("not decided yet: " + key)
        if len(ps) != 1: sys.exit("ambiguous pending: " + key)
        p = ps[0]
        if p["out"] != info["outcome"]: sys.exit("outcome differs: " + key)
        a = acct.get((p["s"], p["k"], p["b"]))
        if a is None: sys.exit("no account: " + key)
        if p["out"] == "win":
            if a["ww"] < 1: sys.exit("no withheld win to move: " + key)
            a["ww"] -= 1; a["cw"] += 1
        elif p["out"] == "loss":
            if a["wl"] < 1: sys.exit("no withheld loss to move: " + key)
            a["wl"] -= 1; a["cl"] += 1
        st["publishedCount"] += 1; st["withheldCount"] -= 1
        r = "mismatch:team-disagrees"
        st["withheldReasons"][r] = st["withheldReasons"].get(r, 0) - 1
        if st["withheldReasons"][r] <= 0: del st["withheldReasons"][r]
        done.append({"key": key, "room": int(room), "out": p["out"], "partner": info["partner"], "claimHash": info["claimHash"]})
if st["withheldCount"] < 0: sys.exit("withheld count would go negative")
tmp = ledger + ".tmp"
with open(tmp, "w", encoding="utf-8") as f: json.dump(st, f, separators=(",", ":"))
os.replace(tmp, ledger)
with open(marker, "w") as f: json.dump({"at": int(time.time()), "rule": "partner-verdict 78c1558", "moved": done}, f, indent=1)
print("moved", len(done), "entries; published", st["publishedCount"], "withheld", st["withheldCount"])
for a in st["accounts"]: print("  account", a["s"], a["b"], {k: a[k] for k in ("cw", "cl", "ww", "wl")})
