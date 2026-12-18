#!/usr/bin/env bash
# exvs2-lobbies: build Server-Infinite for linux-x64 from a COMMITTED git ref and install/update it on a VPS
# as the systemd service exvs2-mm (universal matchmaker: OnlineMatching + built-in STUN).
#
#   tools/vps/deploy.sh [--host IP] [--key FILE] [--ref GITREF] [--bootstrap] [--force-config] [--no-build DIR]
#                       [--tag-secret-file FILE]
#
#   --host          VPS public IPv4 (required; not stored in this repo). Also written into server.json as MatchUrl/StunHost.
#   --key           SSH private key (default ~/.ssh/exvs2_vps); logs in as root.
#   --ref           git ref to build (default HEAD). Built in a throwaway worktree, so uncommitted edits never ship.
#   --bootstrap     first-time host setup: apt upgrade, unattended-upgrades, user exvs2mm, ufw, key-only SSH.
#   --force-config  overwrite /opt/exvs2-mm/Configurations/{server,log,kestrel}.json (default: only if missing).
#   --no-build DIR  skip the build and upload an existing publish folder.
#   --tag-secret-file FILE  set OnlineTag.TagSecret (the /tag shared secret, also in every card server's server.json)
#                   from FILE (first line). Sent over ssh stdin, never on a command line, never printed.
#
# Never uploaded or deleted: ServerInfinite.db* (card data/secrets), custom_rooms.json, lm_pair_secret.txt, leaderboard_confirmed.json, mms_nodeids.json, tag_invites.json (partner
# codes), friends.json (friendships / blocks), friends_outbox.json, leaderboard*.json / leaderboard_salt.txt (global
# leaderboards, 2026-11-16), tag_server_id.txt, master_server*.key (master list keys), friends_federated.json
# (peer-to-peer friends state), moderation.json (bans), Certificates/, appsettings*.json and backups/ (release packages from
# make-server-release.ps1 don't carry appsettings, so --no-build with a release package must keep the server's own), Data/ (federation identity key +
# peer cache, 2026-11-20: the server id is the key's hash, so losing it breaks peering; Data/federation/matchlog/, 2026-11-23), Logs/ - they live only on the VPS. tag_invites.json, friends.json and
# leaderboard.json are also copied to <name>.bak-<timestamp> before every upload.
# Security (2026-11-15): server.json gets Security.AccessMode=PublicMatchmaker if it has no AccessMode (internet may
# reach only /match, /mms, /tag; the WebUI and card APIs answer loopback only) and is chmod 0640 root:exvs2mm.
set -euo pipefail

HOST=""; KEY="$HOME/.ssh/exvs2_vps"; REF=HEAD; BOOTSTRAP=0; FORCE_CONFIG=0; PUBDIR=""; SECRET_FILE=""
while [ $# -gt 0 ]; do
  case "$1" in
    --host) HOST=$2; shift 2;;  --key) KEY=$2; shift 2;;  --ref) REF=$2; shift 2;;
    --bootstrap) BOOTSTRAP=1; shift;;  --force-config) FORCE_CONFIG=1; shift;;
    --no-build) PUBDIR=$2; shift 2;;
    --tag-secret-file) SECRET_FILE=$2; shift 2;;
    -h|--help) sed -n 2,24p "$0"; exit 0;;
    *) echo "unknown arg $1" >&2; exit 2;;
  esac
done
if [ -z "$HOST" ]; then
  echo "error: --host <VPS_IP> is required (the public IPv4 is not stored in this repo)" >&2
  exit 2
fi

HERE=$(cd "$(dirname "$0")" && pwd); REPO=$(git -C "$HERE" rev-parse --show-toplevel)
SSH=(ssh -i "$KEY" -o StrictHostKeyChecking=accept-new -o BatchMode=yes "root@$HOST")
export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1

if [ -z "$PUBDIR" ]; then
  SHA=$(git -C "$REPO" rev-parse --short "$REF")
  WT=$(mktemp -d /tmp/exvs2-mm-build-XXXX); PUBDIR="$WT/publish"
  trap 'git -C "$REPO" worktree remove --force "$WT/src" >/dev/null 2>&1 || true; rm -rf "$WT"' EXIT
  git -C "$REPO" worktree add --detach "$WT/src" "$SHA" >/dev/null
  # the card server source (CardEngine=CleanRoom, docs/CARD-ENGINE.md) is the pinned submodule external/exvs2-client
  git -C "$WT/src" submodule update --init external/exvs2-client >/dev/null
  echo "== building $SHA ($(git -C "$REPO" log -1 --format=%s "$SHA"))"
  # Not single-file: a global PublishSingleFile also hits the Blazor WebUI client project and fails (NETSDK1098).
  dotnet publish "$WT/src/Server-Infinite/Server-Infinite.csproj" -c Release -r linux-x64 \
    -p:LinuxHost=true -p:SelfContained=true -o "$PUBDIR" -nologo -v:q
  echo "$SHA" > "$PUBDIR/BUILD_COMMIT"
