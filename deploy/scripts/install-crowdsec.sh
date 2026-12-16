#!/usr/bin/env bash
set -Eeuo pipefail

# Installs or refreshes CrowdSec (security plan B1-B8) on the host. Run as ubuntu from the
# repository; idempotent. First installation starts in SIMULATION mode (B6): alerts are
# recorded, nothing is banned, and the community blocklist is not pulled.
#   - packages from CrowdSec's own apt repository (Ubuntu's archive carries 1.4.x); the
#     repository has no suite for this Ubuntu release, the noble build is used (static Go);
#   - acquisition from journald: sshd and the Caddy JSON access log;
#   - collections: linux, sshd, caddy, http-cve, base-http-scenarios, whitelists;
#   - firewall bouncer: nftables, IPv4 + IPv6, input and forward hooks;
#   - parser whitelist ravencia/panel-whitelist (s02-enrich): the panel's own request shapes, never an IP;
#   - parser whitelist ravencia/marketplace-pictures-whitelist (s02-enrich): the marketplaces' fetches of the product
#     pictures the panel sent them (--enforce stops when it is not installed as in the repository);
#   - postoverflow whitelist ravencia/github-actions-ssh (GitHub Actions ranges, SSH scenarios only) and allowlist
#     ravencia-private, refreshed daily by ravencia-crowdsec-allowlist.timer.
# Ending the simulation is the owner's manual step (docs/CI-CD-DEPLOY.md, "CrowdSec"), after reviewing the alerts:
#   bash deploy/scripts/install-crowdsec.sh --enforce-ssh
#     first step (audits SEC-004/OPS-011): the SSH scenarios (crowdsecurity/ssh-*, as installed) ban, every other
#     scenario stays in simulation and the community blocklist stays off. GitHub's runner ranges stay exempt from the SSH
#     scenarios (ravencia-crowdsec-allowlist), the private ranges from everything;
#   bash deploy/scripts/install-crowdsec.sh --enforce
#     everything bans (global simulation off) and CrowdSec pulls the community blocklist (the repository's
#     config.yaml.local, which keeps it off, is no longer installed);
#   bash deploy/scripts/install-crowdsec.sh --simulate
#     the way back: global simulation on, no exceptions, community blocklist off, both markers removed.
# A marker file per mode keeps a later run without an option in that mode; a run without an option and without a
# marker changes neither the simulation nor the blocklist setting. Nothing in the deploy runs this script.

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
config_dir="$script_dir/../crowdsec"
unit_dir="$script_dir/../systemd"
keyring=/etc/apt/keyrings/crowdsec.gpg
suite="${RAVENCIA_CROWDSEC_SUITE:-noble}"
first_install=false
mode=keep
case "${1:-}" in
  --enforce) mode=enforce ;;
  --enforce-ssh) mode=enforce-ssh ;;
  --simulate) mode=simulate ;;
  '') ;;
  *) echo "usage: install-crowdsec.sh [--enforce-ssh | --enforce | --simulate]" >&2; exit 2 ;;
esac
enforced_marker=/etc/crowdsec/ravencia-enforced
ssh_enforced_marker=/etc/crowdsec/ravencia-enforced-ssh
pictures_whitelist=ravencia-marketplace-pictures-whitelist.yaml
if [[ "$mode" == keep ]]; then
  if sudo -n test -e "$enforced_marker"; then mode=keep-enforced
  elif sudo -n test -e "$ssh_enforced_marker"; then mode=enforce-ssh
  fi
fi

if [[ ! -s "$keyring" ]]; then
  key_tmp="$(mktemp)"
  curl --silent --show-error --fail --location https://packagecloud.io/crowdsec/crowdsec/gpgkey -o "$key_tmp"
  sudo -n install -d -m 0755 /etc/apt/keyrings
  sudo -n gpg --batch --yes --dearmor -o "$keyring" "$key_tmp"
  rm -f -- "$key_tmp"
  sudo -n chmod 0644 "$keyring"
fi
printf 'deb [signed-by=%s] https://packagecloud.io/crowdsec/crowdsec/ubuntu/ %s main\n' "$keyring" "$suite" \
  | sudo -n tee /etc/apt/sources.list.d/crowdsec.list >/dev/null

