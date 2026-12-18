#!/usr/bin/env bash
set -Eeuo pipefail

# Installs/refreshes the host's operational systemd units. Every deploy runs it,
# so unit changes in the repository reach the host with the next release:
#   ravencia-backup.timer         verified backup twice a day (08:59 and 20:59 UTC)
#   ravencia-restore-drill.timer  monthly isolated restore drill
#   ravencia-healthwatch.timer    5-minute health watch + API self-heal
#   ravencia-maintenance.timer    monthly OS/kernel updates, reboot only when required
#   ravencia-alert@.service       alert sender used by OnFailure= and the watch
#   ravencia-offsite-copy.timer   age-encrypted off-site copy after the evening backup (21:30 UTC), installed
#                                 only once deploy/secrets holds its recipient key and remote
#   ravencia-secrets-escrow.timer age-encrypted secrets escrow for the off-site copy, installed only once
#                                 deploy/secrets/secrets_escrow.enabled exists
#   ravencia-wal-basebackup.timer daily physical base backup into the WAL archive volume (02:30 UTC), with the old
#                                 base backups and the WAL they no longer need removed (deploy/backup/wal-archive.sh)
#   ravencia-wal-ship.timer       the newest base backup and its WAL, age-encrypted, for the Drive copy (08:45, 20:45 UTC)
#   ravencia-wal-delta.timer      the WAL segments archived since the last run, age-encrypted, every 15 minutes, installed
#                                 only once deploy/secrets/wal_delta.enabled exists
#   ravencia-deploy-guard.service holds a host shutdown while a deploy holds its lock
#                                 (with the session-.scope.d ordering drop-in)
# Backup, restore drill, health watch, maintenance and alerts run as root with systemd
# hardening (no sudo), from the root-owned copy in /usr/local/lib/ravencia; only the deploy
# guard runs as ubuntu from the repository.
# Alerts are delivered only after deploy/secrets/alert_webhook_url.txt exists.

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
unit_dir="$script_dir/../systemd"

units=(
  ravencia-alert@.service
  ravencia-backup.service
  ravencia-backup.timer
  ravencia-restore-drill.service
  ravencia-restore-drill.timer
  ravencia-healthwatch.service
  ravencia-healthwatch.timer
  ravencia-maintenance.service
  ravencia-maintenance.timer
  ravencia-deploy-guard.service
  ravencia-wal-basebackup.service
  ravencia-wal-basebackup.timer
  ravencia-wal-ship.service
  ravencia-wal-ship.timer
)
# The WAL archive's base backups and off-site publishing (deploy/backup/wal-archive.sh, docs/RUNBOOK-GERI-ALMA.md 9a).
timers=(ravencia-backup.timer ravencia-restore-drill.timer ravencia-healthwatch.timer ravencia-maintenance.timer
  ravencia-wal-basebackup.timer ravencia-wal-ship.timer)
# The off-site copy (deploy/backup/offsite-copy.sh), only once the owner has configured it: the age public key and
# the rclone destination in deploy/secrets (docs/CI-CD-DEPLOY.md "Sunucu dışı yedek"). Until then its units are not
# installed and nothing changes on the host.
if sudo -n test -s "$script_dir/../secrets/backup_age_recipient.txt" && sudo -n test -s "$script_dir/../secrets/backup_offsite_remote.txt"; then
  units+=(ravencia-offsite-copy.service ravencia-offsite-copy.timer)
  timers+=(ravencia-offsite-copy.timer)
fi
# The secrets escrow (deploy/backup/secrets-escrow.sh), once the owner switched it on with the flag file
# deploy/secrets/secrets_escrow.enabled (docs/RUNBOOK-GERI-ALMA.md section 5).
if sudo -n test -e "$script_dir/../secrets/secrets_escrow.enabled"; then
  units+=(ravencia-secrets-escrow.service ravencia-secrets-escrow.timer)
  timers+=(ravencia-secrets-escrow.timer)
