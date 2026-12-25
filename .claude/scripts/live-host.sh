#!/usr/bin/env bash
# Prints the login of the live server (ravencia-ro@<address>) for /prod-logs, /prod-sql and ship.sh. The repository is
# public, so the address is never written in it. It comes from the first of:
#   1. RAVENCIA_SSH_HOST
#   2. the first line of ~/.config/ravencia/ssh-host (<address> or <user>@<address>), written once on each computer
#   3. in GitHub Actions only: the one host of ~/.ssh/known_hosts, which the secret RAVENCIA_RO_KNOWN_HOSTS fills
# Exit code 3 and a message on stderr when none of them gives an address.
set -u
file="${HOME:-}/.config/ravencia/ssh-host"
login="${RAVENCIA_SSH_HOST:-}"
if [ -z "$login" ] && [ -r "$file" ]; then
  # Windows editors may add a byte order mark and a carriage return.
  login="$(head -n 1 "$file" | sed $'s/^\xef\xbb\xbf//' | tr -d '[:space:]')"
fi
if [ -z "$login" ] && [ "${GITHUB_ACTIONS:-}" = true ] && [ -r "$HOME/.ssh/known_hosts" ]; then
  hosts="$(awk 'NF >= 3 && $1 !~ /^[#@|]/ { split($1, names, ","); print names[1] }' "$HOME/.ssh/known_hosts" | sort -u)"
  [ -z "$hosts" ] || [ "$(wc -l <<<"$hosts")" -ne 1 ] || login="$hosts"
fi
if [ -z "$login" ]; then
  echo "no live server address: write it to ~/.config/ravencia/ssh-host (docs/CI-CD-DEPLOY.md, \"Sunucu adresi\")" >&2
  exit 3
fi
[[ "$login" == *@* ]] || login="ravencia-ro@$login"
[[ "$login" =~ ^[A-Za-z0-9_][A-Za-z0-9_-]*@[A-Za-z0-9][A-Za-z0-9.:-]*$ ]] || { echo "the live server address is not <address> or <user>@<address>" >&2; exit 3; }
printf '%s\n' "$login"
