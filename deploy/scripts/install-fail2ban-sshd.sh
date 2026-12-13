#!/usr/bin/env bash
set -Eeuo pipefail

# Installs or verifies the fail2ban sshd jail's journal match on the host (run as ubuntu from the repository; idempotent).
#   bash deploy/scripts/install-fail2ban-sshd.sh           writes /etc/fail2ban/jail.d/sshd.local, tests the configuration
#                                                          (fail2ban-client -t) and reloads fail2ban
#   bash deploy/scripts/install-fail2ban-sshd.sh --check   changes nothing; reports a jail that cannot see the sshd log
# Why: Debian's default journalmatch for the sshd jail listens to _COMM=sshd only. OpenSSH 9.8 and later write their log lines
# from the sshd-session process, so on such a host the jail started and showed "active" but counted no failed login at all
# (found and corrected by hand on 11 Dec 2026). The one line this script manages, under [sshd]:
#   journalmatch = _SYSTEMD_UNIT=ssh.service + _COMM=sshd + _COMM=sshd-session
# Any other line of an existing sshd.local (maxretry, bantime, ignoreip, ...) is kept; a new file also gets enabled = true and
# backend = systemd. A changed file is first copied to sshd.local.bak-<time>; a configuration the test refuses is put back and
# fail2ban is not reloaded.
# --check exits 1 when (a) the jail's effective journalmatch has no _COMM=sshd-session, or (b) the jail's "Total failed" is 0
# although the journal holds failed-login lines of sshd-session since fail2ban started (a jail that matches nothing). Nothing
# in the deploy runs the apply mode; healthwatch.sh runs --check every 5 minutes (a problem line lands in last.txt); docs/CI-CD-DEPLOY.md ("fail2ban") and docs/RUNBOOK-FELAKET.md (new host) name it.

jail_file=/etc/fail2ban/jail.d/sshd.local
journal_match='_SYSTEMD_UNIT=ssh.service + _COMM=sshd + _COMM=sshd-session'
failure_pattern='Failed password|Invalid user|authentication failure|Connection closed by authenticating user'

mode=apply
case "${1:-}" in
  --check) mode=check ;;
  '') ;;
  *) echo "usage: install-fail2ban-sshd.sh [--check]" >&2; exit 2 ;;
esac

# As root (the healthwatch unit: NoNewPrivileges, no sudo) the commands run directly; by hand they escalate with sudo.
if (( EUID == 0 )); then sudo_cmd=(); else sudo_cmd=(sudo -n); fi

check() {
  local problems=0 effective total since failures
  effective="$("${sudo_cmd[@]}" fail2ban-client get sshd journalmatch 2>/dev/null || true)"
  if [[ "$effective" == *"_COMM=sshd-session"* ]]; then
    echo "OK: the sshd jail's journalmatch includes _COMM=sshd-session."
  else
    echo "PROBLEM: the sshd jail's journalmatch has no _COMM=sshd-session (OpenSSH 9.8+ logs from sshd-session); run without --check." >&2
    problems=$((problems + 1))
  fi
  # A missing jail makes fail2ban-client exit non-zero; the PROBLEM line below must still be printed (pipefail + errexit).
  total="$({ "${sudo_cmd[@]}" fail2ban-client status sshd 2>/dev/null || true; } | awk -F: '/Total failed/ { gsub(/[^0-9]/, "", $2); print $2; exit }')"
  if [[ -z "$total" ]]; then
    echo "PROBLEM: 'fail2ban-client status sshd' gives no Total failed (is the sshd jail running?)." >&2
    problems=$((problems + 1))
  else
    since="$("${sudo_cmd[@]}" systemctl show fail2ban --property=ActiveEnterTimestamp --value 2>/dev/null || true)"
    [[ -n "$since" ]] || since="24 hours ago"
    # journalctl --grep exits 1 when nothing matches (a quiet host): that is a count of zero, not a failure.
    failures="$({ "${sudo_cmd[@]}" journalctl --no-pager --quiet --output cat --since "$since" _COMM=sshd-session --grep "$failure_pattern" 2>/dev/null || true; } | wc -l)"
    failures="${failures//[[:space:]]/}"
    if ((total == 0 && failures > 0)); then
      echo "PROBLEM: the journal has $failures failed-login line(s) of sshd-session since fail2ban started ($since) but the jail's Total failed is 0: the jail matches nothing." >&2
      problems=$((problems + 1))
    else
      echo "OK: Total failed is $total, the journal holds $failures matching sshd-session line(s) since fail2ban started."
    fi
  fi
  ((problems == 0))
}