fi
if [ -n "$SECRET_FILE" ] && [ ! -s "$SECRET_FILE" ]; then echo "error: --tag-secret-file $SECRET_FILE is missing or empty" >&2; exit 2; fi
rm -f "$PUBDIR"/friends_federated.json* "$PUBDIR"/moderation.json* "$PUBDIR"/custom_rooms.json* "$PUBDIR"/lm_pair_secret.txt* "$PUBDIR"/ServerInfinite.db* "$PUBDIR"/mms_nodeids.json "$PUBDIR"/tag_invites.json* "$PUBDIR"/tag_keys.json* "$PUBDIR"/tag_server_id.txt \
  "$PUBDIR"/friends.json* "$PUBDIR"/friends_outbox.json* "$PUBDIR"/leaderboard*.json* "$PUBDIR"/leaderboard_salt.txt

if [ "$BOOTSTRAP" = 1 ]; then
  echo "== bootstrap $HOST"
  "${SSH[@]}" bash -s <<'REMOTE'
set -euo pipefail
export DEBIAN_FRONTEND=noninteractive NEEDRESTART_MODE=a
apt-get update -q
apt-get -y -q -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold upgrade
apt-get -y -q install unattended-upgrades ufw libicu-dev- >/dev/null
printf 'APT::Periodic::Update-Package-Lists "1";\nAPT::Periodic::Unattended-Upgrade "1";\n' > /etc/apt/apt.conf.d/20auto-upgrades
systemctl enable --now unattended-upgrades
id exvs2mm >/dev/null 2>&1 || useradd --system --home-dir /opt/exvs2-mm --no-create-home --shell /usr/sbin/nologin exvs2mm
install -d -o exvs2mm -g exvs2mm -m 0755 /opt/exvs2-mm
ufw allow OpenSSH; ufw allow 28090/tcp; ufw allow 3478/udp; ufw allow 3479/udp; ufw --force enable
# key-only SSH (first match wins in sshd_config.d, so 00- beats cloud-init's 50-)
cat > /etc/ssh/sshd_config.d/00-exvs2-keyonly.conf <<'C'
PasswordAuthentication no
KbdInteractiveAuthentication no
PermitRootLogin prohibit-password
C
sed -i 's/^PasswordAuthentication yes/PasswordAuthentication no/' /etc/ssh/sshd_config.d/50-cloud-init.conf 2>/dev/null || true
sshd -t && systemctl reload ssh
REMOTE
fi

echo "== upload to $HOST:/opt/exvs2-mm"
"${SSH[@]}" 'systemctl stop exvs2-mm 2>/dev/null || true
  cd /opt/exvs2-mm && ts=$(date -u +%Y%m%d-%H%M%S)
  [ -f tag_invites.json ] && cp -p tag_invites.json "tag_invites.json.bak-$ts" && echo "   backed up tag_invites.json -> tag_invites.json.bak-$ts"
  [ -f tag_keys.json ] && cp -p tag_keys.json "tag_keys.json.bak-$ts" && chmod 600 "tag_keys.json.bak-$ts" && echo "   backed up tag_keys.json -> tag_keys.json.bak-$ts"
  [ -f friends.json ] && cp -p friends.json "friends.json.bak-$ts" && echo "   backed up friends.json -> friends.json.bak-$ts"
  [ -f leaderboard.json ] && cp -p leaderboard.json "leaderboard.json.bak-$ts" && echo "   backed up leaderboard.json -> leaderboard.json.bak-$ts"
  find . -mindepth 1 -maxdepth 1 ! -name "ServerInfinite.db*" ! -name mms_nodeids.json ! -name "tag_invites.json*" ! -name "tag_keys.json*" \
    ! -name "friends.json*" ! -name "friends_outbox.json*" ! -name "leaderboard*.json*" ! -name leaderboard_salt.txt \
    ! -name tag_server_id.txt ! -name "master_server*.key" ! -name "custom_rooms.json*" ! -name "lm_pair_secret.txt*" \
    ! -name "redecide-*.json" ! -name "friends_federated.json*" ! -name "moderation.json*" ! -name Certificates     ! -name "appsettings*.json" ! -name backups ! -name Data ! -name Logs ! -name Configurations -exec rm -rf {} +'