fi
# The 15-minute WAL delta (deploy/backup/wal-archive.sh delta), once the owner switched it on with the flag file
# deploy/secrets/wal_delta.enabled (docs/RUNBOOK-GERI-ALMA.md section 9a); it needs the worker's Drive copier for the
# deltas to leave the host. Without the flag its units are not installed and nothing changes on the host.
if sudo -n test -e "$script_dir/../secrets/wal_delta.enabled"; then
  units+=(ravencia-wal-delta.service ravencia-wal-delta.timer)
  timers+=(ravencia-wal-delta.timer)
fi
# CrowdSec's allowlist refresh, once install-crowdsec.sh has installed CrowdSec.
if command -v cscli >/dev/null 2>&1; then
  units+=(ravencia-crowdsec-allowlist.service ravencia-crowdsec-allowlist.timer)
  timers+=(ravencia-crowdsec-allowlist.timer)
fi

# The root units must not run files the ubuntu account can change between deploys (the
# repository belongs to it), so they run a root-owned copy of deploy/{scripts,backup,compose}
# under /usr/local/lib/ravencia, replaced as a whole on every deploy. deploy/secrets there is a
# symlink to the repository's root-owned secrets directory. Residual: the deploy itself still runs
# as ubuntu with passwordless sudo (security plan A4 needs that chain moved first).
repository_root="$(cd -- "$script_dir/../.." && pwd -P)"
root_copy=/usr/local/lib/ravencia
staging="$(sudo -n mktemp -d /usr/local/lib/.ravencia-new.XXXXXX)"
sudo -n install -d -m 0755 "$staging/deploy"
for part in scripts backup compose; do
  sudo -n cp -R -- "$repository_root/deploy/$part" "$staging/deploy/$part"
done
sudo -n ln -s -- "$repository_root/deploy/secrets" "$staging/deploy/secrets"
sudo -n chown -R -h root:root "$staging"
sudo -n chmod -R go-w,a+rX "$staging"
sudo -n chmod 0755 "$staging"
sudo -n rm -rf -- "$root_copy.old"
if sudo -n test -e "$root_copy"; then sudo -n mv -- "$root_copy" "$root_copy.old"; fi
sudo -n mv -- "$staging" "$root_copy"
sudo -n rm -rf -- "$root_copy.old"
# Before 4 Nov 2026 the maintenance script had its own copy here.
sudo -n rm -f /usr/local/sbin/ravencia-maintenance

for unit in "${units[@]}"; do
  sudo -n install -m 0644 "$unit_dir/$unit" "/etc/systemd/system/$unit"
done
# Operator switches for the maintenance window; kept when it already exists.
if ! sudo -n test -e /etc/default/ravencia-maintenance; then
  printf '%s\n' \
    '# Read by ravencia-maintenance.service (deploy/scripts/monthly-maintenance.sh).' \
    '# hold: Docker Engine/containerd stay on apt hold. allow: upgrade them in the next window.' \
    'RAVENCIA_MAINTENANCE_DOCKER=hold' \
    '# auto: reboot when /var/run/reboot-required exists. never: only report it.' \
    'RAVENCIA_MAINTENANCE_REBOOT=auto' \
    | sudo -n tee /etc/default/ravencia-maintenance >/dev/null
fi
sudo -n install -d -m 0755 /etc/systemd/system/session-.scope.d
sudo -n install -m 0644 "$unit_dir/session-.scope.d/ravencia-deploy-guard.conf" /etc/systemd/system/session-.scope.d/ravencia-deploy-guard.conf
sudo -n systemctl daemon-reload
sudo -n systemctl enable --now "${timers[@]}"
# Starting it runs /bin/true; only its ExecStop (at shutdown) does any work.
sudo -n systemctl enable --now ravencia-deploy-guard.service
sudo -n systemctl list-timers --no-pager "${timers[@]}"
