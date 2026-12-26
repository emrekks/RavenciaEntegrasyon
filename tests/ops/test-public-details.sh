#!/usr/bin/env bash
# The repository is public: no tracked file may hold a public IPv4 address (the live server's above all) or a path into
# somebody's user folder. A place is printed without its value, because the run's log is public too. Use the
# documentation addresses (192.0.2.x, 198.51.100.x, 203.0.113.x) in tests, and add to `known` only what is no address of ours.
set -Eeuo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd -P)"
# Public resolver and range edges the address tests need; versions that look like an address.
known=' 8.8.8.8 185.60.216.35 172.32.0.1 100.64.0.1 100.64.0.0 224.0.0.1 131.0.0.0 3.2.5.5 6.14.0.37 100.6.2.1 '

# scan <git repository>: one "<file>:<line>: <what>" for each finding.
scan() {
  git -C "$1" grep -nIoP '(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?![\d.]*\d)' -- . ':!*package-lock.json' ':!*packages.lock.json' ':!*.svg' \
    | awk -v known="$known" '{
        n = split($0, part, ":"); address = part[n]; split(address, o, ".")
        for (i = 1; i <= 4; i++) if (o[i] > 255 || o[i] ~ /^0[0-9]/) next
        if (o[1] == 0 || o[1] == 10 || o[1] == 127 || o[1] == 255) next
        if ((o[1] == 192 && o[2] == 168) || (o[1] == 172 && o[2] >= 16 && o[2] <= 31) || (o[1] == 169 && o[2] == 254)) next
        if (address ~ /^(192\.0\.2|198\.51\.100|203\.0\.113)\./ || index(known, " " address " ")) next
        print part[1] ":" part[2] ": public IPv4 address"
      }' || true
  git -C "$1" grep -nIoP '(?i)\b[a-z]:[\\/]+users[\\/]+(?!public\b|runner|<|%|\$|\.\.\.)[\w.-]+' -- . \
    | awk -F: '{ print $1 ":" $2 ": path into a user folder" }' || true
}

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
failures=0
check() { if [[ "$2" == "$3" ]]; then echo "  ok   $1"; else echo "  FAIL $1: expected [$2], got [$3]"; failures=1; fi; }

echo "== no server address or personal path in the public repository"
git init -q "$work/repo"
# Built from parts, so that this file does not hold what it looks for.
printf 'host %s.8.7\nlocal 127.0.0.1 10.1.2.3 192.168.1.1 172.20.0.2\ndocs 203.0.113.9\nprice 1.000.000.000\nversion 1.2.3.4.5\n' "45.9" > "$work/repo/a.txt"
printf 'docs in C:/%s/somebody/x\nplaceholder C:/%s/<ad>/x\n' Users Users > "$work/repo/b.md"
git -C "$work/repo" add -A
check "an address and a user folder are found, private and documentation addresses are not" \
  $'a.txt:1: public IPv4 address\nb.md:1: path into a user folder' "$(scan "$work/repo")"
check "nothing in this repository" "" "$(scan "$root")"

echo "== where the live server's address comes from"
mkdir -p "$work/home/.ssh" "$work/bin"
# gh: answers with $work/answer, or fails like a login that may not read the private repository.
cat > "$work/bin/gh" <<STUB
#!/usr/bin/env bash
echo "\$*" >> "$work/gh-calls"
[[ -f "$work/answer" ]] || { echo '{"message":"Not Found"}'; exit 1; }
cat "$work/answer"
STUB
chmod +x "$work/bin/gh"
live_host() { env -i PATH="$work/bin:$PATH" HOME="$work/home" "$@" bash "$root/.claude/scripts/live-host.sh" 2>/dev/null || echo "exit $?"; }
printf '203.0.113.9 ssh-ed25519 AAAA\n203.0.113.9 ssh-rsa BBBB\n' > "$work/home/.ssh/known_hosts"
check "the private repository cannot be read: refused, the error text is no address" "exit 3" "$(live_host)"
check "GitHub Actions: the one known host" "ravencia-ro@203.0.113.9" "$(live_host GITHUB_ACTIONS=true)"
echo '198.51.100.1 ssh-ed25519 CCCC' >> "$work/home/.ssh/known_hosts"
check "two known hosts: refused, not guessed" "exit 3" "$(live_host GITHUB_ACTIONS=true)"
printf '\xef\xbb\xbf192.0.2.7\r\n' > "$work/answer"
check "a computer: the private repository's file, whatever editor wrote it" "ravencia-ro@192.0.2.7" "$(live_host)"
check "asked of the private repository" "1" "$(grep -c 'emrekks/ravencia-ozel/contents/ssh-host' <<<"$(tail -n 1 "$work/gh-calls")")"
check "the variable wins" "me@192.0.2.8" "$(live_host RAVENCIA_SSH_HOST=me@192.0.2.8)"
check "a value that ssh would read as an option is refused" "exit 3" "$(live_host RAVENCIA_SSH_HOST=-oProxyCommand=x)"
exit "$failures"
