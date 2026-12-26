#!/usr/bin/env bash
# Prints the login of the live server (ravencia-ro@<address>) for /prod-logs, /prod-sql and ship.sh. The repository is
# public, so the address is never written in it. It comes from the first of:
#   1. RAVENCIA_SSH_HOST
#   2. in GitHub Actions: the one host of ~/.ssh/known_hosts, which the secret RAVENCIA_RO_KNOWN_HOSTS fills
#   3. elsewhere: the first line of the file ssh-host (<address> or <user>@<address>) in the private repository
#      emrekks/ravencia-ozel, read with this computer's own gh login; whoever may not read that repository gets nothing
# Exit code 3 and a message on stderr when none of them gives an address.
set -u
private_file="repos/emrekks/ravencia-ozel/contents/ssh-host"
login="${RAVENCIA_SSH_HOST:-}"
if [ -z "$login" ] && [ "${GITHUB_ACTIONS:-}" != true ]; then
  # The leading slash is left out: Git Bash would turn it into a Windows path.
  if answer="$(gh api -H 'Accept: application/vnd.github.raw+json' "$private_file" 2>/dev/null)"; then
    login="$(head -n 1 <<<"$answer" | sed $'s/^\xef\xbb\xbf//' | tr -d '[:space:]')"
  fi
elif [ -z "$login" ] && [ -r "$HOME/.ssh/known_hosts" ]; then
  hosts="$(awk 'NF >= 3 && $1 !~ /^[#@|]/ { split($1, names, ","); print names[1] }' "$HOME/.ssh/known_hosts" | sort -u)"
  [ -z "$hosts" ] || [ "$(wc -l <<<"$hosts")" -ne 1 ] || login="$hosts"
fi
if [ -z "$login" ]; then
  echo "no live server address: the file ssh-host of the private repository emrekks/ravencia-ozel cannot be read (gh auth status; docs/CI-CD-DEPLOY.md, \"Sunucu adresi\")" >&2
  exit 3
fi
[[ "$login" == *@* ]] || login="ravencia-ro@$login"
[[ "$login" =~ ^[A-Za-z0-9_][A-Za-z0-9_-]*@[A-Za-z0-9][A-Za-z0-9.:-]*$ ]] || { echo "the live server address is not <address> or <user>@<address>" >&2; exit 3; }
printf '%s\n' "$login"