if [[ "$(dpkg-query -W -f '${Status}' crowdsec 2>/dev/null || true)" != *'install ok installed'* ]]; then
  first_install=true
fi
sudo -n apt-get -o DPkg::Lock::Timeout=600 update -q
# The package starts the engine at once, so the simulation switch and the blocklist setting
# are in place before it: nothing can be enforced between installation and configuration.
sudo -n install -d -m 0755 /etc/crowdsec
if [[ "$mode" == simulate ]]; then
  sudo -n rm -f "$enforced_marker" "$ssh_enforced_marker"
fi
if [[ "$mode" == enforce || "$mode" == keep-enforced ]]; then
  # Enforcing: the package defaults pull the community blocklist and the subscribed blocklists.
  sudo -n rm -f /etc/crowdsec/config.yaml.local
else
  sudo -n install -m 0644 "$config_dir/config.yaml.local" /etc/crowdsec/config.yaml.local
fi
if [[ "$first_install" == true ]] && ! sudo -n test -e /etc/crowdsec/simulation.yaml; then
  printf 'simulation: true\nexclusions: []\n' | sudo -n tee /etc/crowdsec/simulation.yaml >/dev/null
fi
sudo -n env DEBIAN_FRONTEND=noninteractive NEEDRESTART_MODE=l apt-get -o DPkg::Lock::Timeout=600 \
  -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold -y install crowdsec crowdsec-firewall-bouncer-nftables jq

sudo -n install -d -m 0755 /etc/crowdsec/acquis.d
sudo -n install -m 0644 "$config_dir/acquis-ravencia.yaml" /etc/crowdsec/acquis.d/ravencia.yaml
# The package's auto-setup reads /var/log/auth.log and /var/log/syslog (rsyslog copies of the
# same journal): sshd would be counted twice. Journald is the only source.
sudo -n rm -f /etc/crowdsec/acquis.d/setup.sshd.yaml /etc/crowdsec/acquis.d/setup.linux.yaml
sudo -n install -m 0600 "$config_dir/crowdsec-firewall-bouncer.yaml.local" /etc/crowdsec/bouncers/crowdsec-firewall-bouncer.yaml.local
# The panel's own requests (API reads, SignalR, built assets, icons, SPA pages) never feed the HTTP scenarios; by
# request shape, not by IP. Simulation and --enforce runs alike; the reloads below pick it up.
sudo -n install -d -m 0755 /etc/crowdsec/parsers/s02-enrich
sudo -n install -m 0644 "$config_dir/ravencia-panel-whitelist.yaml" /etc/crowdsec/parsers/s02-enrich/ravencia-panel-whitelist.yaml
# The product pictures marketplaces fetch (GET/HEAD answered 2xx/304 on /api/v1/public/product-media/{id}/content[.jpg|.png],
# logged since 13 Dec 2026): their cookieless bursts are not crawling. --enforce checks it is in place below.
sudo -n install -m 0644 "$config_dir/$pictures_whitelist" "/etc/crowdsec/parsers/s02-enrich/$pictures_whitelist"
# GitHub Actions ranges are exempt from the SSH scenarios only (scan report A-11): ravencia-crowdsec-allowlist writes its
# postoverflow whitelist here (the unit may write nothing else under /etc) and drops the every-scenario allowlist, but
# only while the marker below exists. Running this script is the owner's switch; no deploy writes the marker. Back to
# the old allowlist: sudo rm /etc/ravencia/crowdsec-ssh-only-allowlist (docs/CI-CD-DEPLOY.md, "CrowdSec").
sudo -n install -d -m 0755 /etc/crowdsec/postoverflows/s01-whitelist
sudo -n install -d -m 0755 /etc/ravencia
sudo -n touch /etc/ravencia/crowdsec-ssh-only-allowlist

sudo -n cscli hub update >/dev/null
sudo -n cscli collections install crowdsecurity/linux crowdsecurity/sshd crowdsecurity/caddy \
  crowdsecurity/http-cve crowdsecurity/base-http-scenarios >/dev/null
