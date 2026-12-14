#!/bin/bash
# One command to cap the OS-level logs on an EXVS2 matchmaker VPS (run as root):
#   bash apply.sh              show what would change and how much space it frees (changes nothing)
#   bash apply.sh --apply      install the three drop-ins, restart journald and rsyslog, trim the journal
#   bash apply.sh --apply --purge-old-syslog   also delete the already rotated /var/log/syslog.N files (the live one is rotated)
# Never touches the matchmaker service or its files. Backups of replaced files go to /root/backups/log-retention-<stamp>/.
set -eu
D=$(cd "$(dirname "$0")" && pwd); APPLY=0; PURGE=0
for a in "$@"; do case $a in --apply) APPLY=1;; --purge-old-syslog) PURGE=1;; esac; done
[ "$(id -u)" = 0 ] || { echo "run as root"; exit 1; }
echo "disk now: $(df -h / | tail -1)"
echo "journal now: $(journalctl --disk-usage)"
echo "syslog files: $(du -ch /var/log/syslog* 2>/dev/null | tail -1)"
if [ $APPLY = 0 ]; then
  echo "would install: journald 90-exvs2-retention.conf (14 days, 1 GB), rsyslog 10-exvs2-no-syslog-copy.conf, logrotate exvs2-syslog (daily, 3, 200M)"
  echo "journal after the 1 GB cap would be about 1G; the syslog copy of exvs2-* lines would stop (it is the biggest file on these VPSes)"
  [ $PURGE = 1 ] && echo "would delete: $(ls /var/log/syslog.[0-9]* 2>/dev/null | tr '\n' ' ')"
  exit 0
fi
BK=/root/backups/log-retention-$(date -u +%Y%m%d-%H%M%S); mkdir -p $BK
cp -a /etc/logrotate.d/rsyslog $BK/ 2>/dev/null || true
mkdir -p /etc/systemd/journald.conf.d
install -m 0644 $D/90-exvs2-retention.conf /etc/systemd/journald.conf.d/90-exvs2-retention.conf
install -m 0644 $D/10-exvs2-no-syslog-copy.conf /etc/rsyslog.d/10-exvs2-no-syslog-copy.conf
# one rule for /var/log/syslog only: take it out of the stock weekly rule so logrotate doesn't see it twice
sed -i 's#^/var/log/syslog$#\#/var/log/syslog (rotated by /etc/logrotate.d/exvs2-syslog)#' /etc/logrotate.d/rsyslog
install -m 0644 $D/exvs2-syslog-rotate /etc/logrotate.d/exvs2-syslog
logrotate -d /etc/logrotate.conf >/dev/null 2>$BK/logrotate-check.txt || { echo "logrotate config check failed, see $BK/logrotate-check.txt"; exit 2; }
rsyslogd -N1 2>&1 | tail -1
systemctl restart systemd-journald; systemctl restart rsyslog
journalctl --vacuum-size=1G --vacuum-time=14d 2>&1 | grep -i freed | tail -3
logrotate -f /etc/logrotate.d/exvs2-syslog
[ $PURGE = 1 ] && rm -f /var/log/syslog.[0-9]* && echo "old rotated syslog files deleted"
echo "disk after: $(df -h / | tail -1)"; echo "journal after: $(journalctl --disk-usage)"; echo "backup: $BK"