tar -C "$PUBDIR" --exclude=./Configurations --exclude='./ServerInfinite.db*' --exclude=./mms_nodeids.json --exclude=./Logs \
  --exclude='./tag_invites.json*' --exclude='./tag_keys.json*' --exclude='./friends.json*' --exclude='./friends_outbox.json*' --exclude=./tag_server_id.txt \
  --exclude='./leaderboard*.json*' --exclude=./leaderboard_salt.txt --exclude='./master_server*.key' --exclude=./Data \
  --exclude='./custom_rooms.json*' --exclude='./lm_pair_secret.txt*' --exclude='./friends_federated.json*' --exclude='./moderation.json*' \
  -czf - . | "${SSH[@]}" 'tar -C /opt/exvs2-mm --no-same-owner -xzf -'
"${SSH[@]}" "install -d -o root -g root -m 0755 /opt/exvs2-mm/Configurations"
for f in kestrel server log; do
  case $f in kestrel) src="$PUBDIR/Configurations/kestrel.json";; *) src="$HERE/$f.vps.json";; esac
  tmp=$(mktemp); sed "s/__PUBLIC_IP__/$HOST/g" "$src" > "$tmp"
  [ $f = kestrel ] && sed -i 's#"Url": *"http://[^"]*"#"Url": "http://0.0.0.0:28090"#' "$tmp"
  if [ "$FORCE_CONFIG" = 1 ] || ! "${SSH[@]}" "test -f /opt/exvs2-mm/Configurations/$f.json"; then
    scp -q -i "$KEY" -o BatchMode=yes "$tmp" "root@$HOST:/opt/exvs2-mm/Configurations/$f.json"; echo "   wrote $f.json"
  else echo "   kept existing $f.json (use --force-config to replace)"; fi
  rm -f "$tmp"
done
# security defaults for an existing server.json (kept configs predate them) + optional shared /tag secret via stdin
scp -q -i "$KEY" -o BatchMode=yes "$HERE/apply-security-config.py" "root@$HOST:/root/exvs2-apply-security-config.py"
{ if [ -n "$SECRET_FILE" ]; then head -n1 "$SECRET_FILE" | tr -d '\r\n'; fi; } | \
  "${SSH[@]}" python3 /root/exvs2-apply-security-config.py /opt/exvs2-mm/Configurations/server.json
scp -q -i "$KEY" -o BatchMode=yes "$HERE/exvs2-mm.service" "root@$HOST:/etc/systemd/system/exvs2-mm.service"
# [2026-12-13 auto-update] install (never enable) the opt-in updater units; an operator turns it on with
# CardServerConfig.AutoUpdate.Enabled=true + systemctl enable --now exvs2-mm-update.timer (docs/AUTO-UPDATE.md)
scp -q -i "$KEY" -o BatchMode=yes "$HERE/exvs2-mm-update.service" "$HERE/exvs2-mm-update.timer" "root@$HOST:/etc/systemd/system/"
"${SSH[@]}" bash -s <<'REMOTE'
set -e
cd /opt/exvs2-mm
chown -R root:root . ; chown exvs2mm:exvs2mm . ; chmod 0755 Server-Infinite
# [2026-11-24] every runtime file the service writes must stay its own: a root-owned 0600 ledger is unreadable to the
# service, which then starts an empty one (leaderboard_confirmed.json was lost that way on the 78c1558 deploy)
for f in ServerInfinite.db ServerInfinite.db-shm ServerInfinite.db-wal mms_nodeids.json tag_invites.json tag_keys.json friends.json friends_outbox.json \
         leaderboard.json leaderboard_salt.txt leaderboard_hidden.json leaderboard_confirmed.json custom_rooms.json lm_pair_secret.txt \
         tag_server_id.txt master_server.key friends_federated.json moderation.json Data Logs; do [ -e "$f" ] && chown -R exvs2mm:exvs2mm "$f"; done
chmod 0644 Configurations/kestrel.json Configurations/log.json
chown root:exvs2mm Configurations/server.json; chmod 0640 Configurations/server.json   # holds the /tag shared secret
systemctl daemon-reload; systemctl enable --now exvs2-mm; systemctl restart exvs2-mm
sleep 8
systemctl --no-pager --lines=0 status exvs2-mm | head -5
ss -tulpn | grep -E ':(28090|3478|3479)\b' || true
journalctl -u exvs2-mm --no-pager -n 200 | grep -E 'Matchmaker policy|STUN built-in|Now listening|NET-WARN|rror' | tail -8
REMOTE
echo "== http check (from here: / and /ui must be 403, /tag without the secret 401)"
for p in / /ui/card/getAll /tag/invites/for/1; do
  printf '   %-22s ' "$p"; curl -s -o /dev/null -w 'HTTP %{http_code}\n' --max-time 5 "http://$HOST:28090$p" || echo "no answer"
done