if [[ "$mode" == check ]]; then
  check
  exit
fi

if ! command -v fail2ban-client >/dev/null 2>&1; then
  sudo -n apt-get -o DPkg::Lock::Timeout=600 update -q
  sudo -n env DEBIAN_FRONTEND=noninteractive NEEDRESTART_MODE=l apt-get -o DPkg::Lock::Timeout=600 \
    -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold -y install fail2ban
fi

# The file as it is, then as it should be: the journalmatch line of the [sshd] section replaced (or added); a file without
# an [sshd] section, or none at all, gets the section.
current=""
had_file=false
if sudo -n test -f "$jail_file"; then
  had_file=true
  current="$(sudo -n cat "$jail_file")"
fi
desired="$(printf '%s\n' "$current" | awk -v match_line="journalmatch = $journal_match" '
  { line[NR] = $0 }
  END {
    in_sshd = 0; header = 0; first = 0
    for (i = 1; i <= NR; i++) {
      if (line[i] ~ /^[[:space:]]*\[/) { in_sshd = (line[i] ~ /^[[:space:]]*\[sshd\][[:space:]]*$/); if (in_sshd && !header) header = i }
      else if (in_sshd && !first && line[i] ~ /^[[:space:]]*journalmatch[[:space:]]*=/) first = i
    }
    in_sshd = 0
    for (i = 1; i <= NR; i++) {
      if (line[i] ~ /^[[:space:]]*\[/) {
        in_sshd = (line[i] ~ /^[[:space:]]*\[sshd\][[:space:]]*$/)
        print line[i]
        if (i == header && !first) print match_line
        continue
      }
      if (in_sshd && line[i] ~ /^[[:space:]]*journalmatch[[:space:]]*=/) { if (i == first) print match_line; continue }
      print line[i]
    }
    if (!header) { print "[sshd]"; print "enabled = true"; print "backend = systemd"; print match_line }
  }
')"
# A file that was only blank lines would start with them; they carry nothing.
desired="$(printf '%s\n' "$desired" | sed '/./,$!d')"

changed=false
if [[ "$(printf '%s\n' "$current" | sed '/./,$!d')" == "$desired" ]]; then
  echo "$jail_file already has the sshd-session journalmatch."
else
  changed=true
  backup=""
  if [[ "$had_file" == true ]]; then
    backup="$jail_file.bak-$(date -u +%Y%m%dT%H%M%SZ)"
    sudo -n cp -p "$jail_file" "$backup"
  fi
  sudo -n install -d -m 0755 "$(dirname "$jail_file")"
  printf '%s\n' "$desired" | sudo -n tee "$jail_file" >/dev/null
  if ! sudo -n fail2ban-client -t; then
    echo "fail2ban refused the configuration; the previous $jail_file is put back and fail2ban is not reloaded." >&2
    if [[ -n "$backup" ]]; then sudo -n cp -p "$backup" "$jail_file"; else sudo -n rm -f "$jail_file"; fi
    exit 1
  fi
  echo "Wrote $jail_file (journalmatch: $journal_match)."
fi

sudo -n systemctl enable --now fail2ban
if [[ "$changed" == true ]]; then
  sudo -n fail2ban-client reload
else
  sudo -n fail2ban-client -t
fi
sudo -n fail2ban-client status sshd >/dev/null
echo "fail2ban's sshd jail is running. After the first failed logins, verify the jail sees them: bash deploy/scripts/install-fail2ban-sshd.sh --check"