sudo -n cscli parsers install crowdsecurity/whitelists >/dev/null
sudo -n systemctl reload-or-restart crowdsec
# The bouncer's postinst registers its API key only when the engine already answers; in the
# same apt run it may not (the file then holds "<API_KEY>"). The key is never printed.
if ! sudo -n cscli bouncers list -o json | jq -e 'length > 0' >/dev/null; then
  bouncer_key="$(sudo -n cscli bouncers add "crowdsec-firewall-bouncer-$(date +%s)" -o raw)"
  [[ "$bouncer_key" =~ ^[A-Za-z0-9+/=_-]+$ ]] || { echo "Unexpected bouncer key format." >&2; exit 1; }
  sudo -n sed -i -E "s|^api_key:.*$|api_key: ${bouncer_key}|" /etc/crowdsec/bouncers/crowdsec-firewall-bouncer.yaml
  unset bouncer_key
  echo "Firewall bouncer registered."
fi
# /etc/crowdsec/simulation.yaml: "simulation" is the global switch, "exclusions" the scenarios that do the opposite.
write_simulation() {
  local global="$1" scenario
  shift
  {
    printf 'simulation: %s\n' "$global"
    if (($#)); then
      printf 'exclusions:\n'
      for scenario in "$@"; do printf '  - %s\n' "$scenario"; done
    else
      printf 'exclusions: []\n'
    fi
  } | sudo -n tee /etc/crowdsec/simulation.yaml >/dev/null
}
case "$mode" in
  enforce)
    # The HTTP scenarios ban from here on: without the marketplace pictures whitelist in place (the same file as the
    # repository's), Trendyol's or Hepsiburada's fetchers could be banned. Refuse instead of guessing.
    if ! sudo -n cmp -s "$config_dir/$pictures_whitelist" "/etc/crowdsec/parsers/s02-enrich/$pictures_whitelist"; then
      echo "The marketplace pictures whitelist ($pictures_whitelist) is not installed as in the repository; the simulation was not ended." >&2
      exit 1
    fi
    write_simulation false
    sudo -n rm -f "$ssh_enforced_marker"
    sudo -n touch "$enforced_marker"
    echo "Simulation ended: CrowdSec decisions are enforced by the nftables bouncer and the community blocklist is pulled."
    ;;
  enforce-ssh)
    # The SSH scenarios the hub installed (crowdsecurity/sshd collection), read now so a later hub update is followed by
    # the next run; none found stops here instead of guessing names.
    mapfile -t ssh_scenarios < <(sudo -n cscli scenarios list -o json | grep -oE '"crowdsecurity/ssh-[A-Za-z0-9_.-]+"' | tr -d '"' | sort -u)
    ((${#ssh_scenarios[@]})) || { echo "No crowdsecurity/ssh-* scenario is installed; nothing was switched to enforcing." >&2; exit 1; }
    write_simulation true "${ssh_scenarios[@]}"
    sudo -n touch "$ssh_enforced_marker"
    echo "SSH scenarios enforced (${ssh_scenarios[*]}); every other scenario stays in simulation and the community blocklist stays off."
    ;;
  simulate)
    write_simulation true
    echo "Back to simulation: nothing is banned and the community blocklist is not pulled."
    ;;
  *)
    if [[ "$first_install" == true ]]; then
      sudo -n cscli simulation enable --global
      echo "First installation: global simulation mode enabled (nothing is banned)."
    fi
    ;;
esac

# The units run the root-owned copy in /usr/local/lib/ravencia that install-backup-timer.sh keeps current.
# (Test hook: RAVENCIA_CROWDSEC_SKIP_TIMER_INSTALL=1, tests/ops/test-crowdsec-modes.sh.)
[[ "${RAVENCIA_CROWDSEC_SKIP_TIMER_INSTALL:-}" == 1 ]] || bash "$script_dir/install-backup-timer.sh" >/dev/null
sudo -n rm -f /usr/local/sbin/ravencia-crowdsec-allowlist
for unit in ravencia-crowdsec-allowlist.service ravencia-crowdsec-allowlist.timer; do
  sudo -n install -m 0644 "$unit_dir/$unit" "/etc/systemd/system/$unit"
done
sudo -n systemctl daemon-reload
sudo -n systemctl reload-or-restart crowdsec
sudo -n systemctl restart crowdsec-firewall-bouncer
sudo -n systemctl enable --now ravencia-crowdsec-allowlist.timer
sudo -n systemctl start ravencia-crowdsec-allowlist.service
sudo -n cscli simulation status
sudo -n cscli bouncers list
